using System.Net.Http.Headers;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

internal sealed class PartnerInvoiceJob(PlatformDbContext db, AzureBillingClient client, Lazy<IPartnerCenterAdapter> adapter,
    IConfiguration config, IAuditService audit, ILogger<PartnerInvoiceJob> logger)
{
    /// <summary>
    /// Marks an invoice in <see cref="PartnerInvoiceSync.FailedInvoices"/> as stored but not matching the listed amount.
    /// No invoice number contains this character, so it never stands for a failure.
    /// </summary>
    internal static string Held(string number) => "~" + number;

    internal static Task Lock(PlatformDbContext db, CancellationToken token) =>
        db.Database.ExecuteSqlRawAsync("SELECT 1 FROM partner_invoice_sync WHERE id = 1 FOR UPDATE", token);

    internal static async Task Check(PlatformDbContext db, int revision, CancellationToken token)
    {
        if (!await db.Set<PartnerInvoiceSync>().AnyAsync(x => x.Enabled && x.Revision == revision, token))
            throw new SyncProblem("off");
    }

    internal static void Reset(PartnerInvoiceSync state)
    {
        state.OperationId = state.InvoiceNumber = state.Currency = state.Problem = null;
        state.StartedAt = state.RequestedAt = null;
        state.InvoiceDate = null;
        state.ExpectedTotal = null;
    }

    internal async Task Retain(DateTimeOffset now, CancellationToken token)
    {
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await Lock(db, token);
        var state = await db.Set<PartnerInvoiceSync>().SingleAsync(token);
        if (state.LastMaintenance >= day || !await db.Database.SqlQuery<bool>($"""
            SELECT {now} BETWEEN now() - interval '1 hour' AND now() + interval '1 hour' AS "Value"
            """).SingleAsync(token)) return;
        // Drain a backlog gradually even when both clocks jumped and no new invoices are being read.
        var edge = day.AddDays(1 - day.Day).AddMonths(-23);
        var oldest = await db.Set<PartnerInvoice>().Where(i => i.InvoiceDate < edge)
            .MinAsync(i => (DateOnly?)i.InvoiceDate, token);
        if (oldest is { } first)
        {
            var limit = first.AddDays(1 - first.Day).AddMonths(1);
            var old = db.Set<PartnerInvoice>().Where(i => i.InvoiceDate < limit);
            var count = await old.CountAsync(token);
            var lines = await old.SumAsync(i => (long)i.LineCount, token);
            await old.ExecuteDeleteAsync(token);
            await audit.WriteAsync(null, null, "billing.partner_invoice.retention", "partner_invoice", null, "success",
                new { invoices = count, lines }, token);
        }
        state.LastMaintenance = day;
        state.CoveredMonths = state.CoveredMonths.Where(x => x >= edge).ToArray();
        state.LegacyMonths = state.LegacyMonths.Where(x => x >= edge).ToArray();
        state.FailedInvoices = [];
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var (due, maintain) = await BillingSchedule.Check(db, invoices: true, now, token);
        if (maintain) await Retain(now, token);
        if (!due) return;
        await AzureCostJob.WithExportLock(db, async () =>
        {
            db.ChangeTracker.Clear();
            var state = await db.Set<PartnerInvoiceSync>().SingleAsync(token);
            if (!state.Enabled || state.NextAttemptAt > now || state.PollAt > now ||
                await db.Set<AzureCostOperation>().AnyAsync(x => x.OperationId != null && x.StartedAt > now.AddHours(-6), token)) return;
            // Commit a recovery deadline before any provider call. If saving fails, do not start an export.
            await using (var tx = await db.Database.BeginTransactionAsync(token))
            {
                await Lock(db, token);
                if (!await db.Set<PartnerInvoiceSync>().AnyAsync(x => x.Enabled && x.Revision == state.Revision, token)) return;
                state.LastAttemptAt = now;
                state.NextAttemptAt = now.AddMinutes(5);
                await db.SaveChangesAsync(token);
                await tx.CommitAsync(token);
            }
            client.CheckEnabled = () => Check(db, state.Revision, token);
            // Publish resets the tracked state before its audit and commit can still fail.
            var exporting = state.InvoiceNumber != null;
            try
            {
                if (state.InvoiceNumber == null && !await Select(state, now, token)) return;
                exporting = true;
                await Export(state, now, token);
            }
            catch (SyncProblem ex) when (ex.Code == "off") { }
            catch (SyncProblem ex) when ((ex.Reason == "invoice-throttled" || ex.Shared && ex.Code == "temporary") && state.InvoiceNumber != null && state.OperationId == null)
            {
                state.Problem = null;
                state.NextAttemptAt = state.PollAt = DateTimeOffset.UtcNow +
                    (ex.Retry > TimeSpan.Zero ? ex.Retry.Value : TimeSpan.FromMinutes(5));
                await Save(state, "waiting", token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                var failure = PartnerInvoiceFailure.From(ex, !exporting);
                logger.LogWarning("Microsoft invoice import stopped. Stage {Stage}, problem {Problem}, reason {Reason}, error {Error}",
                    failure.Stage, failure.Problem, failure.Reason, ex.GetType().Name);
                var problem = ex as SyncProblem;
                var delay = problem?.Retry;
                var header = (ex as PartnerCenterApiException)?.RetryAfter ?? (ex as PartnerCenterAuthorizationException)?.RetryAfter;
                if (RetryConditionHeaderValue.TryParse(header, out var retry))
                    delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow;
                // Discard all changes from a failed publication, including tracked inserts.
                db.ChangeTracker.Clear();
                // Read and write under one row lock. The daily reset does not advance the revision, so one that
                // lands between the two would otherwise be overwritten with the list of failures read before it.
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await Lock(db, token);
                var current = await db.Set<PartnerInvoiceSync>().SingleAsync(token);
                var failed = DateTimeOffset.UtcNow;
                if (delay > TimeSpan.Zero) current.PollAt = failed + delay;
                if (current.Revision == state.Revision)
                {
                    if (state.InvoiceNumber != null && (problem?.Code != "temporary" || state.OperationId == null))
                    {
                        current.FailedInvoices = current.FailedInvoices.Append(state.InvoiceNumber).Distinct().ToArray();
                        Reset(current);
                    }
                    current.RequestedAt = null;
                    current.CoveredMonths = state.InvoiceDate is { } date
                        ? current.CoveredMonths.Where(m => m != date.AddDays(1 - date.Day)).ToArray() : [];
                    current.Problem = exporting ? failure.Stored : "list";
                    current.LastAttemptAt = now;
                    current.NextAttemptAt = current.PollAt > failed ? current.PollAt : failed.AddMinutes(15);
                }
                await Record(current, "failed", token, failure);
                await tx.CommitAsync(token);
            }
        }, token);
    }

    private async Task Save(PartnerInvoiceSync state, string action, CancellationToken token, PartnerInvoiceFailure? failure = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await Lock(db, token);
        if (!await db.Set<PartnerInvoiceSync>().AnyAsync(x => x.Revision == state.Revision, token))
        {
            if (state.PollAt != null)
                await db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.PollAt, state.PollAt), token);
        }
        else
            await Record(state, action, token, failure);
        await tx.CommitAsync(token);
    }

    // Writes the audit event, which also saves the tracked sync row. The caller holds the row lock.
    private Task Record(PartnerInvoiceSync state, string action, CancellationToken token, PartnerInvoiceFailure? failure) =>
        failure != null
            ? audit.WriteAsync(null, null, "billing.partner_invoice.failed", "partner_invoice", null,
                "failure", new { failure.Problem, stage = failure.Stage, reason = failure.Reason }, token)
            : audit.WriteAsync(null, null, action == "waiting" ? "billing.partner_invoice.waiting" : "billing.partner_invoice.checked",
                "partner_invoice", null, "success", new { Problem = state.Problem == null ? null : PartnerInvoiceFailure.Read(state.Problem).Problem }, token);

    private async Task<bool> Select(PartnerInvoiceSync state, DateTimeOffset now, CancellationToken token)
    {
        await client.CheckEnabled();
        var headers = await adapter.Value.GetInvoicesAsync(token);
        var month = Regions.Month;
        var list = headers.Where(x => x.Date >= month.AddMonths(-23)).OrderByDescending(x => x.Date).ThenBy(x => x.Number).ToArray();
        if (list.Any(x => x.Date > DateOnly.FromDateTime(now.UtcDateTime))) throw new SyncProblem("list");
        var voids = list.Where(h => h.Kind == InvoiceKind.Void)
            .SelectMany(h => new[] { h.Number, h.Voids ?? h.Number }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        state.ExcludedNumbers = list.Where(h => h.Kind != InvoiceKind.Billable).Select(h => h.Number)
            .Union(voids, StringComparer.OrdinalIgnoreCase).ToArray();
        static DateOnly Month(InvoiceHeader h) => h.Date.AddDays(1 - h.Date.Day);
        state.LegacyMonths = list.Where(h => h.Kind == InvoiceKind.Legacy).Select(Month).Distinct().ToArray();
        var rows = await db.Set<PartnerInvoice>().AsNoTracking().ToListAsync(token);
        var removed = rows.Select(i => i.InvoiceNumber).Where(voids.Contains).ToArray();
        rows.RemoveAll(i => voids.Contains(i.InvoiceNumber));
        // A number counts once, whatever its spelling.
        var stored = rows.GroupBy(i => i.InvoiceNumber, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => PartnerInvoice.Ranked(g).First(), StringComparer.OrdinalIgnoreCase);
        static bool Matches(InvoiceHeader h, PartnerInvoice i) => i.Currency == h.Currency &&
            (i.MatchedAmount == "subtotal" ? i.Subtotal : i.Total) == h.Total && i.InvoiceDate == h.Date;
        PartnerInvoice? Copy(InvoiceHeader h) => stored.GetValueOrDefault(h.Number);
        bool Ready(InvoiceHeader h) => Copy(h) is { Complete: true } i && Matches(h, i);
        var stale = list.Where(h => Copy(h) is { Complete: true } i && (h.Kind != InvoiceKind.Billable || !Matches(h, i)))
            .Select(h => Copy(h)!.InvoiceNumber).ToArray();
        // Keep the listed amount of stored lines that do not add up to it in step with the list. A difference
        // means something only for a bill with the same date and currency.
        var relisted = new List<PartnerInvoice>();
        var released = new List<string>();
        foreach (var header in list)
        {
            // Only lines that are or were verified, and stored mismatches, are compared with the list.
            if (Copy(header) is not { } prior || prior.ListedAmount == null && prior.MatchedAmount == null) continue;
            var comparable = header.Kind == InvoiceKind.Billable && header.Date == prior.InvoiceDate &&
                header.Currency == prior.Currency && !PartnerInvoice.Implausible(header.Total);
            // Lines verified before are compared with either sum, like a new export.
            var adds = comparable && (header.Total == prior.Total || header.Total == prior.Subtotal);
            var listed = comparable && !adds ? header.Total : (decimal?)null;
            if (listed == prior.ListedAmount) continue;
            // The stored lines add up to the new amount. Read the invoice again now rather than tomorrow.
            if (adds) released.Add(prior.InvoiceNumber);
            prior.ListedAmount = listed;
            relisted.Add(prior);
        }
        var eligible = list.Where(h => h.Kind == InvoiceKind.Billable && !voids.Contains(h.Number)).ToArray();
        state.CoveredMonths = list.GroupBy(Month).Where(g =>
        {
            var bills = g.Where(h => h.Kind == InvoiceKind.Billable && !voids.Contains(h.Number)).ToArray();
            return g.Key < month && bills.Length > 0 && !g.Any(h => h.Kind == InvoiceKind.Unknown) &&
                bills.All(Ready) &&
                stored.Values.Count(i => i.InvoiceDate >= g.Key && i.InvoiceDate < g.Key.AddMonths(1)) == bills.Length;
        }).Select(g => g.Key).ToArray();
        string[] skip;
        // Persist the list independently of the export. A rejected credit must still invalidate its month.
        await using (var tx = await db.Database.BeginTransactionAsync(token))
        {
            await Lock(db, token);
            await Check(db, state.Revision, token);
            // Before the list changes anything, so that the same rows count as above.
            await PartnerInvoiceImport.CountOnce(db, audit, token);
            if (stale.Length > 0)
            {
                // The matched amount stays: it says that these lines were verified, and against which sum.
                await db.Set<PartnerInvoice>().Where(i => stale.Contains(i.InvoiceNumber)).ExecuteUpdateAsync(set =>
                    set.SetProperty(i => i.Complete, false), token);
                await audit.WriteAsync(null, null, "billing.partner_invoice.invalidated", "partner_invoice", null,
                    "success", new { invoices = stale.Length }, token);
            }
            foreach (var invoice in relisted)
                await db.Set<PartnerInvoice>().Where(i => i.InvoiceNumber == invoice.InvoiceNumber).ExecuteUpdateAsync(set =>
                    set.SetProperty(i => i.ListedAmount, invoice.ListedAmount), token);
            if (relisted.Count > 0)
                await audit.WriteAsync(null, null, "billing.partner_invoice.relisted", "partner_invoice", null,
                    "success", new { invoices = relisted.Count }, token);
            if (removed.Length > 0)
            {
                await db.Set<PartnerInvoice>().Where(i => removed.Contains(i.InvoiceNumber)).ExecuteDeleteAsync(token);
                await audit.WriteAsync(null, null, "billing.partner_invoice.voided", "partner_invoice", null,
                    "success", new { invoices = removed.Length }, token);
            }
            await db.SaveChangesAsync(token);
            // The daily reset can clear this list while Microsoft is asked. Change and use only what it holds now.
            foreach (var number in released)
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE partner_invoice_sync SET failed_invoices = array_remove(failed_invoices, {Held(number)})
                    WHERE id = {state.Id}
                    """, token);
            skip = await db.Set<PartnerInvoiceSync>().AsNoTracking().Where(x => x.Id == state.Id)
                .Select(x => x.FailedInvoices).SingleAsync(token);
            await tx.CommitAsync(token);
        }
        bool Skipped(string number) => skip.Contains(number, StringComparer.OrdinalIgnoreCase);
        var next = eligible.FirstOrDefault(x => !Ready(x) && !Skipped(x.Number) && !Skipped(Held(x.Number)));
        if (next == null)
        {
            state.RequestedAt = null;
            var due = new DateTimeOffset(now.UtcDateTime.Date.AddHours(4), TimeSpan.Zero);
            state.NextAttemptAt = due > now ? due : due.AddDays(1);
            // The follow-up list check skips failed invoices for the day. Keep the last failure
            // visible while the list still lacks a verified import and no newer export has begun.
            var reason = state.Problem == null ? null : PartnerInvoiceFailure.Read(state.Problem).Reason;
            var failed = reason is not (null or "list" or "incomplete" or "unknown");
            // A stored mismatch is not a failure of the import: the last reason stays only while a failed invoice
            // is still waiting. Another one without a verified copy is incomplete unless its row says why.
            var broken = eligible.Any(h => !Ready(h) && Skipped(h.Number));
            var unexplained = eligible.Any(h => !Ready(h) &&
                (Copy(h) is not { } i || i.ListedAmount == null && i.MatchedAmount == null));
            state.Problem = broken && failed
                ? "incomplete:" + reason
                : broken || unexplained || list.Any(h => h.Kind == InvoiceKind.Unknown) ? "incomplete" : null;
            state.LastSuccessAt = now;
            await Save(state, "checked", token);
            return false;
        }
        state.InvoiceNumber = next.Number;
        state.InvoiceDate = next.Date;
        state.Currency = next.Currency;
        state.ExpectedTotal = next.Total;
        return true;
    }

    private async Task Export(PartnerInvoiceSync state, DateTimeOffset now, CancellationToken token)
    {
        if (state.StartedAt < now.AddHours(-6)) throw new SyncProblem("expired");
        var result = await client.Step("", "", state.OperationId, token, state.InvoiceNumber);
        if (result.Id != null)
        {
            state.OperationId = result.Id;
            state.StartedAt ??= now;
            state.Problem = null;
            state.NextAttemptAt = state.PollAt = DateTimeOffset.UtcNow +
                (result.Delay > TimeSpan.FromSeconds(5) ? result.Delay.Value : TimeSpan.FromSeconds(5));
            await Save(state, "waiting", token);
            return;
        }
        if (result.Manifest is not { } manifest) throw AzureBillingClient.Invalid("manifest-missing");
        var parts = new List<FileStream>();
        try
        {
            await client.Download(manifest, parts, token);
            await client.CheckEnabled();
            await new PartnerInvoiceImport(db, audit).Publish(parts, IntegrationGraphToken.TenantId(config)!.Value, state, token);
        }
        finally { foreach (var part in parts) await part.DisposeAsync(); }
    }
}

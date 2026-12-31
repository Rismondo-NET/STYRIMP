using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

internal sealed class AzureCostJob(PlatformDbContext db, AzureBillingClient client, IAuditService audit,
    ILogger<AzureCostJob> logger, IConfiguration? config = null)
{
    /// <summary>Shortest pause between two requests for one export, whatever Microsoft answers.</summary>
    internal TimeSpan MinimumDelay { get; init; } = TimeSpan.FromSeconds(5);

    internal static Task Lock(PlatformDbContext db, CancellationToken token) =>
        db.Database.ExecuteSqlRawAsync("SELECT 1 FROM azure_cost_sync WHERE id = 1 FOR UPDATE", token);

    internal static async Task Check(PlatformDbContext db, int generation, CancellationToken token)
    {
        if (!await db.Set<AzureCostSync>().AnyAsync(x => x.Enabled && x.Generation == generation, token))
            throw new SyncProblem("off");
    }

    internal static IQueryable<PartnerInvoiceSync> BlockingInvoice(PlatformDbContext db, DateTimeOffset now) =>
        db.Set<PartnerInvoiceSync>().Where(x => x.Enabled && x.OperationId != null && x.StartedAt > now.AddHours(-6));

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        if (!(await BillingSchedule.Check(db, invoices: false, now, token)).Due) return;
        await WithExportLock(db, async () =>
        {
            if (!await BlockingInvoice(db, now).AnyAsync(token)) await RunLocked(token);
        }, token);
    }

    internal static async Task WithExportLock(PlatformDbContext db, Func<Task> run, CancellationToken token)
    {
        await db.Database.OpenConnectionAsync(token);
        try
        {
            if (!await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_lock(751403892) AS \"Value\"").SingleAsync(token)) return;
            try { await run(); }
            finally { await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(751403892)", CancellationToken.None); }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private async Task RunLocked(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        int generation;
        await using (var tx = await db.Database.BeginTransactionAsync(token))
        {
            await Lock(db, token);
            var state = await db.Set<AzureCostSync>().SingleAsync(token);
            if (!state.Enabled || state.NextAttemptAt > now) return;
            generation = state.Generation;
            // A period that keeps failing must not stop the other one from refreshing.
            var due = new DateTimeOffset(now.UtcDateTime.AddHours(-3).Date.AddHours(3), TimeSpan.Zero);
            if (state.RequestedAt != null || state.LastAttemptAt < due)
            {
                await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Completed, false)
                    .SetProperty(x => x.RetryAt, (DateTimeOffset?)null), token);
                // An export accepted before the month changed answers for the month before. PollAt stays, Microsoft still sets the pace.
                var month = new DateTimeOffset(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, TimeSpan.Zero);
                await db.Set<AzureCostOperation>().Where(x => x.StartedAt < month).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.OperationId, (string?)null).SetProperty(x => x.StartedAt, (DateTimeOffset?)null), token);
            }
            state.LastAttemptAt = now;
            // Recovery after an interrupted worker, independent of the recurring check.
            state.NextAttemptAt = now.AddMinutes(5);
            state.RequestedAt = null;
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }
        using var timings = new RunTimings(logger);
        var started = now;
        client.CheckEnabled = () => Check(db, generation, token);
        var currency = await db.BillingSettings.Select(x => x.Currency).SingleAsync(token);
        var deadline = now.AddMinutes(2);
        string? left = null;
        // The period that has been due longest goes first, so a slow one cannot keep the other from its turn. "current" wins a tie.
        var periods = (await db.Set<AzureCostOperation>().AsNoTracking().ToListAsync(token))
            .OrderBy(DueAt).ThenBy(x => x.Period, StringComparer.Ordinal).Select(x => x.Period).ToArray();
        foreach (var period in periods)
        {
            db.ChangeTracker.Clear();
            try
            {
                var op = await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == period, token);
                if (op.Completed || op.PollAt > DateTimeOffset.UtcNow || op.RetryAt > DateTimeOffset.UtcNow) continue;
                // One run must stay well below the 30 minutes after which Hangfire hands the job out again.
                if (client.Clock.GetUtcNow() >= deadline)
                {
                    left = period;
                    break;
                }
                await Period(op, currency, generation, deadline, timings, token);
            }
            catch (SyncProblem ex) when (ex.Code == "off") { return; }
            // The job lock belongs to the connection. Without it another run may already work, so the next one continues.
            catch (Exception ex) when (!token.IsCancellationRequested && db.Database.GetDbConnection().State == ConnectionState.Open)
            {
                var problem = ex as SyncProblem ?? new SyncProblem(ex switch
                {
                    HttpRequestException or HttpIOException or OperationCanceledException => "temporary",
                    DbException or DbUpdateException or IOException or UnauthorizedAccessException => "storing",
                    _ => "invalid"
                });
                var stored = problem.Reason == null ? problem.Code : problem.Code + ":" + problem.Reason;
                // Never the message or the answer: they can hold signed addresses and customer data.
                logger.LogWarning("Azure usage sync stopped. Period {Period}, stage {Stage}, problem {Problem}, error {Error}",
                    period, AzureSyncReason.Describe(stored).Stage, stored, ex.GetType().Name);
                db.ChangeTracker.Clear();
                var op = await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == period, token);
                op.FailureCount++;
                if (problem.Code != "temporary") op.OperationId = null;
                if (op.OperationId == null) op.StartedAt = null;
                var failedAt = DateTimeOffset.UtcNow;
                op.Problem = AzureSyncReason.Stamp(stored, failedAt, config?["STYRIMP_VERSION"]);
                op.PollAt = problem.Retry > TimeSpan.Zero ? failedAt + problem.Retry : null;
                op.RetryAt = problem.Code is "permission" or "signin" ? Daily(failedAt) :
                    failedAt.AddMinutes(Math.Min(240, 5 << Math.Min(op.FailureCount - 1, 6)));
                // Stored first, so it also counts when the switch changed meanwhile.
                if (problem.Shared && op.PollAt is { } poll)
                    await db.Set<AzureCostOperation>().Where(x => x.PollAt == null || x.PollAt < poll)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PollAt, poll), token);
                try { await Save(op, generation, token); }
                catch (SyncProblem off) when (off.Code == "off") { return; }
                if (problem.Shared && op.PollAt != null) break;
            }
        }
        db.ChangeTracker.Clear();
        await using var finish = await db.Database.BeginTransactionAsync(token);
        await Lock(db, token);
        var status = await db.Set<AzureCostSync>().SingleAsync(token);
        if (!status.Enabled || status.Generation != generation) return;
        now = DateTimeOffset.UtcNow;
        var pending = await db.Set<AzureCostOperation>().Where(x => !x.Completed).ToListAsync(token);
        // Show what needs an administrator before what passes by itself.
        var issue = pending.Where(x => x.Problem != null && x.RetryAt != null).OrderBy(x => AzureSyncReason.Code(x.Problem!) is "permission" or "signin" ? 0 : 1).ThenBy(x => x.Period).FirstOrDefault()?.Problem;
        if (issue != null)
        {
            issue = AzureSyncReason.Read(issue).Problem;
            var (_, reason, message) = AzureSyncReason.Describe(issue);
            status.Problem = AzureSyncReason.Code(issue);
            status.UserErrorReason = status.Problem is "invalid" or "storing" || reason != null ? message + " " + AzureSyncReason.Unchanged : message;
            if (status.FailureCount++ == 0)
                await audit.WriteAsync(null, null, "billing.azure_sync.failed", "azure_sync", null, "failure", new { status.Problem, reason }, token);
        }
        else if (pending.Count == 0)
        {
            status.LastSuccessAt = now;
            status.UserErrorReason = status.Problem = null;
            await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Completed, false), token);
            if (status.FailureCount > 0)
                await audit.WriteAsync(null, null, "billing.azure_sync.recovered", "azure_sync", null, "success", new { }, token);
            status.FailureCount = 0;
        }
        else status.UserErrorReason = status.Problem = null;
        status.NextAttemptAt = NextAttempt(pending, started, now);
        // A period that this run had no time to start is due at the next check, unless Microsoft asked to wait.
        if (pending.SingleOrDefault(x => x.Period == left) is { } next)
        {
            var due = next.PollAt > now ? next.PollAt.Value : now;
            if (due < status.NextAttemptAt) status.NextAttemptAt = due;
        }
        await db.SaveChangesAsync(token);
        await finish.CommitAsync(token);
    }

    // Wake for the first period that may continue. A delay holds back only its own period.
    // The daily run counts from the start, so a run that passes 03:00 UTC does not skip it.
    internal static DateTimeOffset NextAttempt(IEnumerable<AzureCostOperation> pending, DateTimeOffset started, DateTimeOffset now) =>
        pending.Select(x => DueAt(x) ?? now.AddMinutes(5)).Append(Daily(started)).Min();

    // The later of both waiting times. Null when the period may continue at once, which sorts first.
    private static DateTimeOffset? DueAt(AzureCostOperation x) => x.PollAt > x.RetryAt ? x.PollAt : x.RetryAt ?? x.PollAt;

    /// <summary>
    /// When the job continues a failed period: at RetryAt, but the daily run at 03:00 UTC clears RetryAt, and never before
    /// the waiting time Microsoft set. Null when neither is known.
    /// </summary>
    internal static DateTimeOffset? NextFor(DateTimeOffset? pollAt, DateTimeOffset? retryAt, DateTimeOffset now)
    {
        var retry = retryAt is { } at ? DateTimeOffset.Compare(at, Daily(now)) < 0 ? at : Daily(now) : (DateTimeOffset?)null;
        return pollAt > retry ? pollAt : retry ?? pollAt;
    }

    private static DateTimeOffset Daily(DateTimeOffset now)
    {
        var next = new DateTimeOffset(now.UtcDateTime.Date.AddHours(3), TimeSpan.Zero);
        return next > now ? next : next.AddDays(1);
    }

    // One entry per admitted run, including failed transfers. No provider text or identifiers.
    private sealed class RunTimings(ILogger logger) : IDisposable
    {
        private readonly Stopwatch total = Stopwatch.StartNew();
        internal readonly Stopwatch Requests = new(), Waiting = new(), Download = new(), Publish = new();
        internal int Files;
        internal long Bytes;

        public void Dispose() => logger.LogInformation(
            "Azure usage sync timings (ms) total={TotalMs} requests={RequestMs} pollWait={WaitMs} download={DownloadMs} publish={PublishMs} files={Files} bytes={Bytes}",
            total.ElapsedMilliseconds, Requests.ElapsedMilliseconds, Waiting.ElapsedMilliseconds, Download.ElapsedMilliseconds,
            Publish.ElapsedMilliseconds, Files, Bytes);
    }

    private async Task Period(AzureCostOperation op, string currency, int generation, DateTimeOffset deadline,
        RunTimings timings, CancellationToken token)
    {
        while (true)
        {
            if (op.StartedAt < DateTimeOffset.UtcNow.AddHours(-6)) throw new SyncProblem("expired");
            timings.Requests.Start();
            (string? Id, System.Text.Json.JsonElement? Manifest, TimeSpan? Delay) result;
            try { result = await client.Step(op.Period, currency, op.OperationId, token); }
            finally { timings.Requests.Stop(); }
            if (result.Id == null)
            {
                var parts = new List<FileStream>();
                try
                {
                    if (result.Manifest is { } manifest)
                    {
                        timings.Download.Start();
                        try { timings.Bytes += await client.Download(manifest, parts, token); }
                        finally { timings.Download.Stop(); }
                        timings.Files += parts.Count;
                    }
                    await client.CheckEnabled();
                    timings.Publish.Start();
                    try { await new AzureCostImport(db).Publish(parts, op.Period, currency, generation, token, op); }
                    finally { timings.Publish.Stop(); }
                }
                finally { foreach (var part in parts) await part.DisposeAsync(); }
                return;
            }
            // Microsoft has accepted the retry. Keep the last explanation and failure count until publication.
            op.RetryAt = null;
            op.OperationId = result.Id;
            op.StartedAt ??= DateTimeOffset.UtcNow;
            var delay = result.Delay ?? TimeSpan.Zero;
            if (delay < MinimumDelay) delay = MinimumDelay;
            op.PollAt = DateTimeOffset.UtcNow + delay;
            await Save(op, generation, token);
            if (op.PollAt >= deadline) return;
            timings.Waiting.Start();
            try { await Task.Delay(delay, token); }
            finally { timings.Waiting.Stop(); }
        }
    }

    private async Task Save(AzureCostOperation op, int generation, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await Lock(db, token);
        try { await Check(db, generation, token); }
        catch (SyncProblem) when (op.PollAt is { } poll)
        {
            // The switch changed meanwhile. Only Microsoft's waiting time still counts.
            await db.Set<AzureCostOperation>().Where(x => x.Period == op.Period)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PollAt, poll), token);
            await tx.CommitAsync(token);
            throw;
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }
}

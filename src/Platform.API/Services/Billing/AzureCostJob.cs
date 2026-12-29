using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

internal sealed class AzureCostJob(PlatformDbContext db, AzureBillingClient client, IAuditService audit)
{
    internal static Task Lock(PlatformDbContext db, CancellationToken token) =>
        db.Database.ExecuteSqlRawAsync("SELECT 1 FROM azure_cost_sync WHERE id = 1 FOR UPDATE", token);

    internal static async Task Check(PlatformDbContext db, int generation, CancellationToken token)
    {
        if (!await db.Set<AzureCostSync>().AnyAsync(x => x.Enabled && x.Generation == generation, token))
            throw new SyncProblem("off");
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        if (!await db.Set<AzureCostSync>().AnyAsync(x => x.Enabled && x.NextAttemptAt <= now, token)) return;
        await db.Database.OpenConnectionAsync(token);
        try
        {
            if (!await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_lock(751403892) AS \"Value\"").SingleAsync(token)) return;
            try { await RunLocked(token); }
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
                await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Completed, false), token);
            state.LastAttemptAt = now;
            state.NextAttemptAt = now.AddMinutes(5);
            state.RequestedAt = null;
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }
        client.CheckEnabled = () => Check(db, generation, token);
        var currency = await db.BillingSettings.Select(x => x.Currency).SingleAsync(token);
        var deadline = now.AddMinutes(2);
        SyncProblem? issue = null;
        var failed = new HashSet<string>();
        foreach (var period in new[] { "current", "last" })
        {
            db.ChangeTracker.Clear();
            try
            {
                var op = await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == period, token);
                if (op.Completed || op.PollAt > DateTimeOffset.UtcNow) continue;
                await Period(op, currency, generation, deadline, token);
            }
            catch (SyncProblem ex) when (ex.Code == "off") { return; }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                var problem = ex as SyncProblem ?? new SyncProblem(ex is HttpRequestException or OperationCanceledException ? "temporary" : "invalid");
                if (issue == null || problem.Code is "permission" or "signin") issue = problem;
                failed.Add(period);
                var restart = problem.Code != "temporary";
                // Keep Microsoft's waiting time for this period, also when someone asks for a sync earlier.
                var wait = problem.Retry > TimeSpan.Zero ? DateTimeOffset.UtcNow + problem.Retry : null;
                await db.Set<AzureCostOperation>().Where(x => x.Period == period)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.OperationId, x => restart ? null : x.OperationId)
                        .SetProperty(x => x.StartedAt, x => restart ? null : x.StartedAt).SetProperty(x => x.PollAt, wait), token);
            }
        }
        db.ChangeTracker.Clear();
        await using var finish = await db.Database.BeginTransactionAsync(token);
        await Lock(db, token);
        var status = await db.Set<AzureCostSync>().SingleAsync(token);
        if (!status.Enabled || status.Generation != generation) return;
        now = DateTimeOffset.UtcNow;
        var daily = new DateTimeOffset(now.UtcDateTime.Date.AddHours(3), TimeSpan.Zero);
        if (daily <= now) daily = daily.AddDays(1);
        var pending = await db.Set<AzureCostOperation>().Where(x => !x.Completed).ToListAsync(token);
        var backoff = daily;
        if (issue != null)
        {
            status.Problem = issue.Code;
            status.UserErrorReason = issue.Code switch
            {
                "permission" => "Microsoft refused access to partner billing. Check the integration app permission.",
                "signin" => "The integration app could not sign in. Check its credentials.",
                "currency" => "Check the partner billing currency before syncing again.",
                "rejected" => "Microsoft did not accept the usage request. Check the partner billing currency and whether this partner account has Azure usage billing.",
                "temporary" => "Microsoft billing is temporarily unavailable. The sync will retry.",
                _ => "The usage export could not be verified. Stored estimates are unchanged for the affected period."
            };
            status.FailureCount++;
            if (issue.Code is not ("permission" or "signin"))
                backoff = now.AddMinutes(Math.Min(240, 5 << Math.Min(status.FailureCount - 1, 6)));
            if (status.FailureCount == 1)
                await audit.WriteAsync(null, null, "billing.azure_sync.failed", "azure_sync", null, "failure", new { status.Problem }, token);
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
        // Wake for the first period that may continue. A waiting time holds back only its own period.
        status.NextAttemptAt = pending.Select(x =>
        {
            var next = failed.Contains(x.Period) ? backoff : now.AddMinutes(5);
            return x.PollAt is { } poll && (poll > next || !failed.Contains(x.Period)) ? poll : next;
        }).Append(daily).Min();
        await db.SaveChangesAsync(token);
        await finish.CommitAsync(token);
    }

    private async Task Period(AzureCostOperation op, string currency, int generation, DateTimeOffset deadline, CancellationToken token)
    {
        while (true)
        {
            if (op.StartedAt < DateTimeOffset.UtcNow.AddHours(-6)) throw new SyncProblem("expired");
            var result = await client.Step(op.Period, currency, op.OperationId, token);
            if (result.Id == null)
            {
                var parts = new List<FileStream>();
                try
                {
                    if (result.Manifest is { } manifest) await client.Download(manifest, parts, token);
                    await client.CheckEnabled();
                    await new AzureCostImport(db).Publish(parts, op.Period, currency, generation, token);
                }
                finally { foreach (var part in parts) await part.DisposeAsync(); }
                op.Completed = true;
                op.OperationId = null;
                op.PollAt = op.StartedAt = null;
                await Save(op, generation, token);
                return;
            }
            op.OperationId = result.Id;
            op.StartedAt ??= DateTimeOffset.UtcNow;
            var delay = result.Delay ?? TimeSpan.Zero;
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            op.PollAt = DateTimeOffset.UtcNow + delay;
            await Save(op, generation, token);
            if (op.PollAt >= deadline) return;
            await Task.Delay(delay, token);
        }
    }

    private async Task Save(AzureCostOperation op, int generation, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await Lock(db, token);
        await Check(db, generation, token);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }
}

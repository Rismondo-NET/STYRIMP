using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

public enum FirstSyncStart { Started, AlreadyStarted, NotFirstCustomer, NothingToSync, JobsOff, Unavailable }

/// <summary>
/// After the first customer is added, queues the existing read-only syncs for the modules that are on, once per installation.
/// The database and Hangfire are two stores, so there is no exactly-once promise and no repeat either: the marker is committed
/// first under an advisory lock (two administrators adding at once decide once), the jobs are queued after it, and an outcome
/// event records the result, `queued` or `not_queued`. A marker always means the attempt was made. If it did not work, the
/// regular hourly sync reads the customer anyway and the checklist offers "Sync now".
/// </summary>
internal sealed class FirstCustomerSync(PlatformDbContext db, IAuditService audit, IBackgroundJobClient jobs,
    IConfiguration config, ILogger<FirstCustomerSync> logger)
{
    internal const string Marker = "setup.first_sync.started";
    internal const string Queued = "setup.first_sync.queued";
    internal const string NotQueued = "setup.first_sync.not_queued";

    internal static bool JobsEnabled(IConfiguration config) => config.GetValue("Hangfire:ServerEnabled", true);

    /// <summary>Never throws. The customer is already saved when this runs.</summary>
    public async Task<FirstSyncStart> StartAsync(Guid customerId, Guid actor, CancellationToken token)
    {
        // Nothing is recorded while no worker could run the jobs, so a later first customer can still start them.
        if (!JobsEnabled(config)) return FirstSyncStart.JobsOff;
        Guid target = customerId;
        bool devices, licenses;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(751403893)", token);
            // Tried before, whatever the outcome: it is not repeated.
            if (await db.AuditEvents.AnyAsync(e => e.Action == Marker, token)) return FirstSyncStart.AlreadyStarted;

            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == target, token);
            if (customer is not { Status: "active" }) return FirstSyncStart.NotFirstCustomer;
            // An installation that already had customers needs no first sync: the hourly jobs read them.
            if (await db.Customers.AnyAsync(c => c.Id != target && c.CreatedAt < customer.CreatedAt, token))
                return FirstSyncStart.NotFirstCustomer;
            devices = customer.AutopilotPartnerCenterSyncEnabled && customer.AllowedModules.Contains("autopilot");
            licenses = customer.LicensesSyncEnabled && customer.AllowedModules.Contains("licenses");
            if (!devices && !licenses) return FirstSyncStart.NothingToSync;
            await audit.WriteAsync(target, actor, "setup.first_sync.started", "customer", target, "success", new { devices, licenses }, token);
            await tx.CommitAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("The first sync could not be recorded ({Type}).", ex.GetType().Name);
            return FirstSyncStart.Unavailable;
        }

        // One refused job does not stop the other. The marker stays and nothing is repeated: the hourly sync reads the customer anyway.
        var devicesQueued = devices && Queue(() => jobs.Enqueue<SyncScheduledAutopilotPartnerCenterDevicesJob>(job => job.RunAsync(CancellationToken.None)));
        var licensesQueued = licenses && Queue(() => jobs.Enqueue<LicenseSyncJob>(job => job.RunAsync(CancellationToken.None)));
        var complete = devicesQueued == devices && licensesQueued == licenses;
        await RecordAsync(complete, target, actor, devicesQueued, licensesQueued);
        return complete ? FirstSyncStart.Started : FirstSyncStart.Unavailable;

        bool Queue(Action enqueue)
        {
            try { enqueue(); return true; }
            catch (Exception ex)
            {
                logger.LogWarning("A job of the first sync could not be queued ({Type}).", ex.GetType().Name);
                return false;
            }
        }
    }

    /// <summary>`not_queued` means that at least one job was refused. The detail names the ones that were queued. The outcome event carries no exception text. If it cannot be written, setup shows that the outcome is unconfirmed.</summary>
    private async Task RecordAsync(bool queued, Guid target, Guid actor, bool devices, bool licenses)
    {
        try { await audit.WriteAsync(target, actor, queued ? "setup.first_sync.queued" : "setup.first_sync.not_queued", "customer", target,
            queued ? "success" : "failure", new { devices, licenses }, CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning("The first sync outcome could not be recorded ({Type}).", ex.GetType().Name); }
    }
}

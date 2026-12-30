using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

public enum FirstSyncStart { Started, AlreadyStarted, NotFirstCustomer, NothingToSync, JobsOff, Unavailable }

/// <summary>
/// After the first customer is added, queues the existing read-only syncs for the modules that are on.
/// The database and Hangfire are two stores, so this is at most once per attempt with a safe repeat: the marker is committed
/// first, the jobs are queued after it, and a second event records that they were. A marker without that event is shown as
/// not queued and is tried again by the next add. A repeated read is harmless, because the jobs skip inventories
/// refreshed within 30 minutes. An advisory lock makes two administrators adding customers at once decide once.
/// </summary>
internal sealed class FirstCustomerSync(PlatformDbContext db, IAuditService audit, IBackgroundJobClient jobs,
    IConfiguration config, ILogger<FirstCustomerSync> logger)
{
    internal const string Marker = "setup.first_sync.started";
    internal const string Queued = "setup.first_sync.queued";
    /// <summary>A marker younger than this may still be queueing, so another request leaves it alone.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    internal static bool JobsEnabled(IConfiguration config) => config.GetValue("Hangfire:ServerEnabled", true);

    /// <summary>Never throws. The customer is already saved when this runs.</summary>
    public async Task<FirstSyncStart> StartAsync(Guid customerId, Guid actor, CancellationToken token)
    {
        // Nothing is recorded while no worker could run the jobs, so a later first customer can still start them.
        if (!JobsEnabled(config)) return FirstSyncStart.JobsOff;
        Guid target;
        bool devices, licenses;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(751403893)", token);
            var marker = await db.AuditEvents.AsNoTracking().Where(e => e.Action == Marker).OrderBy(e => e.CreatedAt)
                .Select(e => new { e.CustomerId, e.CreatedAt }).FirstOrDefaultAsync(token);
            if (marker is { CustomerId: { } earlier })
            {
                // Tried before. Repeat only when the jobs were never recorded as queued and nobody is still queueing them.
                if (await db.AuditEvents.AnyAsync(e => e.Action == Queued && e.CreatedAt >= marker.CreatedAt, token) ||
                    marker.CreatedAt > DateTimeOffset.UtcNow - Grace) return FirstSyncStart.AlreadyStarted;
                target = earlier;
            }
            else target = customerId;

            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == target, token);
            if (customer is not { Status: "active" }) return FirstSyncStart.NotFirstCustomer;
            // An installation that already had customers needs no first sync: the hourly jobs read them.
            if (marker == null && await db.Customers.AnyAsync(c => c.Id != target && c.CreatedAt < customer.CreatedAt, token))
                return FirstSyncStart.NotFirstCustomer;
            devices = customer.AutopilotPartnerCenterSyncEnabled && customer.AllowedModules.Contains("autopilot");
            licenses = customer.LicensesSyncEnabled && customer.AllowedModules.Contains("licenses");
            if (!devices && !licenses) return FirstSyncStart.NothingToSync;
            if (marker == null)
                await audit.WriteAsync(target, actor, Marker, "customer", target, "success", new { devices, licenses }, token);
            await tx.CommitAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("The first sync could not be recorded ({Type}).", ex.GetType().Name);
            return FirstSyncStart.Unavailable;
        }

        try
        {
            if (devices) jobs.Enqueue<SyncScheduledAutopilotPartnerCenterDevicesJob>(job => job.RunAsync(CancellationToken.None));
            if (licenses) jobs.Enqueue<LicenseSyncJob>(job => job.RunAsync(CancellationToken.None));
            await audit.WriteAsync(target, actor, Queued, "customer", target, "success", new { devices, licenses }, CancellationToken.None);
            return FirstSyncStart.Started;
        }
        catch (Exception ex)
        {
            // The marker stays, so setup shows that nothing was queued and the next add repeats it.
            logger.LogWarning("The first sync could not be queued ({Type}).", ex.GetType().Name);
            return FirstSyncStart.Unavailable;
        }
    }
}

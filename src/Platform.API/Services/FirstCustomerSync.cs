using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

public enum FirstSyncStart { Started, AlreadyStarted, NotFirstCustomer, NothingToSync, JobsOff, Unavailable }

/// <summary>
/// After the first customer is added, queues the existing read-only syncs once for the modules that are on.
/// Both jobs keep their signatures and read from Partner Center only. The audit event is the record that it happened,
/// and an advisory lock makes two administrators adding customers at once queue it once.
/// </summary>
internal sealed class FirstCustomerSync(PlatformDbContext db, IAuditService audit, IBackgroundJobClient jobs,
    IConfiguration config, ILogger<FirstCustomerSync> logger)
{
    internal const string Marker = "setup.first_sync.started";
    private const long LockKey = 751403893;

    internal static bool JobsEnabled(IConfiguration config) => config.GetValue("Hangfire:ServerEnabled", true);

    public async Task<FirstSyncStart> StartAsync(Guid customerId, Guid actor, CancellationToken token)
    {
        // Nothing is recorded while no worker could run the jobs, so a later first customer can still start them.
        if (!JobsEnabled(config)) return FirstSyncStart.JobsOff;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(751403893)", token);
            if (await db.AuditEvents.AnyAsync(e => e.Action == Marker, token)) return FirstSyncStart.AlreadyStarted;
            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customerId, token);
            if (customer is not { Status: "active" }) return FirstSyncStart.NotFirstCustomer;
            // An installation that already had customers needs no first sync: the hourly jobs read them.
            if (await db.Customers.AnyAsync(c => c.Id != customerId && c.CreatedAt < customer.CreatedAt, token))
                return FirstSyncStart.NotFirstCustomer;
            var devices = customer.AutopilotPartnerCenterSyncEnabled && customer.AllowedModules.Contains("autopilot");
            var licenses = customer.LicensesSyncEnabled && customer.AllowedModules.Contains("licenses");
            if (!devices && !licenses) return FirstSyncStart.NothingToSync;

            if (devices) jobs.Enqueue<SyncScheduledAutopilotPartnerCenterDevicesJob>(job => job.RunAsync(CancellationToken.None));
            if (licenses) jobs.Enqueue<LicenseSyncJob>(job => job.RunAsync(CancellationToken.None));
            await audit.WriteAsync(customerId, actor, Marker, "customer", customerId, "success", new { devices, licenses }, token);
            await tx.CommitAsync(token);
            return FirstSyncStart.Started;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("The first sync could not be queued ({Type}).", ex.GetType().Name);
            return FirstSyncStart.Unavailable;
        }
    }
}

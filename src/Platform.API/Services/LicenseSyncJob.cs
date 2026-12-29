using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services;

internal sealed class LicenseSyncJob(PlatformDbContext db, InventoryRefresh refresh)
{
    internal const string Id = "licenses-partner-center-sync";
    internal static string Schedule => Cron.Hourly(30);
    internal static DateTimeOffset NextRun(DateTimeOffset now)
    {
        var next = new DateTimeOffset(now.UtcDateTime.Date.AddHours(now.UtcDateTime.Hour).AddMinutes(30), TimeSpan.Zero);
        return next > now ? next : next.AddHours(1);
    }

    [DisableConcurrentExecution(timeoutInSeconds: 1)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        var ids = await db.Customers.AsNoTracking().Where(c => c.Status == "active" && c.LicensesSyncEnabled && c.AllowedModules.Contains("licenses"))
            .OrderBy(c => c.Name).ThenBy(c => c.Id).Select(c => c.Id).ToArrayAsync(token);
        var budget = new WaitBudget(WaitBudget.Job);
        var synced = 0;
        var failed = 0;
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var result = await refresh.RunAsync(id, false, RefreshReason.Scheduled, token, budget);
            if (result.Outcome == "synced") synced++;
            if (result.Outcome == "failed") failed++;
        }
        if (failed > 0 && synced == 0)
            throw new InvalidOperationException("The scheduled license sync could not refresh any customers.");
    }
}

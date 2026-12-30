using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

internal sealed class RenewalReminderJob(PlatformDbContext db, IAuditService audit, TimeProvider? clock = null)
{
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        var open = await RenewalWorkflow.Open(db).Select(a => new { a.Id, a.CustomerId }).ToArrayAsync(token);
        foreach (var key in open)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {key.CustomerId} FOR SHARE")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (customer?.Status != "active" || !customer.AllowedModules.Contains("licenses") || !customer.LicensesSyncEnabled) continue;
            var action = await db.LicenseCommerceActions.FromSql($"""
                SELECT * FROM license_commerce_actions WHERE id = {key.Id} AND customer_id = {key.CustomerId}
                AND status IN ('renewal_pending','renewal_approved') FOR UPDATE
                """).SingleOrDefaultAsync(token);
            if (action == null) continue;
            var item = await db.LicenseSubscriptions.AsNoTracking().SingleOrDefaultAsync(s =>
                s.CustomerId == key.CustomerId && s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId, token);
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var reason = RenewalWorkflow.Difference(action, item, customer.LicensesLastSyncSuccessAt, now);
            await RenewalWorkflow.ReviewAsync(action, reason, now, audit, token);
            await RenewalWorkflow.QueueAsync(db, audit, action, now, token);
            await tx.CommitAsync(token);
        }
    }
}

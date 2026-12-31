using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

internal sealed class LicenseNoticeJob(PlatformDbContext db, IAuditService audit, NotificationMail mail, TimeProvider? clock = null)
{
    internal const string Kind = "license_notice";

    [DisableConcurrentExecution(timeoutInSeconds: 1)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Serialize even direct calls and workers whose Hangfire lock was lost.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('license_notice'))", token);
        var settings = await db.NotificationSettings.FromSqlRaw("SELECT * FROM notification_settings FOR SHARE")
            .AsNoTracking().SingleAsync(token);
        if (!settings.Enabled || !(settings.RenewalReminders || settings.ReturnWindowReminders) ||
            !mail.JobsEnabled || mail.SetupMessage(settings) != null) return;
        var recipients = settings.Recipients.Where(NotificationMail.ValidAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (recipients.Length == 0) return;

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var ids = await db.Customers.Where(c => c.Status == "active" && c.LicensesSyncEnabled && c.AllowedModules.Contains("licenses"))
            .OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(token);
        var batch = Guid.NewGuid();
        var records = new List<LicenseNoticeRecord>();
        foreach (var id in ids)
        {
            var inventory = await InventoryAsync(db, id, now, token);
            if (inventory == null) continue;
            var previous = await db.LicenseNotices.AsNoTracking().Where(n => n.CustomerId == id).ToArrayAsync(token);
            var dismissed = previous.Where(n => n.DismissedAt != null)
                .Select(n => (n.PartnerCenterSubscriptionId, n.Occurrence)).ToHashSet();
            var plan = LicenseNoticePlanner.Plan(inventory, now, previous.Select(Key).ToHashSet(), settings.RenewalLeadDays);
            foreach (var notice in plan.Due)
            {
                var key = notice.Key;
                if (!Enabled(settings, key) || dismissed.Contains((key.SubscriptionId, key.Occurrence))) continue;
                records.Add(new()
                {
                    Id = Guid.NewGuid(), CustomerId = id, BatchId = batch, CreatedAt = now,
                    PartnerCenterSubscriptionId = key.SubscriptionId, Kind = key.Kind, Occurrence = key.Occurrence, Stage = key.Stage
                });
            }
        }
        if (records.Count == 0) return;
        db.LicenseNotices.AddRange(records);
        await db.SaveChangesAsync(token);
        db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(recipients, batch, now, kind: Kind));
        await audit.WriteAsync(null, null, "notifications.license_notice", "notification_batch", batch, "success",
            new { deadlineCount = records.Count, recipientCount = recipients.Length }, token);
        await tx.CommitAsync(token);
    }

    private static bool Enabled(NotificationSettings settings, LicenseNoticeKey key) =>
        key.Kind == "return_window" ? settings.ReturnWindowReminders : settings.RenewalReminders;

    private static LicenseNoticeKey Key(LicenseNoticeRecord n) =>
        new(n.CustomerId, n.PartnerCenterSubscriptionId, n.Kind, n.Occurrence, n.Stage);

    internal static async Task<List<LicenseNotice>> RecheckAsync(PlatformDbContext db, NotificationSettings settings,
        NotificationDelivery row, DateTimeOffset now, CancellationToken token)
    {
        var current = new List<LicenseNotice>();
        if (!settings.Enabled || !settings.Recipients.Contains(row.Recipient, StringComparer.OrdinalIgnoreCase) ||
            !NotificationMail.ValidAddress(row.Recipient)) return current;
        var ids = await db.LicenseNotices.Where(n => n.BatchId == row.BatchId).Select(n => n.CustomerId)
            .Distinct().Order().ToArrayAsync(token);
        foreach (var id in ids)
        {
            var inventory = await InventoryAsync(db, id, now, token);
            if (inventory == null) continue;
            // Dismissal locks this customer for update and marks every stage of that occurrence.
            var rows = await db.LicenseNotices.AsNoTracking()
                .Where(n => n.CustomerId == id && n.BatchId == row.BatchId && n.DismissedAt == null).ToArrayAsync(token);
            var keys = rows.Select(Key).Where(k => Enabled(settings, k)).ToArray();
            var stages = keys.Select(k => (k.SubscriptionId, k.Occurrence, k.Stage)).ToHashSet();
            current.AddRange(LicenseNoticePlanner.Recheck(keys, inventory, now, settings.RenewalLeadDays)
                .Where(n => stages.Contains((n.Key.SubscriptionId, n.Key.Occurrence, n.Key.Stage))));
        }
        return current;
    }

    private static async Task<LicenseNoticeInventory?> InventoryAsync(PlatformDbContext db, Guid id, DateTimeOffset now,
        CancellationToken token)
    {
        var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {id} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (customer?.Status != "active" || !customer.LicensesSyncEnabled || !customer.AllowedModules.Contains("licenses") ||
            customer.LicensesLastSyncStatus != "success" || !ReturnWindows.Fresh(customer.LicensesLastSyncSuccessAt, now)) return null;
        var items = await db.LicenseSubscriptions.AsNoTracking()
            .Where(s => s.CustomerId == id && s.LastSeenAt == customer.LicensesLastSyncSuccessAt).ToArrayAsync(token);
        var schedules = new List<LicenseNoticeSchedule>();
        foreach (var item in items)
            if (EndOfTermReading.Parse(item.EndOfTerm, item.EndOfTermReadAt) is { } read && read.IsCurrent(item, now))
                schedules.Add(new(id, item.PartnerCenterSubscriptionId, read.EffectiveDate, read.ReadAt, new(read.Action, read.Quantity)));
        var requests = await db.LicenseCommerceActions.AsNoTracking().Where(a => a.CustomerId == id &&
            (a.Status == "renewal_pending" || a.Status == "renewal_approved" || a.Status == "executed" && a.RenewalDate != null))
            .Select(a => new LicenseCommerceAction
            {
                CustomerId = a.CustomerId, PartnerCenterSubscriptionId = a.PartnerCenterSubscriptionId, Status = a.Status,
                ActionType = a.ActionType, ExecutedAt = a.ExecutedAt, RenewalDate = a.RenewalDate, Metadata = a.Metadata,
                RequestedQuantity = a.RequestedQuantity, RequestedSeatDelta = a.RequestedSeatDelta, RenewalSeats = a.RenewalSeats
            }).ToArrayAsync(token);
        return new(customer, items, requests, schedules);
    }
}

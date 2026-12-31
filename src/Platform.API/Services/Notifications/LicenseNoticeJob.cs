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
        var time = clock ?? TimeProvider.System;
        // A deferred batch can lock a later customer first. Release those locks before
        // planning takes customer locks in the same order as access recovery.
        await using (var resume = await db.Database.BeginTransactionAsync(token))
        {
            var current = await ReadSettingsAsync(token);
            if (current == null) return;
            await LicenseNoticeDelivery.ResumeAsync(db, audit, current, time.GetUtcNow(), token);
            await resume.CommitAsync(token);
        }

        await using var tx = await db.Database.BeginTransactionAsync(token);
        var settings = await ReadSettingsAsync(token);
        if (settings == null) return;
        var now = time.GetUtcNow();
        var ids = await db.Customers.Where(c => c.Status == "active" && c.LicensesSyncEnabled && c.AllowedModules.Contains("licenses"))
            .OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(token);
        var batch = Guid.NewGuid();
        var due = new List<LicenseNotice>();
        foreach (var id in ids)
        {
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {id} FOR SHARE")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (customer == null) continue;
            var inventory = await InventoryAsync(db, customer, now, token);
            if (inventory == null) continue;
            var previous = await db.LicenseNotices.AsNoTracking().Where(n => n.CustomerId == id).ToArrayAsync(token);
            var dismissed = previous.Where(n => n.DismissedAt != null)
                .Select(n => (n.PartnerCenterSubscriptionId, n.Occurrence)).ToHashSet();
            var plan = LicenseNoticePlanner.Plan(inventory, now, previous.Select(Key).ToHashSet(), settings.RenewalLeadDays);
            foreach (var notice in plan.Due)
            {
                var key = notice.Key;
                if (!Enabled(settings, key) || dismissed.Contains((key.SubscriptionId, key.Occurrence))) continue;
                due.Add(notice);
            }
        }
        // Only reserve what this digest will name. Other deadlines compete by urgency next hour.
        var records = LicenseNoticeDigest.Ordered(due).Take(LicenseNoticeDigest.Limit).Select(n => new LicenseNoticeRecord
        {
            Id = Guid.NewGuid(), CustomerId = n.Key.CustomerId, BatchId = batch, CreatedAt = now,
            PartnerCenterSubscriptionId = n.Key.SubscriptionId, Kind = n.Key.Kind, Occurrence = n.Key.Occurrence, Stage = n.Key.Stage
        }).ToArray();
        if (records.Length == 0) return;
        var recipients = settings.Recipients.Where(NotificationMail.ValidAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        db.LicenseNotices.AddRange(records);
        await db.SaveChangesAsync(token);
        db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(recipients, batch, now, kind: Kind));
        await audit.WriteAsync(null, null, "notifications.license_notice", "notification_batch", batch, "success",
            new { deadlineCount = records.Length, recipientCount = recipients.Length }, token);
        await tx.CommitAsync(token);
    }

    private async Task<NotificationSettings?> ReadSettingsAsync(CancellationToken token)
    {
        // Serialize even direct calls and workers whose Hangfire lock was lost.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('license_notice'))", token);
        var settings = await db.NotificationSettings.FromSqlRaw("SELECT * FROM notification_settings FOR SHARE")
            .AsNoTracking().SingleAsync(token);
        if (!settings.Enabled || !(settings.RenewalReminders || settings.ReturnWindowReminders) ||
            !mail.JobsEnabled || mail.SetupMessage(settings) != null ||
            !settings.Recipients.Any(NotificationMail.ValidAddress)) return null;
        return settings;
    }

    internal static bool Enabled(NotificationSettings settings, LicenseNoticeKey key) =>
        key.Kind == "return_window" ? settings.ReturnWindowReminders : settings.RenewalReminders;

    internal static LicenseNoticeKey Key(LicenseNoticeRecord n) =>
        new(n.CustomerId, n.PartnerCenterSubscriptionId, n.Kind, n.Occurrence, n.Stage);

    internal static async Task<LicenseNoticeInventory?> InventoryAsync(PlatformDbContext db, Customer customer,
        DateTimeOffset now, CancellationToken token)
    {
        var id = customer.Id;
        if (customer.Status != "active" || !customer.LicensesSyncEnabled || !customer.AllowedModules.Contains("licenses") ||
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

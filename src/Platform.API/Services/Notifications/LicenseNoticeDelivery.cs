using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

// A waiting delivery without a due time belongs to the hourly planner. Keep its original
// recipients and attempt counts. Deleting a shared key would repeat mail for earlier recipients.
internal static class LicenseNoticeDelivery
{
    internal sealed record Check(List<LicenseNotice> Ready, List<LicenseNoticeRecord> Deferred, int Skipped);

    // Take one snapshot of batch membership at a time. Never split a batch while the SMTP
    // outcome for another address is unknown (a temporary failure can put it back in waiting).
    internal static async Task<Check?> CheckAsync(PlatformDbContext db, Guid batch, NotificationSettings settings,
        DateTimeOffset now, CancellationToken token)
    {
        if (!await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtext({batch.ToString()}), 1) AS \"Value\"")
                .SingleAsync(token) ||
            await db.NotificationOutbox.AnyAsync(n => n.BatchId == batch && n.Status == "typed_sending", token))
            return null;
        var ids = await db.LicenseNotices.Where(n => n.BatchId == batch).Select(n => n.CustomerId).Distinct().ToArrayAsync(token);
        var customers = await db.Customers.FromSql($"""
            SELECT * FROM customers WHERE id = ANY({ids}) ORDER BY id FOR SHARE SKIP LOCKED
            """).AsNoTracking().ToArrayAsync(token);
        if (customers.Length != ids.Length) return null;

        // Read dismissals after the customer locks. Dismissal takes the same lock for update.
        var records = await db.LicenseNotices.Where(n => n.BatchId == batch).ToArrayAsync(token);
        var ready = new List<LicenseNotice>();
        var deferred = new List<LicenseNoticeRecord>();
        var today = SubscriptionDates.LocalDate(now);
        foreach (var customer in customers)
        {
            if (customer.Status != "active" || !customer.LicensesSyncEnabled || !customer.AllowedModules.Contains("licenses"))
                continue;
            var rows = records.Where(n => n.CustomerId == customer.Id && n.DismissedAt == null).ToArray();
            if (rows.Length == 0) continue;
            var inventory = await LicenseNoticeJob.InventoryAsync(db, customer, now, token);
            if (inventory == null)
            {
                deferred.AddRange(rows.Where(n => !Expired(n, today, now)));
                continue;
            }

            // Use the entire supported horizon to distinguish a shortened lead from a replaced term.
            var current = LicenseNoticePlanner.Recheck(rows.Select(LicenseNoticeJob.Key), inventory, now, LicenseNoticePlanner.MaxLead)
                .ToDictionary(n => (n.Key.SubscriptionId, n.Key.Occurrence));
            foreach (var row in rows)
            {
                if (!current.TryGetValue((row.PartnerCenterSubscriptionId, row.Occurrence), out var notice) ||
                    notice.Key.Stage != row.Stage) continue;
                if (!settings.Enabled || !LicenseNoticeJob.Enabled(settings, notice.Key) ||
                    row.Kind != "return_window" && SubscriptionDates.LocalDate(notice.Deadline).DayNumber - today.DayNumber > settings.RenewalLeadDays)
                    deferred.Add(row);
                else ready.Add(notice);
            }
        }
        return new(ready, deferred, records.Length - ready.Count - deferred.Count);
    }

    private static bool Expired(LicenseNoticeRecord n, DateOnly today, DateTimeOffset now) =>
        n.Kind == "return_window"
            ? !DateTimeOffset.TryParse(n.Occurrence, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || end <= now
            : !DateOnly.TryParseExact(n.Occurrence, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day < today;

    internal static async Task DeferAsync(PlatformDbContext db, IAuditService audit, NotificationDelivery row,
        Check check, DateTimeOffset now, CancellationToken token)
    {
        var batch = row.BatchId;
        var recipients = 1;
        if (check.Ready.Count == 0)
        {
            row.DueAt = null;
            row.UpdatedAt = now;
            row.UserErrorReason = null;
        }
        else
        {
            // The verified part can go out immediately. Give the rest its own batch, copying
            // only deliveries still waiting at the split, including this one. Already sent,
            // failed and unconfirmed addresses must never receive the same stage again.
            batch = Guid.NewGuid();
            foreach (var record in check.Deferred) record.BatchId = batch;
            var waiting = await db.NotificationOutbox.AsNoTracking().Where(n => n.BatchId == row.BatchId &&
                n.Kind == LicenseNoticeJob.Kind && n.Status == "typed_waiting").ToArrayAsync(token);
            recipients = waiting.Length;
            foreach (var pending in waiting)
                db.NotificationOutbox.Add(new NotificationDelivery
                {
                    BatchId = batch, Kind = LicenseNoticeJob.Kind, Recipient = pending.Recipient,
                    Status = "typed_waiting", Attempts = pending.Attempts, CreatedAt = now, UpdatedAt = now
                });
        }
        await audit.WriteAsync(null, null, "notifications.deferred", "notification_batch", batch, "success",
            new { originalBatch = row.BatchId, deadlineCount = check.Deferred.Count, recipientCount = recipients }, token);
    }

    internal static async Task ResumeAsync(PlatformDbContext db, IAuditService audit, NotificationSettings settings,
        DateTimeOffset now, CancellationToken token)
    {
        var paused = await db.NotificationOutbox.FromSqlRaw("""
            SELECT * FROM notification_outbox WHERE kind = 'license_notice'
              AND status = 'typed_waiting' AND due_at IS NULL ORDER BY created_at, id FOR UPDATE SKIP LOCKED
            """).ToArrayAsync(token);
        IGrouping<Guid, NotificationDelivery>? nearest = null;
        var earliest = DateTimeOffset.MaxValue;
        foreach (var group in paused.GroupBy(n => n.BatchId))
        {
            var check = await CheckAsync(db, group.Key, settings, now, token);
            if (check == null || check.Ready.Count == 0 && check.Deferred.Count > 0) continue;
            if (check.Ready.Count == 0)
            {
                db.NotificationOutbox.RemoveRange(group);
                await audit.WriteAsync(null, null, "notifications.skipped", "notification_batch", group.Key, "success",
                    new { recipientCount = group.Count() }, token);
                continue;
            }
            // Only deadlines that can actually go out count towards priority.
            var deadline = check.Ready.Min(n => n.Deadline);
            if (deadline >= earliest) continue;
            nearest = group;
            earliest = deadline;
        }

        // Bound catch-up even after a long inventory outage.
        if (nearest == null) return;
        foreach (var delivery in nearest) delivery.DueAt = delivery.UpdatedAt = now;
        await audit.WriteAsync(null, null, "notifications.resumed", "notification_batch", nearest.Key, "success",
            new { recipientCount = nearest.Count() }, token);
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static partial class NotificationRoutes
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class DeadlineChange
    {
        public required Guid NoticeId { get; init; }
        public required bool Dismiss { get; init; }
    }

    private static async Task<LicenseNoticeRecord[]?> DeadlinesAsync(PlatformDbContext db, Guid customerId,
        Guid subscriptionId, CancellationToken token)
    {
        var item = await db.LicenseSubscriptions.AsNoTracking().SingleOrDefaultAsync(s =>
            s.Id == subscriptionId && s.CustomerId == customerId && db.Customers.Any(c => c.Id == customerId &&
                c.Status == "active" && c.AllowedModules.Contains("licenses")), token);
        if (item == null) return null;
        var id = LicenseNoticePlanner.CanonicalId(item.PartnerCenterSubscriptionId);
        var dates = SubscriptionDates.Read(item.RawPayload, item.CommitmentEndAt);
        var term = dates.TermEnd?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var window = dates.CancellationAllowedUntilDate?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        return await db.LicenseNotices.Where(n => n.CustomerId == customerId && n.PartnerCenterSubscriptionId == id &&
            (n.Occurrence == term || n.Occurrence == window)).OrderBy(n => n.CreatedAt).ThenBy(n => n.Id).ToArrayAsync(token);
    }

    private static IResult DeadlineList(LicenseNoticeRecord[]? rows, DateTimeOffset now) =>
        rows == null ? Error(404, "SUBSCRIPTION_NOT_FOUND", "Subscription unavailable. Refresh the list.")
        : Results.Ok(rows.DistinctBy(n => n.Occurrence).Select(n => new
        {
            noticeId = n.Id, returnWindow = n.Kind == "return_window", n.Occurrence, n.DismissedAt,
            canRestore = n.DismissedAt?.AddDays(30) >= now
        }));

    private static async Task<IResult> ReadDeadlinesAsync(Guid customerId, Guid subscriptionId, PlatformDbContext db,
        CancellationToken token) =>
        DeadlineList(await DeadlinesAsync(db, customerId, subscriptionId, token), DateTimeOffset.UtcNow);

    private static async Task<IResult> ChangeDeadlineAsync(Guid customerId, Guid subscriptionId, HttpContext http,
        PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        var bytes = new byte[32769];
        var size = await http.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (size == bytes.Length) return Error(413, "NOTIFICATIONS_SIZE", "The notification settings are too large.");
        var change = JsonSerializer.Deserialize<DeadlineChange>(bytes.AsSpan(0, size), JsonSerializerOptions.Web);
        if (change == null) return Invalid();

        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlAsync($"SELECT id FROM customers WHERE id = {customerId} FOR UPDATE", token);
        var rows = await DeadlinesAsync(db, customerId, subscriptionId, token);
        var notice = rows?.SingleOrDefault(n => n.Id == change.NoticeId);
        if (notice == null) return Error(404, "DEADLINE_NOT_FOUND", "This deadline is unavailable. Refresh the list.");
        var now = DateTimeOffset.UtcNow;
        if (change.Dismiss == (notice.DismissedAt != null))
            return Error(409, "DEADLINE_CHANGED", "This reminder has changed. Reopen the subscription to check it.");
        if (!change.Dismiss && notice.DismissedAt?.AddDays(30) < now)
            return Error(409, "RESTORE_EXPIRED", "The 30 days to restore this reminder have passed.");
        var user = http.GetRequiredResolvedRequestContext().UserId;
        foreach (var row in rows!.Where(n => n.Occurrence == notice.Occurrence))
        {
            row.DismissedAt = change.Dismiss ? now : null;
            row.DismissedBy = change.Dismiss ? user : null;
        }
        await audit.WriteAsync(customerId, user, change.Dismiss ? "notifications.dismissed" : "notifications.restored",
            "license_notice", notice.Id, "success", new { notice.Kind }, token);
        await tx.CommitAsync(token);
        return DeadlineList(rows, now);
    }
}

using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

public static class RenewalWorkflow
{
    public static IQueryable<LicenseCommerceAction> Open(PlatformDbContext db) =>
        db.LicenseCommerceActions.Where(a => a.Status == "renewal_pending" || a.Status == "renewal_approved");

    public static bool Fresh(DateTimeOffset? sync, DateTimeOffset now) => sync >= now.AddHours(-48) && sync <= now;

    public const string Ended = "Ended, waiting for deletion";

    public static bool ActiveTooLate(DateOnly? renewal, DateTimeOffset seen) =>
        renewal is { } date && DateOnly.FromDateTime(seen.UtcDateTime).DayNumber > date.DayNumber + 2;

    public static LicenseVerification Outcome(LicenseCommerceAction action, long? expected, RenewalOffer? offer,
        LicenseSubscription? item, DateTimeOffset sync)
    {
        static DateOnly Day(DateTimeOffset date) => DateOnly.FromDateTime(date.UtcDateTime);
        var target = action.RenewalDate!.Value;
        var unclear = new LicenseVerification(Day(sync) <= target ? "pending" : "uncheckable", sync,
            Reason: "Check the subscription history in Partner Center.", ExpectedTotal: expected, ChecksAgain: Day(sync) > target);
        if (Day(sync) < target || item == null || item.LastSeenAt != sync) return unclear;
        var cancel = action.ActionType == "cancel";
        var status = item.Status?.Trim().ToLowerInvariant();
        if (cancel && status == "active" && Day(sync) > target)
            return new("differs", sync, "Still active", "Check the cancellation in Partner Center.");
        // Weeks later another seat count can come from a change made in Partner Center.
        var late = !cancel && Day(sync) > target.AddDays(7) && item.Quantity != expected;
        if (!cancel && !late && status == "active" && Day(sync) > target && item.Quantity is > 0 && item.Quantity != expected)
            return new("differs", sync, $"{item.Quantity} seats", "Check the seat count in Partner Center.", expected);
        if (!SubscriptionDates.TryCommitment(item, out var start, out var end) || end == null) return unclear;
        if (cancel && Day(end.Value) == target.AddDays(-1) && (start == null || start == action.RenewalCommitmentStart))
        {
            if (status == "deleted") return new("confirmed", sync, "Deleted");
            if (status is "disabled" or "expired")
                return new("pending", sync, Ended, "STYRIMP will check the next license sync.");
        }
        if (status != "active" || start == null || Day(start.Value) != target || start > sync || Day(end.Value) < Day(sync))
            return unclear;
        if (cancel) return new("differs", sync, "Renewed", "Check the renewal in Partner Center.");
        if (offer == null || RenewalOffer.From(item) is not { } actual || item.Quantity is not > 0 || late) return unclear;
        return new(offer == actual && item.Quantity == expected ? "confirmed" : "differs", sync,
            $"{item.Quantity} seats", offer != actual ? "Check the product, term and billing cycle in Partner Center."
                : item.Quantity != expected ? "Check the seat count in Partner Center." : null, expected);
    }

    public static RenewalOption Option(LicenseSubscription item, DateTimeOffset? sync, DateTimeOffset now, bool blocked, string mode)
    {
        var snapshot = RenewalSnapshot.Read(item, cancelling: true);
        var reason = !LicenseRequestPolicy.AllowsRequests(mode) ? "Requests are turned off for this customer."
            : blocked ? "Check the open request for this subscription in Orders."
            : !Fresh(sync, now) ? "Sync licenses to confirm the renewal date and seat count."
            : snapshot == null || snapshot.CommitmentStart > now ? "Check that this is an active new commerce seat subscription with automatic renewal and a known term."
            : snapshot.RenewalDate <= SubscriptionDates.LocalDate(now) ? "The renewal date has arrived. Sync licenses to check the next term."
            : null;
        if (reason == null && item.AutoRenewEnabled == false)
            return new(false, snapshot!.RenewalDate, "A seat reduction at renewal requires auto-renew to be on.") { CancellationPossible = true };
        return new(reason == null, snapshot?.RenewalDate, reason);
    }

    public static string? Difference(LicenseCommerceAction action, LicenseSubscription? item, DateTimeOffset? sync, DateTimeOffset now)
    {
        if (action.RenewalDate < SubscriptionDates.LocalDate(now)) return "passed";
        if (!Fresh(sync, now)) return null;
        if (item == null || LicenseRequestPolicy.IsNoLongerListed(item.Status)) return "missing";
        if (!string.Equals(item.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase)) return "inactive";
        if (item.AutoRenewEnabled == false && action.ActionType != "cancel") return "disabled";
        if (item.Quantity != null && action.RenewalSeats != item.Quantity) return "seats";
        var snapshot = RenewalSnapshot.Read(item, action.ActionType == "cancel");
        if (snapshot == null) return null;
        if (action.RenewalCommitmentStart != snapshot.CommitmentStart) return "start";
        return action.RenewalDate != snapshot.RenewalDate ? "date" : null;
    }

    public static async Task ReviewAsync(LicenseCommerceAction action, string? code, DateTimeOffset now,
        IAuditService audit, CancellationToken token)
    {
        if (code == null || action.RenewalReviewAt != null) return;
        action.RenewalReviewReason = code;
        action.RenewalReviewAt = action.UpdatedAt = now;
        await audit.WriteAsync(action.CustomerId, null, "licenses.commerce_action.review", "license_commerce_action",
            action.Id, "success", new { action.RenewalDate, reason = code }, token);
    }

    public static RenewalSummary? Summary(LicenseCommerceAction action, DateTimeOffset now, bool confirmed = true)
    {
        if (action.RenewalDate is not { } date) return null;
        var original = Snapshot(action);
        var phase = RenewalRequestPolicy.State(original, confirmed ? original : null, action.Status, now);
        var reason = phase == RenewalState.CompletedByPerson ? null : action.RenewalReviewReason;
        if (phase == RenewalState.NeedsReview) reason ??= "passed";
        var state = phase switch
        {
            RenewalState.CompletedByPerson => "completed",
            RenewalState.Cancelled => "closed",
            _ when reason != null => "needs_review",
            RenewalState.Unconfirmed => "unconfirmed",
            RenewalState.Due => "due",
            RenewalState.DueSoon => "due_soon",
            RenewalState.WaitingForApproval => "waiting",
            _ => "approved"
        };
        return new(date, action.RenewalSeats!.Value, state, reason switch
        {
            "passed" => "The renewal date has passed. Check the subscription in Partner Center.",
            "missing" => "Microsoft no longer lists this subscription. Check Partner Center.",
            "inactive" => "The subscription is no longer active. Check Partner Center.",
            "disabled" => "Auto-renew is off. Check what happens at the end of the term in Partner Center.",
            "seats" => "The seat count has changed. Check the current total in Partner Center.",
            "start" => "The commitment start has changed. Check the current term in Partner Center.",
            "date" => "The renewal date has changed. Check the current term in Partner Center.",
            _ => null
        });
    }

    private static RenewalSnapshot Snapshot(LicenseCommerceAction action) =>
        new(action.CustomerId, action.PartnerCenterSubscriptionId!, action.RenewalSeats!.Value,
            action.RenewalCommitmentStart!.Value, action.RenewalDate!.Value);

    public static string? Stage(LicenseCommerceAction action, DateTimeOffset now)
    {
        if (action.Status is not ("renewal_pending" or "renewal_approved")) return null;
        if (action.RenewalReviewAt != null) return "needs_review";
        var original = Snapshot(action);
        return RenewalRequestPolicy.Reminder(original, original, action.Status, now, true, new HashSet<RenewalReminder>()) switch
        {
            RenewalReminder.NeedsReview => "needs_review",
            RenewalReminder.Due => "due",
            RenewalReminder.LastTermDay => "last_day",
            RenewalReminder.DueSoon => "due_soon",
            _ => null
        };
    }

    // The creator or hourly job holds the request lock until both mail and audit have been saved.
    public static async Task QueueAsync(PlatformDbContext db, IAuditService audit, LicenseCommerceAction action,
        DateTimeOffset now, CancellationToken token)
    {
        if (Stage(action, now) is not { } stage) return;
        if (!await db.Customers.AnyAsync(c => c.Id == action.CustomerId && c.Status == "active" &&
            c.AllowedModules.Contains("licenses") && c.LicensesSyncEnabled, token)) return;
        var recipients = await db.NotificationSettings.Where(s => s.Enabled).Select(s => s.Recipients).SingleOrDefaultAsync(token);
        if (recipients == null) return;
        var previous = await db.NotificationOutbox.Where(n => n.RequestId == action.Id && n.Reminder == stage)
            .Select(n => n.Recipient).ToListAsync(token);
        var missing = recipients.Except(previous, StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length == 0) return;
        db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(missing, Guid.NewGuid(), now, action.Id, "renewal_reminder", stage));
        await audit.WriteAsync(action.CustomerId, null, "notifications.renewal_reminder", "license_commerce_action", action.Id,
            "success", new { action.RenewalDate, stage, recipientCount = missing.Length }, token);
    }
}

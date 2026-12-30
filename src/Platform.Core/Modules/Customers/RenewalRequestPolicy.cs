using System.Text.Json;
using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

public enum RenewalState { Unconfirmed, WaitingForApproval, Approved, DueSoon, Due, NeedsReview, CompletedByPerson, Cancelled }
public enum RenewalReminder { DueSoon, LastTermDay, Due, NeedsReview }

/// <summary>Capture only from a successful fresh read of a verified new commerce seat subscription.
/// Pass null for a failed read. Never substitute a cached end or infer the term from billing frequency.</summary>
public sealed record RenewalSnapshot(Guid CustomerId, string SubscriptionId, int Seats,
    DateTimeOffset CommitmentStart, DateOnly RenewalDate)
{
    /// <param name="cancelling">Automatic renewal off is how a cancellation gets scheduled, so it stays readable then.</param>
    public static RenewalSnapshot? Read(LicenseSubscription? subscription, bool cancelling = false)
    {
        if (subscription?.RawPayload == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(subscription.RawPayload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // A legacy offer GUID or a billing interval alone cannot confirm new commerce.
            var offer = subscription.OfferId?.Split(':', StringSplitOptions.TrimEntries);
            var confirmed = offer is { Length: >= 3 } && offer.All(x => x.Length > 0) &&
                root.TryGetProperty("billingType", out var billing) && billing.ValueKind == JsonValueKind.String &&
                string.Equals(billing.GetString(), "license", StringComparison.OrdinalIgnoreCase);
            var start = SubscriptionDates.ReadDate(root, "commitmentStartDate", true)
                ?? SubscriptionDates.ReadDate(root, "commitmentStartDateTime");
            // PostgreSQL stores microseconds.
            return Capture(subscription, confirmed, start?.AddTicks(-(start.Value.Ticks % 10)), cancelling);
        }
        catch (JsonException) { return null; }
    }

    public static RenewalSnapshot? Capture(LicenseSubscription? subscription, bool confirmedNewCommerce,
        DateTimeOffset? commitmentStart, bool cancelling = false)
    {
        if (!confirmedNewCommerce || subscription is not { Quantity: > 0, AutoRenewEnabled: not null } ||
            (subscription.AutoRenewEnabled == false && !cancelling) ||
            string.IsNullOrWhiteSpace(subscription.PartnerCenterSubscriptionId) ||
            !string.Equals(subscription.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase) ||
            LicenseRequestPolicy.IsUsageBased(subscription) ||
            commitmentStart is not { Year: > 1 and < 9999 } start ||
            SubscriptionDates.Read(subscription.RawPayload).TermEnd is not { Year: < 9999 } end)
            return null;

        // Microsoft includes the full UTC end day. Convert the following midnight only once.
        var renewal = end.AddDays(1);
        if (start >= renewal || renewal.Year == 9999) return null;
        return new(subscription.CustomerId, subscription.PartnerCenterSubscriptionId, subscription.Quantity.Value,
            start, SubscriptionDates.LocalDate(renewal));
    }
}

public static class RenewalRequestPolicy
{
    // Supply license actions only (exclude Azure entitlements). Unknown open states
    // also block a second request, including during a version change.
    public static bool HasConflict(LicenseSubscription subscription, IEnumerable<LicenseCommerceAction> licenseActions) =>
        licenseActions.Any(a => a.CustomerId == subscription.CustomerId &&
            string.Equals(a.PartnerCenterSubscriptionId, subscription.PartnerCenterSubscriptionId, StringComparison.OrdinalIgnoreCase) &&
            LicenseRequestPolicy.TargetsExistingSubscription(a.ActionType) &&
            a.Status is not ("executed" or "cancelled" or "rejected" or "failed"));

    // Run after normal license validation. Null target means now. Check conflicts under
    // the same subscription lock for both immediate and renewal requests.
    public static void Validate(string action, int? newTotal, int? delta, int currentSeats,
        DateOnly? target, RenewalSnapshot? fresh, DateTimeOffset now, bool hasOpenRequest)
    {
        if (hasOpenRequest)
            throw new LicenseRequestRejectedException("This subscription already has an open request. Check Orders before requesting another change.");

        if (action == "change_quantity")
        {
            long? total = newTotal ?? (long)currentSeats + delta;
            if (currentSeats <= 0 || (newTotal is null) == (delta is null) ||
                total is null or < 1 or > int.MaxValue || total == currentSeats)
                throw new LicenseRequestRejectedException("Check the current seat count and enter a different positive total.");
            if (target is null) return;
            if (total > currentSeats)
                throw new LicenseRequestRejectedException("Choose a lower seat count for renewal. Request additional seats now.");
        }
        else if (action != "cancel" || newTotal != null || delta != null)
            throw new LicenseRequestRejectedException("Choose a seat change or cancellation.");

        if (target is null) return;
        if (fresh == null || fresh.Seats != currentSeats || fresh.CommitmentStart > now ||
            fresh.RenewalDate != target || target <= SubscriptionDates.LocalDate(now))
            throw new LicenseRequestRejectedException("The renewal details could not be confirmed. Refresh the subscription and check the date and seats.");
    }

    // Persist review when first observed. A later matching read cannot clear it.
    public static RenewalState State(RenewalSnapshot original, RenewalSnapshot? fresh,
        string status, DateTimeOffset now)
    {
        if (status == "executed") return RenewalState.CompletedByPerson;
        if (status is "cancelled" or "rejected") return RenewalState.Cancelled;
        var days = DaysLeft(original, now);
        if (days < 0 || original.CommitmentStart > now || status is not ("renewal_pending" or "renewal_approved"))
            return RenewalState.NeedsReview;
        if (fresh == null) return RenewalState.Unconfirmed;
        if (fresh != original) return RenewalState.NeedsReview;
        return days switch
        {
            0 => RenewalState.Due,
            <= 7 => RenewalState.DueSoon,
            _ => status == "renewal_pending" ? RenewalState.WaitingForApproval : RenewalState.Approved
        };
    }

    // For enabled partner recipients only, including requests still awaiting approval.
    // Re-evaluate before delivery. Record the stage atomically with the outbox batch.
    public static RenewalReminder? Reminder(RenewalSnapshot original, RenewalSnapshot? fresh,
        string status, DateTimeOffset now, bool partnerMailEnabled, IReadOnlySet<RenewalReminder> queued)
    {
        if (!partnerMailEnabled) return null;
        var state = State(original, fresh, status, now);
        RenewalReminder? stage = state switch
        {
            RenewalState.CompletedByPerson or RenewalState.Cancelled => null,
            RenewalState.NeedsReview => RenewalReminder.NeedsReview,
            _ => DaysLeft(original, now) switch
            {
                0 => RenewalReminder.Due,
                1 => RenewalReminder.LastTermDay,
                <= 7 => RenewalReminder.DueSoon,
                _ => null
            }
        };
        return stage.HasValue && !queued.Contains(stage.Value) ? stage : null;
    }

    private static int DaysLeft(RenewalSnapshot original, DateTimeOffset now) =>
        original.RenewalDate.DayNumber - SubscriptionDates.LocalDate(now).DayNumber;
}

using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed class LicenseVerificationJob(PlatformDbContext db, IAuditService audit,
    Lazy<IPartnerCenterAdapter> adapter, InventoryRefresh refresh, TimeProvider? clock = null)
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    [DisableConcurrentExecution(timeoutInSeconds: 1)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        var now = Now;
        var oldest = now.AddHours(-48);
        var today = Day(now);
        var completedLicenses = LicenseRequestPolicy.AzureRequests(db.LicenseCommerceActions, false)
            .Where(a => a.Status == "executed" && a.ExecutedAt != null && a.PartnerCenterSubscriptionId != null);
        var candidates = await (from a in completedLicenses
            join c in db.Customers on a.CustomerId equals c.Id
            where (a.ActionType == "change_quantity" || a.ActionType == "cancel" || a.ActionType == "suspend" || a.ActionType == "reactivate") &&
                c.Status == "active" && c.LicensesSyncEnabled && c.AllowedModules.Contains("licenses") &&
                c.LicensesLastSyncSuccessAt >= oldest && c.LicensesLastSyncSuccessAt <= now && c.LicensesLastSyncSuccessAt > a.ExecutedAt &&
                (a.Metadata == null || !EF.Functions.JsonExists(a.Metadata, "verification") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":null}""") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"pending"}}""") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"differs"}}""") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"uncheckable","checksAgain":true}}"""))
            select new
            {
                Request = new LicenseCommerceAction
                {
                    Id = a.Id, CustomerId = a.CustomerId, PartnerCenterSubscriptionId = a.PartnerCenterSubscriptionId,
                    ActionType = a.ActionType, ExecutedAt = a.ExecutedAt, Metadata = a.Metadata, RenewalDate = a.RenewalDate,
                    RenewalSeats = a.RenewalSeats, RequestedQuantity = a.RequestedQuantity, RequestedSeatDelta = a.RequestedSeatDelta
                },
                c.PartnerCenterId, c.LicensesLastSyncSuccessAt,
                // Microsoft may drop a scheduled instruction when the subscription changes now, so a request
                // for the renewal stays under watch. Only another request for a renewal replaces it.
                Superseded = completedLicenses.Any(later => later.CustomerId == a.CustomerId && later.Id != a.Id &&
                    (a.RenewalDate == null || later.RenewalDate != null) &&
                    later.PartnerCenterSubscriptionId!.ToLower() == a.PartnerCenterSubscriptionId!.ToLower() && later.ExecutedAt >= a.ExecutedAt)
            }).ToArrayAsync(token);

        var reads = 0;
        // A failed attempt also takes a turn. New completions join behind older outstanding reads.
        var queue = from row in candidates
                    let entry = LicenseCommerceService.VerificationQueueEntry(row.Request, now)
                    where entry.State is null or "pending" or "differs"
                    orderby entry.LastAttempt ?? row.Request.ExecutedAt, row.Request.Id
                    select (row, entry.State);
        foreach (var (row, state) in queue)
        {
            var key = row.Request;
            // Keep the provider call and pacing outside the transaction. Recheck the target and
            // the sync under lock before using the answer, even when suspension raced the read.
            SubscriptionDetails? details = null;
            string? failure = null;
            var readAt = now;
            if ((!row.Superseded || state == "differs") && key.RenewalDate > today &&
                Guid.TryParse(key.PartnerCenterSubscriptionId, out var id) && id != Guid.Empty)
            {
                if (reads >= 50) continue;
                if (reads++ > 0) await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                try
                {
                    readAt = Now;
                    details = await refresh.ReadForVerificationAsync(key.CustomerId, adapter.Value, row.PartnerCenterId, id, token);
                    if (details == null) continue;
                }
                catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { return; }
                catch (Exception ex) when (ex is InvalidOperationException || PartnerCenterFailure.Is(ex, token))
                {
                    failure = ex is PartnerCenterApiException { StatusCode: HttpStatusCode.Conflict }
                        ? "Renewal is in progress. Check again tomorrow." : "The end of term could not be read. Check Partner Center.";
                }
            }

            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {key.CustomerId} FOR NO KEY UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (customer?.Status != "active" || !customer.LicensesSyncEnabled || !customer.AllowedModules.Contains("licenses") ||
                customer.LicensesLastSyncSuccessAt is not { } sync || !RenewalWorkflow.Fresh(sync, Now)) continue;
            var action = await db.LicenseCommerceActions.FromSql($"""
                SELECT * FROM license_commerce_actions WHERE id = {key.Id} AND customer_id = {key.CustomerId}
                AND status = 'executed' FOR UPDATE SKIP LOCKED
                """).SingleOrDefaultAsync(token);
            if (action?.ExecutedAt is not { } completed || sync <= completed || completed != key.ExecutedAt ||
                customer.PartnerCenterId != row.PartnerCenterId || action.PartnerCenterSubscriptionId != key.PartnerCenterSubscriptionId ||
                action.RenewalDate != key.RenewalDate || (action.RenewalDate != null && sync != row.LicensesLastSyncSuccessAt)) continue;
            var (expected, offer, check) = LicenseCommerceService.VerificationData(action, now);
            var previous = check?.State;
            if (previous is not (null or "pending" or "differs") && check is not { State: "uncheckable", ChecksAgain: true }) continue;
            var renewal = action.RenewalDate != null;
            // Completion holds FOR SHARE on the customer. Recheck after taking the conflicting
            // lock, so another request cannot finish between this check and the audit.
            // Older versions stored one GUID in several spellings, so the IDs are compared here and not in SQL.
            var same = PartnerCenterAdapter.SubscriptionIdComparer.Instance;
            var laterRequests = (await completedLicenses
                .Where(later => later.CustomerId == key.CustomerId && later.Id != key.Id && later.ExecutedAt >= completed)
                .Select(later => new { later.PartnerCenterSubscriptionId, later.ActionType, later.RenewalDate, later.ExecutedAt })
                .ToArrayAsync(token)).Where(later => same.Equals(later.PartnerCenterSubscriptionId, action.PartnerCenterSubscriptionId)).ToArray();
            var superseded = previous != "differs" && laterRequests.Any(later => !renewal || later.RenewalDate != null);
            // Seats changed after the renewal no longer show what the renewal did.
            DateTimeOffset? seatsChanged = null;
            if (action is { RenewalDate: { } day, ActionType: "change_quantity" })
            {
                DateTimeOffset renewed = new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                seatsChanged = laterRequests.Where(later => later.ActionType == "change_quantity" && later.RenewalDate == null &&
                    later.ExecutedAt >= renewed).Max(later => later.ExecutedAt);
            }
            var stored = (await db.LicenseSubscriptions.Where(s => s.CustomerId == key.CustomerId).OrderBy(s => s.LastSeenAt).ThenBy(s => s.Id)
                .Select(s => new { s.Id, s.PartnerCenterSubscriptionId }).ToArrayAsync(token))
                .LastOrDefault(s => same.Equals(s.PartnerCenterSubscriptionId, action.PartnerCenterSubscriptionId))?.Id;
            var item = stored == null ? null : await db.LicenseSubscriptions.AsNoTracking().SingleAsync(s => s.Id == stored, token);
            LicenseVerification result;
            // Read after the later request, active, and with everything as requested.
            var corrected = previous == "differs" && sync > seatsChanged && item?.LastSeenAt == sync && item.Quantity == expected &&
                string.Equals(item.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase) && (offer == null || RenewalOffer.From(item) == offer);
            if (seatsChanged != null)
            {
                // A known difference stays until the later request has brought the requested total. Neither confirms the renewal.
                if (previous == "differs" && !corrected) continue;
                result = new("uncheckable", sync, Reason: "The seats were changed again after the renewal. Check the history in Partner Center.");
            }
            else if (superseded)
                result = new("uncheckable", sync, Reason: "Another request was completed for this subscription. Check its history in Partner Center.");
            // A change that was completed long before its first check says little about today's subscription.
            else if (action.RenewalDate == null && previous == null && now - completed > TimeSpan.FromDays(7))
                result = new("uncheckable", sync, Reason: "The request was completed too long before the first check. Check its history in Partner Center.");
            else if (action.RenewalDate == null)
                result = Immediate(action.ActionType, expected, item, completed, sync);
            else if (action.RenewalDate <= today)
            {
                if (Day(sync) < action.RenewalDate) continue;
                result = Outcome(action, expected, offer, item, sync);
                // Seen active well after the renewal, so a later end belongs to something else.
                if (check is { State: "differs", Observed: "Still active" or "Renewed", ReadAt: { } seen } &&
                    Day(seen) > action.RenewalDate.Value.AddDays(2) && result.State is "pending" or "confirmed")
                    result = new("uncheckable", sync, result.Observed, "The subscription was still active after the renewal. Check its history in Partner Center.");
            }
            else
                result = Scheduled(action, expected, offer, item, details, readAt, failure);

            if (result == check || JsonNode.Parse(action.Metadata ?? "{}") is not JsonObject metadata) continue;
            // Keep the evidence and its date. Rotate failed detail attempts behind other reads.
            if (previous == "differs" && !corrected && (result.State == "pending" && result is { MatchesAtLastCheck: false, Observed: not Ended } ||
                result is { State: "uncheckable", Observed: not "Deleted" }))
            {
                if (action.RenewalDate is null || action.RenewalDate <= today) continue;
                metadata["attemptedAt"] = readAt;
                result = check!;
            }
            else
            {
                metadata.Remove("attemptedAt");
                metadata["verification"] = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
            }
            action.Metadata = metadata.ToJsonString();
            if (result.State == previous)
                await db.SaveChangesAsync(token);
            else
                await audit.WriteAsync(key.CustomerId, null, "licenses.commerce_action.verified", "license_commerce_action",
                    key.Id, "success", new { previous, result.State, result.ReadAt }, token);
            await tx.CommitAsync(token);
        }
    }

    internal static LicenseVerification Immediate(string type, long? expected, LicenseSubscription? item,
        DateTimeOffset completed, DateTimeOffset sync)
    {
        var status = item?.Status?.Trim().ToLowerInvariant();
        // The inventory retains old deleted rows when Microsoft stops returning them.
        if (status == "deleted" && item!.LastSeenAt != sync) status = "not_returned";
        var matches = type switch
        {
            "cancel" => status == "deleted",
            "suspend" => status == "suspended",
            "reactivate" => status == "active",
            "change_quantity" => expected > 0 && item?.Quantity == expected && !LicenseRequestPolicy.IsNoLongerListed(status),
            _ => false
        };
        var observed = status switch
        {
            "not_returned" => "No longer listed",
            "deleted" => "Deleted",
            _ when type == "change_quantity" && item?.Quantity is int seats => $"{seats} seats",
            "active" => "Active",
            "suspended" => "Suspended",
            _ => "Unknown"
        };
        if (type == "cancel" && status == "not_returned")
            return new(sync >= completed.AddHours(26) ? "uncheckable" : "pending", sync, observed,
                "The subscription is missing from the list. Check for deletion in Partner Center.",
                ChecksAgain: sync >= completed.AddHours(26));
        var state = matches ? "confirmed" : sync - completed >= TimeSpan.FromHours(26) ? "differs" : "pending";
        return new(state, sync, observed, state switch
        {
            "confirmed" => "Partner Center reported the requested change.",
            "differs" => "Check the change in Partner Center.",
            _ => "The requested change has not appeared yet."
        }, expected);
    }

    private const string Ended = "Ended, waiting for deletion";

    private static DateOnly Day(DateTimeOffset date) => DateOnly.FromDateTime(date.UtcDateTime);

    internal static LicenseVerification Scheduled(LicenseCommerceAction action, long? expected, RenewalOffer? offer,
        LicenseSubscription? item, SubscriptionDetails? details, DateTimeOffset readAt, string? failure = null)
    {
        var target = action.RenewalDate!.Value;
        var lastDay = target.AddDays(-1);
        var unclear = new LicenseVerification("pending", readAt, Reason: failure ?? "Check the scheduled action in Partner Center.", ExpectedTotal: expected);
        if (details == null || item == null || Day(readAt) >= target ||
            !string.Equals(item.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase) ||
            !SubscriptionDates.TryCommitment(item, out var start, out var end) || end == null || Day(end.Value) != lastDay ||
            start != null && start != action.RenewalCommitmentStart ||
            details.CommitmentStart != null && details.CommitmentStart != action.RenewalCommitmentStart ||
            details.CommitmentEnd is { } until && Day(until) != lastDay ||
            (details.EndOfTerm.EffectiveDate is { } date ? Day(date) != lastDay && Day(date) != target : details.CommitmentEnd == null))
            return unclear;

        var cancel = action.ActionType == "cancel";
        var term = details.EndOfTerm;
        var observed = term.State switch
        {
            "cancel" => "Cancels at term end",
            "renew" => "Renews",
            "extended" => "Extended service term",
            "change" when term.Offer != null && (cancel || offer != null) => $"Renews with {term.Quantity} seats",
            "unknown" when details.AutoRenewOff == true => "Auto-renew off without a scheduled action",
            "unknown" when details.AutoRenewOff == false => "Auto-renew on without a scheduled action",
            _ => null
        };
        if (observed == null) return unclear;
        if (term.State == "unknown" && details.AutoRenewOff == false && readAt - action.ExecutedAt < TimeSpan.FromHours(26))
            return unclear with { Observed = observed };
        var matches = cancel ? term.State == "cancel" : term.State == "change" && term.Quantity == expected && term.Offer == offer;
        return matches
            ? new("pending", readAt, observed, "STYRIMP will check again until renewal.", expected, MatchesAtLastCheck: true)
            : new("differs", readAt, observed, "Check the scheduled action and offer in Partner Center.", expected);
    }

    internal static LicenseVerification Outcome(LicenseCommerceAction action, long? expected, RenewalOffer? offer,
        LicenseSubscription? item, DateTimeOffset sync)
    {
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
}

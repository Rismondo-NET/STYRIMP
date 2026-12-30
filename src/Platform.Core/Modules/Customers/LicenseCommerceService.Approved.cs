using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;

namespace Platform.Core.Modules.Customers;

public sealed partial class LicenseCommerceService
{
    // Only requests created with a known starting point can acquire a hint. Never
    // reconstruct it from today's inventory, even for an absolute seat request.
    private sealed record SubscriptionIdentity(Guid Customer, string Tenant, string Partner, Guid Row, string Subscription, RenewalOffer Offer);
    private sealed record SubscriptionState(SubscriptionIdentity Id, DateTimeOffset Start, DateOnly End, int? Seats, string Status)
    {
        public static SubscriptionState? Read(Customer customer, LicenseSubscription? item, DateTimeOffset now)
        {
            if (customer.Status != "active" || !customer.LicensesSyncEnabled || !customer.AllowedModules.Contains("licenses") ||
                string.IsNullOrWhiteSpace(customer.TenantId) || string.IsNullOrWhiteSpace(customer.PartnerCenterId) ||
                customer.LicensesLastSyncStatus != "success" || customer.LicensesLastSyncSuccessAt is not { } sync ||
                customer.LicensesLastSyncAttemptAt != sync || !RenewalWorkflow.Fresh(sync, now) ||
                item == null || item.LastSeenAt != sync || item.CustomerId != customer.Id ||
                item.IsAzurePlan || LicenseRequestPolicy.IsUsageBased(item) || RenewalOffer.From(item) is not { } offer ||
                !SubscriptionDates.TryCommitment(item, out var start, out var end) || start == null || end == null || start > sync)
                return null;

            using var doc = JsonDocument.Parse(item.RawPayload!); // TryCommitment validated the object and start.
            bool Agrees(string key, string expected) => !doc.RootElement.TryGetProperty(key, out var value) ||
                value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), expected, StringComparison.OrdinalIgnoreCase);
            if (!Agrees("id", item.PartnerCenterSubscriptionId) || !Agrees("customerId", customer.PartnerCenterId) ||
                !Agrees("tenantId", customer.TenantId) || !Agrees("productId", offer.Product) ||
                !Agrees("termDuration", offer.Term) || !Agrees("billingCycle", offer.Cycle)) return null;
            return new(new(customer.Id, customer.TenantId, customer.PartnerCenterId, item.Id, item.PartnerCenterSubscriptionId, offer),
                start.Value, DateOnly.FromDateTime(end.Value.UtcDateTime), item.Quantity, item.Status?.Trim().ToLowerInvariant() ?? "");
        }
    }

    private sealed record RequestedChange(SubscriptionState Before, string ExpectedStatus, DateOnly? MatchedEnd = null)
    {
        private static string? Target(string type, long? total, SubscriptionState before) => (type, before.Status) switch
        {
            ("change_quantity", "active") when before.Seats > 0 && total is > 0 and <= int.MaxValue && total != before.Seats => "active",
            ("cancel", "active") when total == null => "deleted",
            ("suspend", "active") when total == null => "suspended",
            ("reactivate", "suspended") when total == null => "active",
            _ => null
        };

        // The basket sends the SKU part number. Other clients can supply the SKU ID.
        public static bool Consistent(LicenseSubscription item, string? offer, string? sku, string? term, string? cycle)
        {
            static bool Same(string? provided, string? actual) =>
                provided == null || string.Equals(provided, actual, StringComparison.OrdinalIgnoreCase);
            return Same(offer, item.OfferId) && (Same(sku, item.SkuPartNumber) || Same(sku, item.SkuId)) &&
                Same(term, item.TermDuration) && Same(cycle, item.BillingCycle);
        }

        public static RequestedChange? Capture(Customer customer, LicenseSubscription item,
            CreateLicenseCommerceActionInput input, long? total, DateTimeOffset now) =>
            Consistent(item, input.TargetOfferId, input.TargetSkuId, input.TermDuration, input.BillingPlan) &&
            SubscriptionState.Read(customer, item, now) is { } before && before.End >= DateOnly.FromDateTime(now.UtcDateTime) &&
            Target(input.ActionType, total, before) is { } target ? new(before, target) : null;

        public bool ValidFor(LicenseCommerceAction action, long? total) =>
            ExpectedStatus != null && ExpectedStatus == Target(action.ActionType, total, Before) &&
            (action.ActionType != "change_quantity" || (action.RequestedQuantity.HasValue != action.RequestedSeatDelta.HasValue &&
                total == (action.RequestedQuantity ?? (long?)Before.Seats + action.RequestedSeatDelta)));
    }

    private sealed record Evidence(LicenseCommerceAction Action, Customer Customer, LicenseSubscription? Item, bool Ambiguous)
    {
        // A null change permanently rules out attribution. A successful read that
        // leaves the target must be remembered even when nobody opened Orders.
        public (RequestedChange? Change, VisibleLicenseChange? Hint) Evaluate(RequestMetadata data, DateTimeOffset now)
        {
            var total = data.ExpectedTotal;
            if (Ambiguous || data.AzureSubscription || data.RequestedChange is not { Before: { Id: { } id } before } change ||
                Action.CustomerId != id.Customer || Action.PartnerCenterSubscriptionId != id.Subscription ||
                !change.ValidFor(Action, total) || SubscriptionState.Read(Customer, Item, now) is not { } current ||
                !RequestedChange.Consistent(Item!, Action.TargetOfferId, Action.TargetSkuId, data.TermDuration, data.BillingPlan) ||
                current.Id != id || change.MatchedEnd != null && change.MatchedEnd != current.End)
                return default;
            var sync = Item!.LastSeenAt;
            if (current == before) return change.MatchedEnd != null ? default : (change, null);
            if (Action.Status is not ("approved" or "renewal_approved") ||
                data.Decisions.LastOrDefault() is not { DecisionType: "approve" } approval ||
                approval.At < Action.CreatedAt || sync <= approval.At) return default;

            string? observed;
            if (Action.RenewalDate is { } date)
            {
                if (Action.Status != "renewal_approved" || date.DayNumber != before.End.DayNumber + 1 ||
                    Action.RenewalCommitmentStart != before.Start || Action.RenewalSeats != before.Seats ||
                    Action.ActionType is not ("change_quantity" or "cancel")) return default;
                var outcome = RenewalWorkflow.Outcome(Action, total, data.RenewalOffer, Item, sync);
                if (change.MatchedEnd == null && outcome.State == "pending" && Action.ActionType == "cancel" && current.Start == before.Start &&
                    current.End == before.End && current.Status is "disabled" or "expired") return (change, null);
                if (outcome.State != "confirmed") return default;
                observed = outcome.Observed;
            }
            else
            {
                if (Action.Status != "approved" || current.Start != before.Start || current.End != before.End ||
                    current.End < DateOnly.FromDateTime(sync.UtcDateTime) || current.Status != change.ExpectedStatus ||
                    Action.ActionType == "change_quantity" && current.Seats != total) return default;
                observed = Action.ActionType switch
                {
                    "change_quantity" => $"{total} seats",
                    "cancel" => "Deleted",
                    "suspend" => "Suspended",
                    _ => "Active"
                };
            }
            return (change with { MatchedEnd = current.End }, new(observed!, sync));
        }
    }

    // Count across the customer's whole inventory and request history, independent
    // of the current page or filters. A completed overlapping request also competes.
    private IQueryable<Evidence> EvidenceFor(IQueryable<LicenseCommerceAction> requests)
    {
        var licenses = LicenseRequestPolicy.AzureRequests(dbContext.LicenseCommerceActions, false);
        return from a in requests
               join c in dbContext.Customers on a.CustomerId equals c.Id
               where a.Metadata != null && EF.Functions.JsonExists(a.Metadata, "requestedChange")
               let id = a.PartnerCenterSubscriptionId!.ToLower()
               select new Evidence(a, c, dbContext.LicenseSubscriptions.FirstOrDefault(s =>
                   s.CustomerId == a.CustomerId && s.PartnerCenterSubscriptionId == a.PartnerCenterSubscriptionId),
                   dbContext.LicenseSubscriptions.Count(s => s.CustomerId == a.CustomerId && s.PartnerCenterSubscriptionId.ToLower() == id) != 1 ||
                   licenses.Any(b => b.CustomerId == a.CustomerId && b.Id != a.Id && b.PartnerCenterSubscriptionId!.ToLower() == id &&
                       (b.ExecutedAt >= a.CreatedAt || b.Status != "executed" && b.Status != "cancelled" && b.Status != "rejected" && b.Status != "failed")));
    }

    private async Task RecordChangesAsync(Guid customerId, DateTimeOffset now, CancellationToken token)
    {
        foreach (var row in await EvidenceFor(OpenLicenseRequests(customerId)).ToListAsync(token))
        {
            var data = RequestMetadata.ForDisplay(row.Action.Metadata);
            var (change, hint) = row.Evaluate(data, now);
            if (change == data.RequestedChange) continue;
            data.RequestedChange = change;
            row.Action.Metadata = JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
            await auditService.WriteAsync(customerId, null, "licenses.commerce_action.observed", "license_commerce_action",
                row.Action.Id, "success", new { readAt = now, observed = hint?.Observed }, token);
        }
    }

    private async Task<Dictionary<Guid, VisibleLicenseChange>> VisibleChangesAsync(IEnumerable<LicenseCommerceAction> requests,
        AuthenticatedUserContext actor, CancellationToken token)
    {
        if (!LicenseRequestPolicy.IsAdmin(actor)) return [];
        var ids = requests.Where(a => a.Status is "approved" or "renewal_approved").Select(a => a.Id).ToArray();
        if (ids.Length == 0) return [];
        var result = new Dictionary<Guid, VisibleLicenseChange>();
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var rows = EvidenceFor(dbContext.LicenseCommerceActions.Where(a => ids.Contains(a.Id))).AsNoTracking();
        foreach (var row in await rows.ToListAsync(token))
        {
            var data = RequestMetadata.ForDisplay(row.Action.Metadata);
            if (data.RequestedChange?.MatchedEnd != null && row.Evaluate(data, now).Hint is { } hint) result.Add(row.Action.Id, hint);
        }
        return result;
    }
}

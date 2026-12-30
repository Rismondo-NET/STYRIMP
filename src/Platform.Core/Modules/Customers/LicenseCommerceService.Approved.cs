using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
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
            if (doc.RootElement.TryGetProperty("id", out var rawId) && (rawId.ValueKind != JsonValueKind.String ||
                !PartnerCenterAdapter.SubscriptionIdComparer.Instance.Equals(rawId.GetString(), item.PartnerCenterSubscriptionId)) ||
                !Agrees("customerId", customer.PartnerCenterId) ||
                !Agrees("tenantId", customer.TenantId) || !Agrees("productId", offer.Product) ||
                !Agrees("termDuration", offer.Term) || !Agrees("billingCycle", offer.Cycle)) return null;
            return new(new(customer.Id, customer.TenantId, customer.PartnerCenterId, item.Id, item.PartnerCenterSubscriptionId, offer),
                start.Value, DateOnly.FromDateTime(end.Value.UtcDateTime), item.Quantity, item.Status?.Trim().ToLowerInvariant() ?? "");
        }
    }

    private sealed record RequestedChange(SubscriptionState Before, string ExpectedStatus,
        DateTimeOffset StartedAt, DateTimeOffset ProcessedAt, DateTimeOffset? ApprovedAt = null,
        DateOnly? MatchedEnd = null, DateTimeOffset? MatchedSince = null)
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
            Target(input.ActionType, total, before) is { } target ? new(before, target, item.LastSeenAt, item.LastSeenAt) : null;

        public bool ValidFor(LicenseCommerceAction action, long? total) =>
            ExpectedStatus != null && ExpectedStatus == Target(action.ActionType, total, Before) &&
            (action.ActionType != "change_quantity" || (action.RequestedQuantity.HasValue != action.RequestedSeatDelta.HasValue &&
                total == (action.RequestedQuantity ?? (long?)Before.Seats + action.RequestedSeatDelta)));
    }

    private sealed record Evidence(LicenseCommerceAction Action, Customer Customer, LicenseSubscription? Item, bool Ambiguous, RequestMetadata Data)
    {
        // A null change permanently rules out attribution. A successful read that
        // leaves the target must be remembered even when nobody opened Orders.
        public (RequestedChange? Change, VisibleLicenseChange? Hint) Evaluate(DateTimeOffset now, DateTimeOffset? previousSync)
        {
            var data = Data;
            var total = data.ExpectedTotal;
            if (Ambiguous || data.AzureSubscription || data.RequestedChange is not { Before: { Id: { } id } before } change ||
                change.StartedAt == default || change.StartedAt > Action.CreatedAt || change.ProcessedAt != previousSync ||
                change.ProcessedAt < change.StartedAt || change.ProcessedAt > Customer.LicensesLastSyncSuccessAt ||
                Action.CustomerId != id.Customer || Action.PartnerCenterSubscriptionId != id.Subscription ||
                !change.ValidFor(Action, total) || SubscriptionState.Read(Customer, Item, now) is not { } current ||
                !RequestedChange.Consistent(Item!, Action.TargetOfferId, Action.TargetSkuId, data.TermDuration, data.BillingPlan) ||
                current.Id != id || change.MatchedEnd != null && change.MatchedEnd != current.End)
                return default;
            var sync = Item!.LastSeenAt;
            var approved = Action.Status is "approved" or "renewal_approved";
            if (approved && (data.Decisions.LastOrDefault() is not { DecisionType: "approve" } approval ||
                approval.At < Action.CreatedAt || approval.At != change.ApprovedAt)) return default;
            if (Action.ActionType == "cancel" && current.Status == "active" &&
                RenewalWorkflow.ActiveTooLate(Action.RenewalDate, sync)) return default;

            change = change with { ProcessedAt = sync };
            if (current == before) return change.MatchedEnd != null ? default : (change, null);
            if (!approved || sync <= change.ApprovedAt) return default;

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
            return (change with { MatchedEnd = current.End, MatchedSince = change.MatchedSince ?? sync }, new(observed!, sync));
        }
    }

    // A previous completion can still explain this change until a confirming read
    // predates the starting inventory. Never credit the same renewal twice.
    private static bool Competes(LicenseCommerceAction other, LicenseCommerceAction action, DateTimeOffset started)
    {
        if (other.Id == action.Id) return false;
        if (other.Status != "executed" || other.RenewalDate != null && other.RenewalDate == action.RenewalDate) return true;
        // Validate the record as it is stored. A confirmation read after the start must stay one, and is compared below.
        var check = VerificationData(other, DateTimeOffset.MaxValue).Check;
        // A change made long before the starting inventory is in it, even when nobody can check it any more.
        if (other.RenewalDate == null && check is null or { State: "uncheckable", ChecksAgain: false } &&
            other.ExecutedAt < started.AddDays(-7)) return false;
        return check is not { State: "confirmed", ReadAt: { } read } || read > started;
    }

    private async Task<List<Evidence>> EvidenceForAsync(IReadOnlyCollection<LicenseCommerceAction> requests,
        CancellationToken token, Customer? synced = null, List<LicenseSubscription>? inventory = null)
    {
        var result = new List<Evidence>();
        if (requests.Count == 0) return result;
        var ids = requests.Select(a => a.CustomerId).Distinct().ToArray();
        var customers = synced == null
            ? await dbContext.Customers.AsNoTracking().Where(c => ids.Contains(c.Id)).ToListAsync(token)
            : [synced];
        // Read only the subscriptions in question. This also finds other spellings of a GUID, and the exact comparison follows below.
        static string Bare(string id) => id.ToLowerInvariant().Replace("-", "").Replace("{", "").Replace("}", "").Replace("(", "").Replace(")", "");
        var keys = requests.Where(a => a.PartnerCenterSubscriptionId != null).Select(a => Bare(a.PartnerCenterSubscriptionId!)).Distinct().ToArray();
        inventory ??= await dbContext.LicenseSubscriptions.AsNoTracking().Where(s => ids.Contains(s.CustomerId) &&
            keys.Contains(s.PartnerCenterSubscriptionId.ToLower().Replace("-", "").Replace("{", "").Replace("}", "").Replace("(", "").Replace(")", "")))
            .ToListAsync(token);
        var others = await LicenseRequestPolicy.AzureRequests(dbContext.LicenseCommerceActions.AsNoTracking(), false)
            .Where(a => ids.Contains(a.CustomerId) && a.PartnerCenterSubscriptionId != null &&
                keys.Contains(a.PartnerCenterSubscriptionId.ToLower().Replace("-", "").Replace("{", "").Replace("}", "").Replace("(", "").Replace(")", "")) &&
                a.Status != "cancelled" && a.Status != "rejected" && a.Status != "failed")
            .Select(a => new LicenseCommerceAction
            {
                Id = a.Id, CustomerId = a.CustomerId, PartnerCenterSubscriptionId = a.PartnerCenterSubscriptionId,
                ActionType = a.ActionType, Status = a.Status, Metadata = a.Metadata, ExecutedAt = a.ExecutedAt,
                RenewalDate = a.RenewalDate, RenewalSeats = a.RenewalSeats,
                RequestedQuantity = a.RequestedQuantity, RequestedSeatDelta = a.RequestedSeatDelta
            }).ToListAsync(token);

        var subscriptions = inventory.ToLookup(s => s.CustomerId);
        var history = others.ToLookup(a => a.CustomerId);
        var candidates = requests.ToLookup(a => a.CustomerId);
        var comparer = PartnerCenterAdapter.SubscriptionIdComparer.Instance;
        foreach (var customer in customers)
        {
            var items = subscriptions[customer.Id].ToLookup(s => s.PartnerCenterSubscriptionId, comparer);
            var actions = history[customer.Id].ToLookup(a => a.PartnerCenterSubscriptionId!, comparer);
            foreach (var action in candidates[customer.Id])
            {
                var data = RequestMetadata.ForDisplay(action.Metadata);
                if (data.RequestedChange == null || action.PartnerCenterSubscriptionId is not { } id) continue;
                var matches = items[id];
                var ambiguous = matches.Count() != 1 || actions[id].Any(a => Competes(a, action, data.RequestedChange.StartedAt));
                result.Add(new(action, customer, matches.FirstOrDefault(), ambiguous, data));
            }
        }
        return result;
    }

    // The inventory has already been saved. A missed sync breaks the chain, so a
    // rollback or an older version cannot leave a previous observation usable.
    private async Task RecordChangesAsync(Customer customer, List<LicenseSubscription> inventory, DateTimeOffset? previousSync,
        DateTimeOffset now, IDbContextTransaction transaction, CancellationToken token)
    {
        const string point = "approved_changes";
        await transaction.CreateSavepointAsync(point, token);
        try
        {
            var requests = await OpenLicenseRequests(customer.Id)
                .Where(a => a.Metadata != null && EF.Functions.JsonExists(a.Metadata, "requestedChange")).ToListAsync(token);
            var changes = new List<(Guid Id, string? Observed)>();
            foreach (var row in await EvidenceForAsync(requests, token, customer, inventory))
            {
                var (change, hint) = row.Evaluate(now, previousSync);
                // Every sync moves the read time on. Activity only records a first match and a request that is ruled out.
                if (row.Data.RequestedChange!.MatchedSince != change?.MatchedSince || change == null) changes.Add((row.Action.Id, hint?.Observed));
                row.Data.RequestedChange = change;
                row.Action.Metadata = JsonSerializer.Serialize(row.Data, JsonSerializerOptions.Web);
            }
            await dbContext.SaveChangesAsync(token);
            foreach (var (id, observed) in changes)
                await auditService.WriteAsync(customer.Id, null, "licenses.commerce_action.observed", "license_commerce_action",
                    id, "success", new { readAt = now, observed }, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            await transaction.RollbackToSavepointAsync(point, token);
            foreach (var entry in dbContext.ChangeTracker.Entries().Where(e => e.Entity is LicenseCommerceAction or AuditEvent).ToArray())
                entry.State = EntityState.Detached;
            logger.LogWarning("License request hints could not be saved ({Type}).", ex.GetType().Name);
        }
    }

    private async Task<Dictionary<Guid, VisibleLicenseChange>> VisibleChangesAsync(IEnumerable<LicenseCommerceAction> requests,
        AuthenticatedUserContext actor, CancellationToken token)
    {
        if (!LicenseRequestPolicy.IsAdmin(actor)) return [];
        var candidates = requests.Where(a => a.Status is "approved" or "renewal_approved" &&
            RequestMetadata.ForDisplay(a.Metadata).RequestedChange?.MatchedSince != null).ToArray();
        var result = new Dictionary<Guid, VisibleLicenseChange>();
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        foreach (var row in await EvidenceForAsync(candidates, token))
            if (row.Data.RequestedChange?.MatchedSince != null &&
                row.Evaluate(now, row.Customer.LicensesLastSyncSuccessAt).Hint is { } hint) result.Add(row.Action.Id, hint);
        return result;
    }
}

using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

public sealed partial class LicenseCommerceService
{
    // The customer SHARE lock keeps sync from replacing inventory. Older inventories
    // can contain several spellings of a GUID. Lock all of them in the same order.
    private async Task<List<LicenseSubscription>> LockSubscriptionsAsync(Guid customerId, string? id, bool canOpenAzure,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(id)) return [];
        var keys = await dbContext.LicenseSubscriptions.Where(s => s.CustomerId == customerId)
            .Select(s => new { s.Id, s.PartnerCenterSubscriptionId }).ToArrayAsync(token);
        var ids = keys.Where(s => PartnerCenterAdapter.SubscriptionIdComparer.Instance.Equals(s.PartnerCenterSubscriptionId, id))
            .Select(s => s.Id).ToArray();
        var locked = dbContext.LicenseSubscriptions.FromSql($"""
            SELECT * FROM license_subscriptions WHERE customer_id = {customerId}
            AND id = ANY({ids}) ORDER BY id FOR UPDATE
            """);
        return await LicenseRequestPolicy.VisibleSubscriptions(locked, canOpenAzure).AsNoTracking().ToListAsync(token);
    }

    // One snapshot after the subscription lock. A concurrent completion is either
    // still open or already completed, never invisible between two queries.
    private async Task<string?> SubscriptionBlockAsync(Guid customerId, string subscriptionId,
        LicenseCommerceAction? reopening, bool staff, CancellationToken token)
    {
        var candidates = OpenLicenseRequests(customerId);
        if (reopening != null)
        {
            var completed = LicenseRequestPolicy.AzureRequests(dbContext.LicenseCommerceActions, false).Where(a =>
                a.CustomerId == customerId && a.Id != reopening.Id && a.PartnerCenterSubscriptionId != null &&
                a.Status == "executed" && (a.ExecutedAt == null || a.ExecutedAt >= reopening.ExecutedAt));
            candidates = candidates.Concat(completed);
        }
        var rows = await candidates.Select(a => new { a.Id, a.Status, a.PartnerCenterSubscriptionId }).ToArrayAsync(token);
        var blocker = rows.FirstOrDefault(a => PartnerCenterAdapter.SubscriptionIdComparer.Instance.Equals(
            a.PartnerCenterSubscriptionId, subscriptionId));
        if (blocker == null) return null;
        if (!staff) return "This subscription already has an open request. You can withdraw a waiting request in Orders or ask your partner to close an approved one.";
        return blocker.Status == "executed"
            ? $"Another completion for this subscription blocks reopening. Check request {blocker.Id} in Orders."
            : $"This subscription already has an open request. Check request {blocker.Id} in Orders.";
    }

    private async Task<LicenseSubscription?> CheckReopenAsync(Customer customer, LicenseCommerceAction action,
        RequestMetadata metadata, ILicenseOfferList? offers, CancellationToken token)
    {
        if (!customer.AllowedModules.Contains("licenses"))
            throw new LicenseRequestRejectedException("Licenses is off for this customer. Check the customer settings.", true);
        if (action.ActionType == "buy")
        {
            // Older, unnormalised purchases may carry a subscription ID.
            // They cannot safely be treated as an independent new purchase.
            if (action.PartnerCenterSubscriptionId != null)
                throw new RequestConflictException(action.Status, "This purchase already refers to a subscription. Check that subscription before recording a new request.");
            // Requests do not store a price. Keep the submitted product and terms,
            // even if today's catalogue uses another title or price.
            if (offers == null || !await offers.IsCurrentAsync(token))
                throw new RequestConflictException(action.Status, "The price list changed. Check the current offer and try again.");
            try
            {
                offers.Check(new()
                {
                    ActionType = "buy", TargetOfferId = action.TargetOfferId, TargetSkuId = action.TargetSkuId,
                    TermDuration = metadata.TermDuration, BillingPlan = metadata.BillingPlan
                });
            }
            catch (LicenseRequestRejectedException)
            {
                throw new RequestConflictException(action.Status, "This offer or term is no longer available. Choose a new offer in the catalogue.");
            }
            return null;
        }

        var rows = await LockSubscriptionsAsync(customer.Id, action.PartnerCenterSubscriptionId, false, token);
        var item = rows.SingleOrDefault(s => s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId);
        if (!TryGetExpectedTotal(action, metadata, out var expected))
            throw new RequestConflictException(action.Status, "The original request details do not agree. Check the subscription history in Partner Center.");
        // A completion can trigger a sync before the hourly job records its verdict.
        // Check all spellings returned by that sync, including a confirmed deletion.
        if (action.RenewalDate == null && action.ExecutedAt is { } completed &&
            customer.LicensesLastSyncSuccessAt is { } sync && sync > completed)
        {
            if (rows.Any(s => s.LastSeenAt == sync &&
                ImmediateOutcome(action.ActionType, expected, s, completed, sync).State == "confirmed"))
                throw new RequestConflictException(action.Status, "Partner Center already shows the requested change. Check the subscription before recording a new request.");
        }
        if (item == null || item.IsAzurePlan || LicenseRequestPolicy.IsNoLongerListed(item.Status) ||
            item.LastSeenAt != customer.LicensesLastSyncSuccessAt)
            throw new RequestConflictException(action.Status, "The subscription is missing from the latest license inventory. Sync licenses and check the subscription.");
        if (await SubscriptionBlockAsync(customer.Id, item.PartnerCenterSubscriptionId, action, true, token) is { } block)
            throw new RequestConflictException(action.Status, block);
        if (!RequestedChange.Consistent(item, action.TargetOfferId, action.TargetSkuId, metadata.TermDuration, metadata.BillingPlan) ||
            (metadata.RenewalOffer ?? metadata.RequestedChange?.Before?.Id?.Offer) is { } offer && RenewalOffer.From(item) != offer)
            throw new RequestConflictException(action.Status, "The subscription offer or term changed. Check the current offer and record a new request.");
        if (action.RenewalDate is { } date)
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var (_, issue) = CheckRenewal(item, customer.LicensesLastSyncSuccessAt, now, customer.PartnerCenterId, customer.TenantId);
            if (issue != null) throw new RequestConflictException(action.Status, issue);
            if (RenewalSnapshot.Read(item, action.ActionType == "cancel") is not { } snapshot ||
                snapshot.RenewalDate != date || snapshot.CommitmentStart != action.RenewalCommitmentStart ||
                snapshot.Seats != action.RenewalSeats)
                throw new RequestConflictException(action.Status, "The original renewal no longer matches the subscription. Check the current term and seats.");
        }
        return item;
    }
}

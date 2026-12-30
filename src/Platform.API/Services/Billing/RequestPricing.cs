using System.Data;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services.Billing;

internal sealed record SeatSelection(Guid SubscriptionId, int CurrentQuantity, int Quantity);
internal sealed record SeatPrice(Guid SubscriptionId, int Quantity, string? BillingCycle, decimal? UnitPrice);
internal sealed record SeatPrices(string Currency, DateOnly? ListMonth, SeatPrice[] Items, bool IsEstimate = true);
internal sealed record RequestEstimate(string Currency, DateOnly? ListMonth, string? BillingCycle, int? Seats,
    decimal? Total, decimal? PartnerCost, bool IsEstimate = true);

internal sealed partial class EstimateService
{
    private IQueryable<LicenseSubscription> ActiveSeats(Guid customerId) =>
        LicenseRequestPolicy.VisibleSubscriptions(db.LicenseSubscriptions, canOpenAzure: false).AsNoTracking()
            .Where(s => s.CustomerId == customerId && s.Status != null && s.Status.ToLower() == "active");

    private static ProductKey? SeatKey(LicenseSubscription? item) =>
        item is { Quantity: > 0 } && !LicenseRequestPolicy.IsUsageBased(item) ? Pricing.Identify(item) : null;

    internal async Task<SeatPrices> SeatPricesAsync(Guid customerId, SeatSelection[] items, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var now = DateTimeOffset.UtcNow;
        var ids = items.Select(i => i.SubscriptionId).Distinct().ToArray();
        var rows = await ActiveSeats(customerId).Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, token);
        var keys = items.Select(i => rows.TryGetValue(i.SubscriptionId, out var row) && row.Quantity == i.CurrentQuantity
            ? SeatKey(row) : null).ToArray();
        var book = await LoadAsync(customerId, keys, now, token);
        await snapshot.CommitAsync(token);
        // Return only the selling price per added seat. The resulting total determines the quantity tier.
        return new(book.Currency, book.List?.Month, items.Select((item, index) =>
        {
            var key = keys[index];
            return new SeatPrice(item.SubscriptionId, item.Quantity, key?.Plan,
                key == null ? null : SellingPrice(book.Rows[key], item.Quantity, now, book.Markup));
        }).ToArray());
    }

    internal async Task<RequestEstimate> RequestAsync(Guid customerId, Guid requestId, LicenseCatalog catalog, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var now = DateTimeOffset.UtcNow;
        var action = await db.LicenseCommerceActions.AsNoTracking().SingleOrDefaultAsync(a =>
            a.CustomerId == customerId && a.Id == requestId && (a.ActionType == "buy" || a.ActionType == "change_quantity") &&
            db.Customers.Any(c => c.Id == customerId && c.Status == "active"), token)
            ?? throw new BillingError("License request not found. Refresh Orders.", 404);
        var buy = action.ActionType == "buy";
        var item = buy ? null : await ActiveSeats(customerId)
            .SingleOrDefaultAsync(s => s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId, token);
        var selection = LicenseCommerceService.EstimateSelection(action, item);
        ProductKey? key = null;
        if (buy && selection is { Term: { } term, Plan: { } plan } &&
            LicenseOfferChecker.Identify(new() { TargetOfferId = action.TargetOfferId, TargetSkuId = action.TargetSkuId }) is { } offer)
            key = new(offer.Product, offer.Sku, term.ToUpperInvariant(), Pricing.Plan(plan), "COMMERCIAL");
        if (!buy && selection?.Seats > 0) key = SeatKey(item);

        var book = await LoadAsync(customerId, [key], now, token);
        await snapshot.CommitAsync(token);
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var row = key != null && selection is { } target ? Pricing.Match(book.Rows[key], target.Quantity, day) : null;
        if (buy && row != null && book.List != null)
        {
            var offers = await catalog.RowsAsync(book.List, token);
            var matches = offers.Where(r => r.ProductId == row.ProductId && r.SkuId == row.SkuId).ToArray();
            if (LicenseCatalog.Effective(matches, day).SingleOrDefault()?.Trial != false) row = null;
        }
        var seats = selection?.Seats;
        var price = row != null && seats is int count ? Pricing.Calculate(row, book.Markup, count) : null;
        return new(book.Currency, book.List?.Month, key?.Plan, seats, price?.Total, price?.Cost * seats);
    }
}

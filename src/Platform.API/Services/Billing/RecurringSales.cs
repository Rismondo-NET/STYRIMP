using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services.Billing;

internal sealed record SalesTotal(string Currency, string BillingCycle, int Subscriptions, int Unpriced,
    decimal? SellingPrice, decimal? PartnerCost, decimal? Margin, decimal? MarginPercent, decimal? CostWithoutSellingPrice)
{
    internal static SalesTotal[] Group(IEnumerable<AdminLine> lines) => lines
        .GroupBy(l => (l.Subscription.Currency, l.Subscription.BillingCycle))
        .OrderBy(g => g.Key.Currency).ThenBy(g => g.Key.BillingCycle)
        .Select(group =>
        {
            // Sum rounded unit costs at the purchased quantity. Never subtract an unmatched cost from sales.
            var priced = group.Where(l => l.Subscription.Total.HasValue && l.Pricing != null).ToArray();
            decimal? sales = priced.Length == 0 ? null : priced.Sum(l => l.Subscription.Total!.Value);
            decimal? cost = priced.Length == 0 ? null : priced.Sum(l => l.Pricing!.Cost * l.Subscription.Quantity!.Value);
            var margin = sales - cost;
            var unmatched = group.Where(l => l.Subscription.Total == null && l.Pricing != null).ToArray();
            return new SalesTotal(group.Key.Currency, group.Key.BillingCycle, group.Count(), group.Count() - priced.Length,
                sales, cost, margin, sales is > 0 ? Pricing.RoundPrice(margin!.Value * 100m / sales.Value) : null,
                unmatched.Length == 0 ? null : unmatched.Sum(l => l.Pricing!.Cost * l.Subscription.Quantity!.Value));
        }).ToArray();
}

internal sealed record SalesCustomer(Guid Id, string Name, bool MarkupMissing, DateTimeOffset? SubscriptionsReadAt,
    string? LastSyncStatus, bool InventoryStale, SalesTotal[] Totals)
{
    public int Unpriced => Totals.Sum(t => t.Unpriced);
    public bool Incomplete => InventoryStale || Unpriced > 0;
}

internal sealed record RecurringSales(DateTimeOffset AsOf, SalesCustomer[] Customers, SalesTotal[] Totals, int NotIncluded)
{
    public bool Incomplete => Customers.Any(c => c.Incomplete);
    public int Unpriced => Totals.Sum(t => t.Unpriced);
}

internal sealed partial class EstimateService
{
    internal async Task<RecurringSales> RecurringSalesAsync(CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var settings = await db.BillingSettings.AsNoTracking().SingleAsync(token);
        // Without the Licenses module no scheduled read fills in subscriptions. Such a customer would keep the report
        // incomplete forever, so it is counted apart until something is stored.
        var active = await db.Customers.AsNoTracking().Where(c => c.Status == "active").OrderBy(c => c.Name).ThenBy(c => c.Id)
            .Select(c => new { c.Id, c.Name, Market = c.BillingMarket ?? settings.Market,
                Markup = c.BillingMarkupPercent ?? settings.MarkupPercent, c.LicensesLastSyncSuccessAt, c.LicensesLastSyncStatus,
                Listed = c.AllowedModules.Contains("licenses") || ActiveSubscriptions().Any(s => s.CustomerId == c.Id) })
            .ToListAsync(token);
        var customers = active.Where(c => c.Listed).ToList();
        var ids = customers.Select(c => c.Id).ToArray();
        var subscriptions = await ActiveSubscriptions().Where(s => ids.Contains(s.CustomerId)).ToListAsync(token);
        var identified = subscriptions.Select(s => (Sub: s, Key: Pricing.Identify(s))).ToLookup(pair => pair.Sub.CustomerId);
        var keys = identified.SelectMany(group => group).Select(pair => pair.Key).OfType<ProductKey>().Distinct().ToArray();
        var products = keys.Select(k => k.Product).Distinct().ToArray();
        var skus = keys.Select(k => k.Sku).Distinct().ToArray();
        var markets = customers.Select(c => c.Market).Distinct().ToArray();
        // One query for all current lists and relevant prices, including both sides of the market match.
        List<PriceListItem> prices = products.Length == 0 ? [] : await (
            from list in CurrentLists(day)
            join row in EffectiveRows(settings.Currency, day, products)
                on new { UploadId = list.Id, list.Market } equals new { row.UploadId, row.Market }
            where markets.Contains(list.Market) && skus.Contains(row.SkuId)
            select row).ToListAsync(token);
        await snapshot.CommitAsync(token);

        var books = prices.GroupBy(i => i.Market).ToDictionary(g => g.Key, g => g.ToLookup(RowKey));
        var empty = Array.Empty<PriceListItem>().ToLookup(RowKey);
        var all = new List<AdminLine>(subscriptions.Count);
        var result = customers.Select(customer =>
        {
            var book = books.GetValueOrDefault(customer.Market, empty);
            var lines = identified[customer.Id].Select(pair =>
                EstimateLine(pair.Sub, pair.Key, book, customer.Markup, settings.Currency, now)).ToArray();
            all.AddRange(lines);
            var read = customer.LicensesLastSyncSuccessAt;
            var stale = !RenewalWorkflow.Fresh(read, now) || customer.LicensesLastSyncStatus is "failed" or "error";
            return new SalesCustomer(customer.Id, customer.Name, customer.Markup == null, read, customer.LicensesLastSyncStatus,
                stale, SalesTotal.Group(lines));
        }).ToArray();
        return new(now, result, SalesTotal.Group(all), active.Count(c => !c.Listed && c.LicensesLastSyncSuccessAt == null));
    }
}

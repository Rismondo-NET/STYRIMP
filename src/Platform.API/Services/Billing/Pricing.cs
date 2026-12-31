using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services.Billing;

internal sealed record Region(string Market, string Currency);
internal static class Regions
{
    internal static IReadOnlyDictionary<string, string> Countries => BillingCountries.All;
    internal static DateOnly Month
    {
        get
        {
            var now = DateTime.UtcNow;
            return new(now.Year, now.Month, 1);
        }
    }
    internal static async Task<Region[]> InUseAsync(PlatformDbContext db, CancellationToken token)
    {
        var settings = await db.BillingSettings.AsNoTracking().SingleAsync(token);
        var regions = await db.Customers.AsNoTracking().Select(c =>
            new Region(c.BillingMarket ?? settings.Market, settings.Currency)).Distinct().ToListAsync(token);
        return regions.Append(new Region(settings.Market, settings.Currency)).Distinct().ToArray();
    }
}

internal sealed record ProductKey(string Product, string Sku, string Term, string Plan, string Segment);
internal sealed record Breakdown(decimal Cost, decimal? MarkupPercent, decimal? SellingPrice, decimal? ErpPrice, decimal? Total, bool AboveErp);
internal sealed record CustomerPrice(decimal? UnitPrice, string Currency, string BillingCycle, DateOnly? ListMonth, bool IsEstimate = true);
internal sealed record OfferPrice(string Product, decimal? UnitPrice, int Quantity);
internal sealed record OfferPrices(string Currency, DateOnly? ListMonth, OfferPrice[] Items, bool IsEstimate = true);
internal sealed record CustomerLine(Guid Id, string Name, int? Quantity, string BillingCycle, DateTimeOffset? TermEnd,
    bool? AutoRenew, decimal? UnitPrice, decimal? Total, string Currency, bool NoEndDate = false);
internal sealed record RecurringTotal(string Currency, string BillingCycle, decimal Amount);
internal sealed record CustomerEstimate(DateTimeOffset AsOf, DateOnly? ListMonth, CustomerLine[] Subscriptions, RecurringTotal[] Totals,
    DateTimeOffset? SubscriptionsReadAt, string? LastSyncStatus, bool IsEstimate = true);
internal sealed record AdminLine(CustomerLine Subscription, Breakdown? Pricing, int? DaysToRenewal);
internal sealed record AdminEstimate(DateTimeOffset AsOf, DateOnly? ListMonth, AdminLine[] Subscriptions, RecurringTotal[] Totals,
    DateTimeOffset? SubscriptionsReadAt, string? LastSyncStatus, bool IsEstimate = true)
{
    internal CustomerEstimate ForCustomer() => new(AsOf, ListMonth, Subscriptions.Select(s => s.Subscription).ToArray(), Totals, SubscriptionsReadAt, LastSyncStatus);
}

internal static class Pricing
{
    internal static decimal? AzureMarkup(Customer customer, BillingSettings settings) =>
        customer.AzureMarkupPercent ?? settings.AzureMarkupPercent ?? customer.BillingMarkupPercent ?? settings.MarkupPercent;

    internal static string Sku(string value) => value.All(char.IsAsciiDigit) && value.Length != 0
        ? value.TrimStart('0').PadLeft(1, '0') : value.ToUpperInvariant();
    internal static string Plan(string plan) => plan.Trim().ToUpperInvariant() switch
    {
        "ANNUALLY" or "YEARLY" => "ANNUAL",
        var other => other
    };
    internal static bool ValidMarkup(decimal? value) => value is null || value is >= 0 and <= 1000 && decimal.Round(value.Value, 2) == value;

    internal static decimal RoundPrice(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    internal static int BillingPeriods(PriceListItem item) =>
        (item.TermDuration, item.BillingPlan) switch
        {
            ("P1M", "MONTHLY") or ("P1Y", "ANNUAL") or ("P3Y", "TRIENNIAL") => 1,
            ("P1Y", "MONTHLY") => 12,
            ("P3Y", "MONTHLY") => 36,
            ("P3Y", "ANNUAL") => 3,
            _ => 0
        };

    internal static Breakdown? Calculate(PriceListItem item, decimal? markup, int quantity)
    {
        var periods = BillingPeriods(item);
        if (periods == 0 || !ValidMarkup(markup) || quantity <= 0) return null;
        decimal Round(decimal amount) => RoundPrice(amount / periods);
        decimal? unit = markup == null ? null : Round(item.UnitPrice * (1m + markup.Value / 100m));
        decimal? erp = item.ErpPrice == null ? null : Round(item.ErpPrice.Value);
        return new(Round(item.UnitPrice), markup, unit, erp, unit * quantity, unit > erp);
    }

    internal static ProductKey? Identify(LicenseSubscription subscription)
    {
        string? product = null, segment = null;
        var sku = subscription.SkuId?.Trim();
        if (!string.IsNullOrWhiteSpace(subscription.RawPayload))
        {
            try
            {
                using var doc = JsonDocument.Parse(subscription.RawPayload);
                string? Text(string key) => doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()?.Trim() : null;
                product = Text("productId");
                segment = Text("segment");
            }
            catch (JsonException) { return null; }
        }
        if (subscription.OfferId?.Split(':') is [var p, var s, ..])
        {
            if ((product != null && !product.Equals(p, StringComparison.OrdinalIgnoreCase)) ||
                (sku != null && Sku(sku) != Sku(s))) return null;
            product = p;
            sku = s;
        }
        return string.IsNullOrWhiteSpace(product) || string.IsNullOrWhiteSpace(sku) ? null :
            new(product.ToUpperInvariant(), Sku(sku), subscription.TermDuration?.ToUpperInvariant() ?? "",
                Plan(subscription.BillingCycle ?? ""), (segment ?? "Commercial").ToUpperInvariant());
    }

    // Keep only the best effective range, even when many rows overlap or tie.
    internal struct Winner
    {
        private PriceListItem? best;
        internal bool Conflict { get; private set; }
        internal PriceListItem? Value => Conflict ? null : best;

        internal void Include(PriceListItem row)
        {
            var end = row.EffectiveEnd ?? DateOnly.MaxValue;
            var priorEnd = best?.EffectiveEnd ?? DateOnly.MaxValue;
            if (best == null || end < priorEnd || (end == priorEnd && row.EffectiveStart > best.EffectiveStart))
            {
                best = row;
                Conflict = false;
            }
            else if (end == priorEnd && row.EffectiveStart == best.EffectiveStart &&
                (row.UnitPrice != best.UnitPrice || row.ErpPrice != best.ErpPrice))
                Conflict = true;
        }
    }

    internal static PriceListItem? Match(IEnumerable<PriceListItem> rows, int quantity, DateOnly day)
    {
        var winner = new Winner();
        foreach (var row in rows)
            if (row.EffectiveStart <= day && (row.EffectiveEnd == null || row.EffectiveEnd >= day)
                && (row.TierMin == null || row.TierMin <= quantity) && (row.TierMax == null || row.TierMax >= quantity))
                winner.Include(row);
        return winner.Value;
    }

    internal static RecurringTotal[] Totals(IEnumerable<CustomerLine> lines) => lines.Where(l => l.Total.HasValue)
        .GroupBy(l => (l.Currency, l.BillingCycle))
        .Select(g => new RecurringTotal(g.Key.Currency, g.Key.BillingCycle, g.Sum(s => s.Total!.Value))).ToArray();
}

internal sealed partial class EstimateService(PlatformDbContext db)
{
    private async Task<(PriceListUpload? List, decimal? Markup, string Currency, Customer Customer, ILookup<ProductKey, PriceListItem> Rows)>
        LoadAsync(Guid customerId, IEnumerable<ProductKey?> keys, DateTimeOffset now, CancellationToken token, bool forDocument = false)
    {
        var settings = await db.BillingSettings.AsNoTracking().SingleAsync(token);
        var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customerId, token)
            ?? throw new BillingError("Customer not found. Choose another customer.", 404);
        var market = customer.BillingMarket ?? settings.Market;
        if (forDocument && customer.Status != "active")
            throw new BillingError("This customer is suspended. Reactivate the customer before creating an estimate.", 409);
        if (forDocument && (string.IsNullOrWhiteSpace(market) || !Regions.Countries.ContainsKey(market)))
            throw new BillingError("Set a billing country for this customer before creating an estimate.");
        var currency = settings.Currency;
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var list = await CurrentLists(day).SingleOrDefaultAsync(x => x.Market == market, token);
        var rows = await LoadRowsAsync(list, currency, day, keys, token);
        return (list, customer.BillingMarkupPercent ?? settings.MarkupPercent, currency, customer, rows);
    }

    private IQueryable<PriceListUpload> CurrentLists(DateOnly day)
    {
        var month = new DateOnly(day.Year, day.Month, 1);
        return db.PriceListUploads.AsNoTracking().Where(x => x.Active && x.Month == month);
    }

    private IQueryable<PriceListItem> EffectiveRows(string currency, DateOnly day, string[] products) =>
        db.PriceListItems.AsNoTracking().Where(i => i.Currency == currency && products.Contains(i.ProductId) &&
            i.EffectiveStart <= day && (i.EffectiveEnd == null || i.EffectiveEnd >= day));

    private static ProductKey RowKey(PriceListItem i) => new(i.ProductId, i.SkuId, i.TermDuration, i.BillingPlan, i.Segment);

    private async Task<ILookup<ProductKey, PriceListItem>> LoadRowsAsync(PriceListUpload? list, string currency,
        DateOnly day, IEnumerable<ProductKey?> keys, CancellationToken token, int? quantity = null)
    {
        var wanted = keys.OfType<ProductKey>().ToArray();
        var products = wanted.Select(k => k.Product).Distinct().ToArray();
        // One product can hold thousands of SKUs, even for a single requested seat change.
        var skus = wanted.Select(k => k.Sku).Distinct().ToArray();
        List<PriceListItem> rows = list == null || products.Length == 0 ? [] :
            await EffectiveRows(currency, day, products).Where(i => i.UploadId == list.Id && i.Market == list.Market &&
                skus.Contains(i.SkuId) && (quantity == null || ((i.TierMin == null || i.TierMin <= quantity) &&
                    (i.TierMax == null || i.TierMax >= quantity)))).ToListAsync(token);
        return rows.ToLookup(RowKey);
    }

    internal async Task<CustomerPrice> LookupAsync(Guid customerId, ProductKey key, int quantity, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var book = await LoadAsync(customerId, [key], now, token);
        return new(SellingPrice(book.Rows[key], quantity, now, book.Markup),
            book.Currency, key.Plan, book.List?.Month);
    }

    private static decimal? SellingPrice(IEnumerable<PriceListItem> rows, int quantity, DateTimeOffset now, decimal? markup)
    {
        var row = Pricing.Match(rows, quantity, DateOnly.FromDateTime(now.UtcDateTime));
        return row == null ? null : Pricing.Calculate(row, markup, quantity)?.SellingPrice;
    }

    // Catalogue prices for the chosen terms and quantities. Same rules as the estimate.
    internal async Task<OfferPrices> OffersAsync(Guid customerId, (string Product, ProductKey Key, int Quantity)[] offers, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var book = await LoadAsync(customerId, offers.Select(x => x.Key), now, token);
        return new(book.Currency, book.List?.Month, offers.Select(offer =>
            new OfferPrice(offer.Product, SellingPrice(book.Rows[offer.Key], offer.Quantity, now, book.Markup), offer.Quantity)).ToArray());
    }

    internal async Task<AdminEstimate> EstimateAsync(Guid customerId, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        // The inventory and its sync timestamp must come from the same snapshot.
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var estimate = await EstimateInSnapshotAsync(customerId, now, token);
        await snapshot.CommitAsync(token);
        return estimate;
    }

    // The service report reads visibility and all sections in the same repeatable-read transaction.
    internal async Task<AdminEstimate> EstimateInSnapshotAsync(Guid customerId, DateTimeOffset now, CancellationToken token)
    {
        var subscriptions = await ActiveSubscriptions().Where(s => s.CustomerId == customerId)
            .OrderBy(s => s.CommitmentEndAt).ThenBy(s => s.FriendlyName).ToListAsync(token);
        var identified = subscriptions.Select(s => (Sub: s, Key: Pricing.Identify(s))).ToArray();
        var book = await LoadAsync(customerId, identified.Select(x => x.Key), now, token);

        var lines = identified.Select(pair => EstimateLine(pair.Sub, pair.Key, book.Rows, book.Markup, book.Currency, now)).ToArray();
        return new(now, book.List?.Month, lines, Pricing.Totals(lines.Select(x => x.Subscription)),
            book.Customer.LicensesLastSyncSuccessAt, book.Customer.LicensesLastSyncStatus);
    }

    private IQueryable<LicenseSubscription> ActiveSubscriptions() =>
        LicenseRequestPolicy.VisibleSubscriptions(db.LicenseSubscriptions, canOpenAzure: false).AsNoTracking()
            .Where(s => s.Status != null && s.Status.ToLower() == "active");

    private static AdminLine EstimateLine(LicenseSubscription sub, ProductKey? key, ILookup<ProductKey, PriceListItem> rows,
        decimal? markup, string currency, DateTimeOffset now)
    {
        var count = sub.Quantity ?? 0;
        var row = key == null ? null : Pricing.Match(rows[key], count, DateOnly.FromDateTime(now.UtcDateTime));
        var price = row == null ? null : Pricing.Calculate(row, markup, count);
        var dates = SubscriptionDates.Read(sub.RawPayload, sub.CommitmentEndAt);
        var line = new CustomerLine(sub.Id, sub.FriendlyName ?? sub.SkuPartNumber ?? "License subscription",
            sub.Quantity, Pricing.Plan(sub.BillingCycle ?? ""), dates.TermEnd, sub.AutoRenewEnabled,
            price?.SellingPrice, price?.Total, currency, dates.NoEndDate);
        return new AdminLine(line, price, sub.AutoRenewEnabled == true && dates.TermEnd is { } end
            ? SubscriptionDates.LocalDate(end).DayNumber - SubscriptionDates.LocalDate(now).DayNumber : null);
    }
}

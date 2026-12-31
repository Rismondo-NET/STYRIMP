using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services.Billing;

internal sealed class LicenseOfferChecker(PlatformDbContext db, LicenseCatalog catalog, ILogger<LicenseOfferChecker> logger)
    : ILicenseOfferChecker
{
    public async Task<string?> CheckAsync(Guid customerId, CreateLicenseCommerceActionInput input, CancellationToken token) =>
        (await LoadAsync(customerId, token)).Check(input);

    private Task<string> MarketAsync(Guid customerId, CancellationToken token) =>
        db.Customers.Where(c => c.Id == customerId)
            .Select(c => c.BillingMarket ?? db.BillingSettings.Select(s => s.Market).Single()).SingleAsync(token);

    public async Task<ILicenseOfferList> LoadAsync(Guid customerId, CancellationToken token)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var market = await MarketAsync(customerId, token);
        var upload = await LicenseCatalog.LatestAsync(db, market, today, token);
        CatalogRow[]? rows = null;
        if (upload != null)
        {
            try { rows = await catalog.RowsAsync(upload, token); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Could not check the offer for upload {Id} ({Type})", upload.Id, ex.GetType().Name);
            }
        }

        async Task<bool> Current(CancellationToken ct) =>
            today == DateOnly.FromDateTime(DateTime.UtcNow) && market == await MarketAsync(customerId, ct) &&
            upload?.Id == (await LicenseCatalog.LatestAsync(db, market, today, ct))?.Id;
        return new OfferList(rows, today, Current);
    }

    private sealed record OfferList(CatalogRow[]? Rows, DateOnly Today, Func<CancellationToken, Task<bool>> Current) : ILicenseOfferList
    {
        public Task<bool> IsCurrentAsync(CancellationToken token) => Current(token);

        public string? Check(CreateLicenseCommerceActionInput input)
        {
            if (Rows == null) return null;
            if (Identify(input) is { } key)
            {
                var matches = Rows.Where(r => r.ProductId == key.Product && r.SkuId == key.Sku).ToArray();
                var item = LicenseCatalog.Effective(matches, Today).SingleOrDefault();
                if (item != null && item.Terms.Any(t =>
                    (input.TermDuration == null || input.TermDuration == t.TermDuration) &&
                    (input.BillingPlan == null || input.BillingPlan == t.BillingPlan)))
                    return item.Title;
            }
            throw new LicenseRequestRejectedException("This offer is unavailable. Remove it from the cart and choose an available offer in the catalogue.");
        }
    }

    // Shop: product + product:sku. Older drafts may split the pair or supply product:sku:availability.
    internal static (string Product, string Sku)? Identify(CreateLicenseCommerceActionInput input)
    {
        var offer = input.TargetOfferId?.ToUpperInvariant().Split(':');
        var sku = input.TargetSkuId?.ToUpperInvariant().Split(':');
        if (offer is { Length: > 3 } || sku is { Length: > 2 }) return null;
        var product = offer?[0] ?? (sku is [var p, _] ? p : null);
        var id = sku?[^1] ?? (offer is [_, var s, ..] ? s : null);
        if (string.IsNullOrWhiteSpace(product) || string.IsNullOrWhiteSpace(id) ||
            (sku is [var prefix, _] && prefix != product) ||
            (offer is [_, var other, ..] && Pricing.Sku(other) != Pricing.Sku(id))) return null;
        return (product, Pricing.Sku(id));
    }
}

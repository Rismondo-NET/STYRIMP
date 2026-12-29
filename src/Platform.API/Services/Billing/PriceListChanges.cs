using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.API.Services.Billing;

internal static class PriceListChanges
{
    private const int PageSize = 50;
    // One comparison sorts two complete lists. More than two at a time could reach the database timeout.
    private static readonly SemaphoreSlim Running = new(2);
    private readonly record struct Offer(string ProductId, string SkuId, string TermDuration, string BillingPlan,
        string Segment, string Currency, int? TierMin, int? TierMax);
    private sealed record Change(Offer Offer, string Kind, decimal? OldCost, decimal? NewCost,
        decimal? OldErp, decimal? NewErp)
    {
        public decimal? Difference => NewCost - OldCost;
        public decimal? Percent => OldCost is null or 0 ? null : Difference * 100 / OldCost;
        public string ProductTitle { get; set; } = Offer.ProductId;
        public string SkuTitle { get; set; } = Offer.SkuId;
    }

    internal static DateOnly Reference(DateOnly month, DateOnly today) =>
        today < month ? month : today.Year == month.Year && today.Month == month.Month
            ? today : new(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));

    internal static async Task<object> CompareAsync(PlatformDbContext db, LicenseCatalog catalog, Guid id, Guid? against,
        string? kind, string? search, int page, CancellationToken token)
    {
        if (page < 1 || kind is not (null or "added" or "removed" or "repriced" or "ambiguous"))
            throw new BillingError("Choose a valid change type and a page number starting at 1.");
        var lists = db.PriceListUploads.AsNoTracking();
        async Task<PriceListUpload> Find(Guid key) => await lists.SingleOrDefaultAsync(x => x.Id == key, token)
            ?? throw new BillingError("Price list not found. Reload recent imports.", 404);
        var list = await Find(id);
        if (list.Status != "completed") throw new BillingError("Choose a completed price list.", 409);
        var prior = against is Guid key ? await Find(key) : await lists
            .Where(x => x.Active && x.Status == "completed" && x.Market == list.Market &&
                (list.Active ? x.Month < list.Month : x.Month == list.Month))
            .OrderByDescending(x => x.Month).FirstOrDefaultAsync(token);
        if (prior == null) return new { comparable = false };
        if (prior.Status != "completed" || prior.Id == id || prior.Market != list.Market)
            throw new BillingError("Choose two different completed lists for the same country.", 409);

        if (!await Running.WaitAsync(TimeSpan.FromSeconds(30), token))
            throw new BillingError("Other price comparisons are still running. Try again in a minute.", 503);
        try { return await CompareAsync(db, catalog, list, prior, kind, search, page, token); }
        finally { Running.Release(); }
    }

    private static async Task<object> CompareAsync(PlatformDbContext db, LicenseCatalog catalog, PriceListUpload list,
        PriceListUpload prior, string? kind, string? search, int page, CancellationToken token)
    {
        var id = list.Id;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var oldDate = Reference(prior.Month, today);
        var newDate = Reference(list.Month, today);
        var query = search?.Trim() ?? "";
        bool Matches(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
        var titleMatches = new HashSet<(string, string)>();
        async Task Visit(PriceListUpload upload, DateOnly date, Action<CatalogRow> read)
        {
            try { await catalog.VisitAsync(upload, date, read, token); }
            catch (Exception ex) when (ex is IOException or BillingError or UnauthorizedAccessException)
            {
                token.ThrowIfCancellationRequested(); // Missing catalogue text never hides a price change.
            }
        }
        if (query.Length > 0)
        {
            void Search(CatalogRow row)
            {
                if (Matches(row.ProductTitle) || Matches(row.Title)) titleMatches.Add((row.ProductId, row.SkuId));
            }
            await Visit(prior, oldDate, Search);
            await Visit(list, newDate, Search);
        }

        var totals = new Dictionary<string, int> { ["added"] = 0, ["removed"] = 0, ["repriced"] = 0, ["ambiguous"] = 0 };
        var items = new List<Change>();
        int total = 0;
        Offer? current = null;
        Pricing.Winner before = default, after = default;
        void Finish()
        {
            if (current is not Offer offer) return;
            var old = before.Value;
            var next = after.Value;
            var type = before.Conflict || after.Conflict ? "ambiguous" : old == null ? "added" : next == null ? "removed" :
                old.UnitPrice != next.UnitPrice || old.ErpPrice != next.ErpPrice ? "repriced" : null;
            if (type == null) return;
            totals[type]++;
            if (kind != null && kind != type) return;
            if (!Matches(offer.ProductId) && !Matches(offer.SkuId) && !titleMatches.Contains((offer.ProductId, offer.SkuId))) return;
            if (++total > (page - 1L) * PageSize && items.Count < PageSize)
                items.Add(new(offer, type, old?.UnitPrice, next?.UnitPrice, old?.ErpPrice, next?.ErpPrice));
        }

        // PriceListReader persists Pricing.Sku and Pricing.Plan. Order by the complete normalised key
        // so we only retain two winners and one page, independent of list size and duplicate counts.
        var rows = db.PriceListItems.AsNoTracking().Where(x => x.Market == list.Market &&
            ((x.UploadId == id && x.EffectiveStart <= newDate && (x.EffectiveEnd == null || x.EffectiveEnd >= newDate)) ||
             (x.UploadId == prior.Id && x.EffectiveStart <= oldDate && (x.EffectiveEnd == null || x.EffectiveEnd >= oldDate))))
            .OrderBy(x => x.ProductId).ThenBy(x => x.SkuId).ThenBy(x => x.TermDuration).ThenBy(x => x.BillingPlan)
            .ThenBy(x => x.Segment).ThenBy(x => x.Currency).ThenBy(x => x.TierMin).ThenBy(x => x.TierMax);
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(token))
        {
            var offer = new Offer(row.ProductId, row.SkuId, row.TermDuration, row.BillingPlan,
                row.Segment, row.Currency, row.TierMin, row.TierMax);
            if (current != offer)
            {
                Finish();
                current = offer;
                before = after = default;
            }
            if (row.UploadId == id) after.Include(row);
            else before.Include(row);
        }
        Finish();

        async Task Titles(PriceListUpload upload, DateOnly date, bool removed)
        {
            var wanted = items.Where(x => removed
                ? x.Kind == "removed" || (x.Kind == "ambiguous" && x.NewCost == null)
                : x.Kind != "removed").ToLookup(x => (x.Offer.ProductId, x.Offer.SkuId));
            if (wanted.Count == 0) return;
            var selected = new Dictionary<(string, string), CatalogRow>();
            await Visit(upload, date, row =>
            {
                var pair = (row.ProductId, row.SkuId);
                if (!wanted.Contains(pair)) return;
                if (!selected.TryGetValue(pair, out var saved) ||
                    (row.End ?? DateOnly.MaxValue) < (saved.End ?? DateOnly.MaxValue) ||
                    ((row.End ?? DateOnly.MaxValue) == (saved.End ?? DateOnly.MaxValue) && row.Start > saved.Start))
                    selected[pair] = row;
            });
            foreach (var (pair, row) in selected)
            foreach (var item in wanted[pair])
            {
                item.ProductTitle = row.ProductTitle;
                item.SkuTitle = row.Title;
            }
        }
        await Titles(prior, oldDate, true);
        await Titles(list, newDate, false);
        return new { comparable = true, against = prior.Id, oldDate, newDate, totals, total, page, pageSize = PageSize, items };
    }
}

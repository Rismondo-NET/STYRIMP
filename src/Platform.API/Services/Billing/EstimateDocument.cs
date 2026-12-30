using Platform.Core.Modules.Customers;

namespace Platform.API.Services.Billing;

internal sealed record EstimateInput(EstimateItem[] Items, int ValidDays = 14, string? Note = null, string? Currency = null);
internal sealed record EstimateItem(string ProductId, string SkuId, string TermDuration, string BillingPlan, int Quantity)
{
    internal ProductKey Key()
    {
        if (Quantity <= 0 || new[] { ProductId, SkuId, TermDuration, BillingPlan }.Any(value =>
            string.IsNullOrWhiteSpace(value) || value.Length > 100 || value.Any(char.IsControl)))
            throw new BillingError("Choose a product, SKU, term and billing plan and enter a positive quantity.");
        return new(ProductId.Trim().ToUpperInvariant(), Pricing.Sku(SkuId.Trim()), TermDuration.Trim().ToUpperInvariant(),
            Pricing.Plan(BillingPlan), "COMMERCIAL");
    }
}

internal sealed record EstimateOption(EstimateItem Item, string Name, decimal UnitPrice);
internal sealed record EstimateLine(string Name, string Term, string Cycle, int Quantity, decimal UnitPrice)
{
    internal decimal Total => Quantity * UnitPrice;
}

internal sealed record EstimateDocument(string Customer, DateOnly Created, int ValidDays, DateOnly Month,
    string Currency, EstimateLine[] Lines, string? Note, string? Quotation = null)
{
    internal DateOnly ValidUntil => Created.AddDays(ValidDays);
    internal RecurringTotal[] Totals => Lines.GroupBy(l => l.Cycle)
        .Select(g => new RecurringTotal(Currency, g.Key, g.Sum(l => l.Total))).ToArray();
}

internal sealed partial class EstimateService
{
    private static string Name(CatalogItem item) => item.ProductTitle == item.Title ? item.Title : $"{item.ProductTitle} – {item.Title}";

    // The import stores numeric SKUs without leading zeros, so 0001 and PRODUCT:0001 find SKU 1.
    private static bool Matches(CatalogItem item, string search)
    {
        var id = $"{item.ProductId}:{item.SkuId}";
        return $"{Name(item)} {id}".Contains(search, StringComparison.OrdinalIgnoreCase)
            || (search.Split(':') is [.. var product, var sku] && item.SkuId.Equals(Pricing.Sku(sku.Trim()), StringComparison.OrdinalIgnoreCase)
                && (product.Length == 0 || product.Length == 1 && item.ProductId.Equals(product[0].Trim(), StringComparison.OrdinalIgnoreCase)));
    }

    internal async Task<object> OptionsAsync(Guid customerId, int quantity, string? search, LicenseCatalog catalog, CancellationToken token)
    {
        if (quantity < 1 || search?.Length > 100) throw new BillingError("Enter a positive quantity and search with up to 100 characters.");
        var now = DateTimeOffset.UtcNow;
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var book = await LoadAsync(customerId, [], now, token, forDocument: true);
        if (book.List == null || book.Markup == null) throw new BillingError("Check the current price list and selling prices for this customer.");
        var rows = await catalog.RowsAsync(book.List, token);
        token.ThrowIfCancellationRequested();
        var matches = LicenseCatalog.Effective(rows, day)
            .Where(item =>
            {
                token.ThrowIfCancellationRequested();
                return Matches(item, search?.Trim() ?? "");
            })
            .OrderBy(item => item.Title).ThenBy(item => item.ProductId).ThenBy(item => item.SkuId);
        var options = new List<EstimateOption>();
        foreach (var batch in matches.Chunk(500))
        {
            var offers = batch.SelectMany(item => item.Terms.Select(term => (Name: Name(item),
                Item: new EstimateItem(item.ProductId, item.SkuId, term.TermDuration, term.BillingPlan, quantity))))
                .Where(x => x.Item.TermDuration.Length > 0 && x.Item.BillingPlan.Length > 0).ToArray();
            var prices = await LoadRowsAsync(book.List, book.Currency, day, offers.Select(x => x.Item.Key()), token, quantity);
            foreach (var offer in offers)
            {
                if (SellingPrice(prices[offer.Item.Key()], quantity, now, book.Markup) is not { } unit) continue;
                if (options.Count == 50) return new { book.Currency, options, more = true };
                options.Add(new(offer.Item, offer.Name, unit));
            }
        }
        return new { book.Currency, options, more = false };
    }

    /// <summary>A note may have line breaks and tabs. PostgreSQL and the PDF cannot hold other control characters.</summary>
    internal static void CheckNote(string? note)
    {
        if (note?.Length > 500) throw new BillingError("Enter a note of at most 500 characters.");
        if (note?.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) == true)
            throw new BillingError("The note contains hidden characters. Remove them or type the note again.");
    }

    internal async Task<EstimateDocument> DocumentAsync(Guid customerId, EstimateInput input, LicenseCatalog catalog, CancellationToken token)
    {
        if (input.Items is not { Length: >= 1 and <= 50 } || input.Items.Any(i => i == null))
            throw new BillingError("Choose 1 to 50 products for the estimate.");
        if (input.ValidDays is < 1 or > 30 || input.Note?.Length > 500)
            throw new BillingError("Choose 1 to 30 days and enter a note of at most 500 characters.");
        CheckNote(input.Note);
        var now = DateTimeOffset.UtcNow;
        var keys = input.Items.Select(i => i.Key()).ToArray();
        var book = await LoadAsync(customerId, keys, now, token, forDocument: true);
        if (input.Currency != null && input.Currency != book.Currency)
            throw new BillingError("The billing currency changed. Reload Billing and choose the products again.", 409);
        var lines = keys.Select((key, index) =>
        {
            var quantity = input.Items[index].Quantity;
            var price = SellingPrice(book.Rows[key], quantity, now, book.Markup)
                ?? throw new BillingError($"No selling price is available for {key.Product}:{key.Sku}. Check the quantity and current price list.");
            return new EstimateLine($"{key.Product}:{key.Sku}", key.Term, key.Plan, quantity, price);
        }).ToArray();

        // Read titles from the same upload without writing a projection or accepting client labels.
        var wanted = keys.Select(k => (k.Product, k.Sku)).ToHashSet();
        var rows = new List<CatalogRow>();
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        await catalog.VisitAsync(book.List!, day, row =>
        {
            if (wanted.Contains((row.ProductId, row.SkuId))) rows.Add(row);
        }, token);
        var names = LicenseCatalog.Effective(rows.ToArray(), day).ToDictionary(i => (i.ProductId, i.SkuId), Name);
        for (var i = 0; i < lines.Length; i++)
            if (names.TryGetValue((keys[i].Product, keys[i].Sku), out var name)) lines[i] = lines[i] with { Name = name };
        return new(book.Customer.Name, SubscriptionDates.LocalDate(now), input.ValidDays, book.List!.Month, book.Currency, lines, input.Note);
    }
}

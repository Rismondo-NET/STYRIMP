using Platform.Core.Entities;

namespace Platform.API.Services.Billing;

// One partner and billing period per call. Use canonical tenant IDs and resolved subscription IDs.
// Azure is one usage product per entitlement because the local totals lack invoice SKU detail.
internal sealed record ChargeKey(Guid Tenant, string Subscription, string Currency, ProductKey? License = null);
internal sealed record BilledLine(ChargeKey Key, decimal Subtotal, decimal TaxTotal, bool Mapped = true, int LineCount = 1);
internal sealed record InvoiceSnapshot(string InvoiceNumber, int Revision, BilledLine[] Lines, bool Complete = true);
internal enum Coverage { Missing, Partial, Stale, Complete }
internal sealed record ExpectedCharge(ChargeKey Key, decimal? Amount, string? Problem = null);
internal sealed record SeatChange(DateOnly Day, int Quantity);
internal enum Comparison { Match, Difference, CannotCheck }
internal sealed record ChargeCheck(ChargeKey Key, Comparison Result, decimal? Expected, decimal? Billed,
    decimal? Delta, decimal? Tax, decimal Tolerance, string Reason);

internal static class InvoiceReconciliation
{
    // Revision is a local, explicitly approved replacement order, never inferred from arrival time.
    // Replace entire snapshots. Even identical rows within one export can be separate charges.
    internal static InvoiceSnapshot Current(IEnumerable<InvoiceSnapshot> imports)
    {
        var versions = imports.GroupBy(i => i.InvoiceNumber).Single();
        var latest = versions.Max(i => i.Revision);
        var candidates = versions.Where(i => i.Revision == latest);
        var current = candidates.First();
        if (candidates.Any(i => i.Complete != current.Complete || !i.Lines.SequenceEqual(current.Lines)))
            throw new ArgumentException("Conflicting copies of the same invoice revision. Review the imports.");
        return current;
    }

    private static string? Problem(Coverage coverage, string input) => coverage == Coverage.Complete
        ? null : $"{input} is {coverage.ToString().ToLowerInvariant()}.";

    internal static ExpectedCharge AzureUsage(ChargeKey key, decimal? usage, Coverage coverage) =>
        new(key, usage, Problem(coverage, "Azure usage") ?? (usage == null ? "Azure usage is missing." : null));

    // The opening quantity applies at cycle start. Supply only events billed in this invoice,
    // including the opening charge only if due. Use the list locked at purchase or renewal.
    internal static ExpectedCharge Seats(ChargeKey key, int? opening, DateOnly start, DateOnly end,
        bool openingDue, IEnumerable<SeatChange> changes, Coverage inventory, string market,
        DateOnly priceDate, IEnumerable<PriceListItem> prices, Coverage priceList)
    {
        ExpectedCharge Missing(string reason) => new(key, null, reason);
        if (Problem(inventory, "License inventory") is { } problem) return Missing(problem);
        if (opening is null or < 0 || end < start || key.License is not { } product)
            return Missing("The opening quantity, charge cycle or license product is missing or invalid.");
        if (Problem(priceList, "The term price list") is { } issue) return Missing(issue);
        var rows = prices.Where(p => p.Market == market && p.Currency == key.Currency &&
            new ProductKey(p.ProductId, p.SkuId, p.TermDuration, p.BillingPlan, p.Segment) == product).ToArray();
        var days = end.DayNumber - start.DayNumber + 1;
        decimal? Cost(int quantity, int remaining)
        {
            if (quantity == 0) return 0;
            var price = Pricing.Match(rows, quantity, priceDate);
            if (price == null || Pricing.BillingPeriods(price) == 0) return null;
            // Seat charges truncate the effective unit price before multiplying by billable seats.
            return decimal.Truncate(price.UnitPrice * remaining * 100 /
                Pricing.BillingPeriods(price) / days) * quantity / 100;
        }

        var count = opening.Value;
        decimal? total = openingDue ? Cost(count, days) : 0;
        var previous = start;
        foreach (var change in changes.OrderBy(c => c.Day))
        {
            if (change.Day <= previous || change.Day > end || change.Quantity < 0)
                return Missing("The seat change dates or quantities are ambiguous or outside the cycle.");
            var remaining = end.DayNumber - change.Day.DayNumber + 1;
            total += Cost(change.Quantity, remaining) - Cost(count, remaining);
            previous = change.Day;
            count = change.Quantity;
        }
        return total == null ? Missing("No unique price covers this market, currency, term, plan and quantity.")
            : new(key, total);
    }

    internal static IEnumerable<ChargeCheck> Compare(InvoiceSnapshot invoice, IReadOnlySet<Guid> tenants,
        IEnumerable<ExpectedCharge> expected)
    {
        var unresolved = invoice.Lines.Where(l => !l.Mapped)
            .Select(l => (l.Key.Tenant, l.Key.Currency, l.Key.License)).ToHashSet();
        var charges = expected.ToLookup(e => e.Key);
        var lines = invoice.Lines.ToLookup(l => l.Key);
        foreach (var key in lines.Select(g => g.Key).Union(charges.Select(g => g.Key)))
        {
            var actual = lines[key];
            var estimates = charges[key];
            var count = actual.Sum(l => l.LineCount);
            var tolerance = count * 0.01m; // Inclusive, one billing-currency cent per source line.
            var billed = count == 0 && !invoice.Complete ? (decimal?)null : actual.Sum(l => l.Subtotal);
            var tax = billed == null ? (decimal?)null : actual.Sum(l => l.TaxTotal);
            var problem = !tenants.Contains(key.Tenant) ? "Unknown customer tenant."
                : unresolved.Contains((key.Tenant, key.Currency, key.License))
                    ? "An invoice line for this product could not be mapped to a subscription."
                : !estimates.Any() ? "No corresponding subscription data in this currency."
                : estimates.Select(e => e.Problem).FirstOrDefault(p => p != null);
            decimal? amount = problem != null || estimates.Any(e => e.Amount == null)
                ? null : estimates.Sum(e => e.Amount);
            if (!invoice.Complete) problem = "The stored invoice is not verified against the current listed amount.";
            if (problem != null || amount == null)
            {
                yield return new(key, Comparison.CannotCheck, amount, billed, null, tax, tolerance,
                    problem ?? "The expected amount is missing.");
                continue;
            }

            var delta = billed!.Value - amount.Value;
            var match = count > 0 && Math.Abs(delta) <= tolerance;
            var reason = count == 0 ? "No invoice line for this subscription and currency."
                : match ? "Within one cent per invoice line."
                : delta > 0 ? "Billed subtotal exceeds the estimate." : "Billed subtotal is below the estimate.";
            yield return new(key, match ? Comparison.Match : Comparison.Difference, amount, billed,
                delta, tax, tolerance, reason);
        }
    }
}

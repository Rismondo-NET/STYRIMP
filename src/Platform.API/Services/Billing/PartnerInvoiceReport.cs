using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services.Billing;

internal sealed class PartnerInvoiceReport(PlatformDbContext db)
{
    internal async Task<object> Reconcile(PartnerInvoice invoice, CancellationToken token)
    {
        var state = await db.Set<PartnerInvoiceSync>().AsNoTracking().SingleAsync(token);
        var copyOf = (await PartnerInvoiceImport.Copies(db, token)).GetValueOrDefault(invoice.InvoiceNumber);
        var verified = invoice.Complete && copyOf == null && !state.FailedInvoices.Contains(invoice.InvoiceNumber, StringComparer.OrdinalIgnoreCase) &&
            (!string.Equals(state.InvoiceNumber, invoice.InvoiceNumber, StringComparison.OrdinalIgnoreCase) || state.ExpectedTotal == (invoice.MatchedAmount == "subtotal" ? invoice.Subtotal : invoice.Total) &&
                state.InvoiceDate == invoice.InvoiceDate && state.Currency == invoice.Currency);
        var source = db.Set<PartnerInvoiceLine>().AsNoTracking().Where(x => x.InvoiceNumber == invoice.InvoiceNumber);
        // Keep only one detailed row per group. Large usage exports often contain thousands of lines per plan.
        var groups = await source.GroupBy(x => new { x.TenantId, x.SubscriptionId })
            .Select(g => new { First = g.Min(x => x.LineNumber), Count = g.Count(), Subtotal = g.Sum(x => x.Subtotal),
                Tax = g.Sum(x => x.Tax), Total = g.Sum(x => x.Total), Credit = g.Any(x => x.Subtotal < 0 || x.CreditReason != "") })
            .OrderBy(x => x.First).ToArrayAsync(token);
        var firstRows = groups.Select(g => g.First).ToArray();
        var details = await source.Where(x => firstRows.Contains(x.LineNumber)).ToDictionaryAsync(x => x.LineNumber, token);
        var owners = await db.Customers.AsNoTracking().ToDictionaryAsync(x => x.Id, token);
        var known = new HashSet<Guid>();
        var billed = new List<BilledLine>();
        var expected = new List<ExpectedCharge>();
        foreach (var group in groups)
        {
            var first = details[group.First];
            var key = new ChargeKey(first.TenantId, first.SubscriptionId, invoice.Currency);
            billed.Add(new(key, group.Subtotal, group.Tax, key.Subscription != "", group.Count));
            if (first.CustomerId is not Guid customer || !owners.TryGetValue(customer, out var owner) ||
                !Guid.TryParse(owner.TenantId, out var tenant) || tenant != key.Tenant) continue;
            known.Add(tenant);
            if (!verified || key.Subscription == "") continue;
            if (group.Count > 1)
                expected.Add(new(key, null, group.Credit ? "Credits require the original billing events." :
                    "Multiple charges cannot be mapped to a single regular seat cycle."));
            else expected.Add(await Estimate(key, owner, first, token));
        }
        var checks = InvoiceReconciliation.Compare(new(invoice.InvoiceNumber, 1, billed.ToArray(),
            verified && groups.Sum(g => g.Count) == invoice.LineCount && groups.Sum(g => g.Subtotal) == invoice.Subtotal &&
            groups.Sum(g => g.Tax) == invoice.Tax && groups.Sum(g => g.Total) == invoice.Total), known, expected).ToArray();
        static string Status(IEnumerable<ChargeCheck> rows) => !rows.Any() || rows.Any(x => x.Result == Comparison.CannotCheck) ? "cannotCheck" :
            rows.Any(x => x.Result == Comparison.Difference) ? "difference" : "match";
        static string Reason(IEnumerable<ChargeCheck> rows) => Status(rows) switch
        {
            "cannotCheck" => "At least one subscription lacks complete evidence.",
            "difference" => "At least one subscription exceeds the tolerance.",
            _ => "Every subscription is within tolerance."
        };
        return new
        {
            invoice.InvoiceNumber, invoice.Currency, result = Status(checks),
            reason = copyOf == null ? Reason(checks) : $"This is a second copy of invoice {copyOf} and is not counted.",
            customers = checks.GroupBy(x => x.Key.Tenant).Select(g => new
            {
                tenantId = g.Key, result = Status(g), reason = Reason(g),
                subscriptions = g.Select(x => new { subscriptionId = x.Key.Subscription, result = Status([x]),
                    x.Billed, x.Expected, x.Delta, x.Tax, x.Tolerance, x.Reason })
            })
        };
    }

    private async Task<ExpectedCharge> Estimate(ChargeKey key, Customer owner, PartnerInvoiceLine row, CancellationToken token)
    {
        ExpectedCharge Missing(string why) => new(key, null, why);
        if (row.Subtotal < 0 || row.CreditReason != "" || row.Adjustment != "" ||
            row.ChargeType.ToLowerInvariant() is not ("new" or "renew" or "cyclecharge"))
            return Missing("Credits, adjustments and mid-cycle changes require the original billing events.");
        if (row.ChargeStart is not DateOnly start || row.ChargeEnd is not DateOnly end)
            return Missing("A single charge period could not be established.");
        var inventory = await db.LicenseSubscriptions.AsNoTracking().Where(x => x.CustomerId == owner.Id &&
            x.PartnerCenterSubscriptionId.ToUpper() == key.Subscription.ToUpper()).ToArrayAsync(token);
        if (inventory.Length != 1 || inventory[0].IsAzurePlan || LicenseRequestPolicy.IsUsageBased(inventory[0]))
            return Missing("No unique local seat subscription. Unbilled Azure usage cannot establish a final charge.");
        var subscription = inventory[0];
        if (row.EffectiveUnitPrice == null || Pricing.Identify(subscription) is not { } product ||
            product.Product != row.ProductId.ToUpperInvariant() || product.Sku != Pricing.Sku(row.SkuId) ||
            product.Plan != Pricing.Plan(row.BillingFrequency) || row.PricingCurrency != key.Currency || row.ExchangeRate != 1 ||
            row.SubscriptionStart is not DateOnly purchase || purchase > start || row.SubscriptionEnd is not DateOnly expiry ||
            expiry < end || subscription.CommitmentEndAt?.UtcDateTime.Date != expiry.ToDateTime(TimeOnly.MinValue))
            return Missing("The product, term, currency or billing plan cannot be confirmed.");
        var months = product.Plan switch { "MONTHLY" => 1, "ANNUAL" => 12, "TRIENNIAL" => 36, _ => 0 };
        var termMonths = product.Term switch { "P1M" => 1, "P1Y" => 12, "P3Y" => 36, _ => 0 };
        if (termMonths == 0 || purchase.Year > 9995 || expiry != purchase.AddMonths(termMonths).AddDays(-1))
            return Missing("The original subscription term cannot be confirmed.");
        var distance = (start.Year - purchase.Year) * 12 + start.Month - purchase.Month;
        if (months == 0 || distance % months != 0 || purchase.AddMonths(distance) != start ||
            purchase.AddMonths(distance + months).AddDays(-1) != end)
            return Missing("A complete regular billing cycle is required.");
        // A UTC day can cross a Vienna month boundary. Prefer the earlier observation.
        var month = start.AddDays(1 - start.Day);
        var through = start.AddDays(1).AddDays(1 - start.AddDays(1).Day);
        var readings = await db.LicenseSeatObservations.AsNoTracking().Where(x => x.CustomerId == owner.Id &&
            x.Month >= month && x.Month <= through).OrderBy(x => x.Month).ToListAsync(token);
        StoredSeat? match = null;
        foreach (var reading in readings)
        {
            var seat = Seats(reading, true)?.SingleOrDefault(x => x.SubscriptionId.Equals(key.Subscription, StringComparison.OrdinalIgnoreCase));
            if (seat == null) continue;
            if (seat.Runs == null && DateOnly.FromDateTime(reading.ReadAt.UtcDateTime) == start) match = seat;
            if (seat.Runs?.Where(r => r.From <= start && start <= r.To).ToArray() is [var run])
                match = seat with { Quantity = run.Quantity, SkuKey = run.SkuKey };
            if (match != null) break;
        }
        if (match?.Quantity is not > 0 || match.Quantity != row.BillableQuantity ||
            match.SkuKey?.Split(':') is not [var productId, var sku] || productId.ToUpperInvariant() != product.Product ||
            Pricing.Sku(sku) != product.Sku)
            return Missing("No matching opening-day seat count. Monthly readings cannot date seat changes.");
        var market = owner.BillingMarket ?? await db.BillingSettings.Select(x => x.Market).SingleAsync(token);
        var prices = await (from p in db.PriceListItems.AsNoTracking() join u in db.PriceListUploads on p.UploadId equals u.Id
            where u.Active && u.Status == "completed" && u.Month == purchase.AddDays(1 - purchase.Day) && u.Market == market &&
                p.ProductId == product.Product && p.SkuId == product.Sku && p.Currency == key.Currency select p).ToListAsync(token);
        var estimate = InvoiceReconciliation.Seats(key with { License = product }, match.Quantity, start, end, true, [],
            Coverage.Complete, market, purchase, prices, prices.Count == 0 ? Coverage.Missing : Coverage.Complete);
        return estimate with { Key = key };
    }

    private static StoredSeat[]? Seats(LicenseSeatObservation reading, bool historical = false)
    {
        if (reading.FormatVersion != 1) return null;
        try
        {
            var rows = JsonSerializer.Deserialize<StoredSeat[]>(reading.Rows);
            return rows == null || rows.Any(x => x == null || string.IsNullOrWhiteSpace(x.SubscriptionId) || !historical && x.Quantity is null or < 0) ||
                rows.DistinctBy(x => x.SubscriptionId, StringComparer.OrdinalIgnoreCase).Count() != rows.Length ? null : historical ? rows : rows.Where(x => !x.Departed).ToArray();
        }
        catch (JsonException) { return null; }
    }

    internal async Task<object> Unusual(DateOnly month, CancellationToken token)
    {
        var state = await db.Set<PartnerInvoiceSync>().AsNoTracking().SingleAsync(token);
        var excluded = state.LegacyMonths.Any(m => m >= month.AddMonths(-3) && m <= month)
            ? " Legacy recurring invoices are excluded." : "";
        if (!Enumerable.Range(0, 4).All(i => state.CoveredMonths.Contains(month.AddMonths(-i))) ||
            state.Problem == "list" || state.LastSuccessAt < DateTimeOffset.UtcNow.AddHours(-48) || state.LastSuccessAt == null)
            return new { complete = false, reason = "Refresh the list and import four consecutive closed invoice months." + excluded, changes = Array.Empty<object>() };
        var earliest = month.AddMonths(-3);
        var until = month.AddMonths(1);
        var extra = (await PartnerInvoiceImport.Copies(db, token)).Keys.ToArray();
        var totals = await (from l in db.Set<PartnerInvoiceLine>() join i in db.Set<PartnerInvoice>() on l.InvoiceNumber equals i.InvoiceNumber
            where i.InvoiceDate >= earliest && i.InvoiceDate < until && i.Complete && !extra.Contains(i.InvoiceNumber) && l.CustomerId != null
            group l by new { l.TenantId, l.CustomerId, i.Currency, i.InvoiceDate.Year, i.InvoiceDate.Month } into g
            select new { g.Key, Value = g.Sum(l => l.Subtotal) }).ToArrayAsync(token);
        var readings = (await db.LicenseSeatObservations.AsNoTracking().Where(x => x.Month >= earliest && x.Month <= month)
            .ToListAsync(token)).ToLookup(x => x.CustomerId);
        var changes = new List<object>();
        foreach (var group in totals.GroupBy(x => new { x.Key.TenantId, x.Key.CustomerId, x.Key.Currency }))
        {
            var values = group.Select(x => new MonthlyValue(x.Key.TenantId, "", new(x.Key.Year, x.Key.Month, 1),
                x.Key.Currency, x.Value, Coverage.Complete)).ToArray();
            if (values.SingleOrDefault(x => x.Month == month) is not { } current) continue;
            var check = UnusualCosts.Check(current, values, 100, .5m, true);
            var customer = group.Key.CustomerId!.Value;
            var history = readings[customer].Select(r => (r.Month, Rows: Seats(r))).Where(x => x.Rows != null)
                .Select(x => new MonthlyValue(current.Tenant, "", x.Month, null, x.Rows!.Sum(s => (decimal)s.Quantity!.Value), Coverage.Complete)).ToArray();
            var seats = history.SingleOrDefault(x => x.Month == month) is { } count ?
                UnusualCosts.Check(count, history, 5, 1, true) : null;
            if (check.Status != ChangeStatus.Unusual && seats?.Status != ChangeStatus.Unusual) continue;
            // Compare with an actual month at the median so the contributions sum to the reported change.
            var baseline = values.Where(x => x.Month < month && x.Value == check.Median)
                .OrderByDescending(x => x.Month).Select(x => (DateOnly?)x.Month).FirstOrDefault();
            var prior = baseline ?? month;
            var priorEnd = prior.AddMonths(1);
            var source = from l in db.Set<PartnerInvoiceLine>() join i in db.Set<PartnerInvoice>() on l.InvoiceNumber equals i.InvoiceNumber
                where (i.InvoiceDate >= month && i.InvoiceDate < until || i.InvoiceDate >= prior && i.InvoiceDate < priorEnd) &&
                    i.Currency == current.Currency && i.Complete && !extra.Contains(i.InvoiceNumber) && l.CustomerId == customer && l.TenantId == current.Tenant
                select new { i.InvoiceDate, l.InvoiceNumber, l.LineNumber, l.ChargeType, l.Subtotal, l.SubscriptionId, l.ProductId, l.SkuId };
            var lines = await source.Where(x => x.InvoiceDate >= month).OrderByDescending(x => x.Subtotal)
                .ThenBy(x => x.InvoiceNumber).ThenBy(x => x.LineNumber)
                .Select(x => new { x.InvoiceNumber, x.LineNumber, x.ChargeType, x.Subtotal, x.SubscriptionId, x.ProductId, x.SkuId })
                .ToArrayAsync(token);
            var contributions = baseline == null ? [] : await source.GroupBy(x => new { x.SubscriptionId, x.ProductId, x.SkuId, Type = x.ChargeType.ToLower() })
                .Select(g => new { g.Key.SubscriptionId, g.Key.ProductId, g.Key.SkuId, ChargeType = g.Max(x => x.ChargeType),
                    delta = g.Sum(x => x.InvoiceDate >= month ? x.Subtotal : -x.Subtotal) })
                .Where(x => x.delta != 0).OrderByDescending(x => x.delta).ToArrayAsync(token);
            static object? Alert(ChangeCheck? c) => c?.Status == ChangeStatus.Unusual ? new { c.Current, c.Median, c.Delta, c.Reason } : null;
            changes.Add(new { group.Key.CustomerId, group.Key.TenantId, group.Key.Currency, cost = Alert(check), seats = Alert(seats), baseline, contributions, lines });
        }
        return new { complete = true, reason = "Only customers with sufficient history are compared." + excluded, changes };
    }
}

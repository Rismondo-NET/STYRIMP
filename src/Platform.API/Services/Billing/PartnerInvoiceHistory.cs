using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.API.Services.Billing;

/// <summary>
/// What Microsoft billed the partner for one customer, month by month, read only from the stored invoice lines.
/// A month is the month in which an invoice was issued, as in the unusual costs report. Only verified invoices count.
/// Nothing is estimated, priced from a price list or converted between currencies.
/// </summary>
internal sealed class PartnerInvoiceHistory(PlatformDbContext db)
{
    /// <summary>Most product rows in one answer. The totals always cover every line.</summary>
    internal const int MaxRows = 500;
    /// <summary>Most invoice numbers named for lines without a customer.</summary>
    internal const int MaxNumbers = 5;

    // Billing frequency, as the lines carry it. Yearly and three-year charges are billed once, up front.
    internal const int Monthly = 0, Once = 1, Other = 2;
    internal static string Name(int frequency) => frequency switch { Monthly => "monthly", Once => "once", _ => "other" };

    internal static string Label(DateOnly month) => month.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>The 24 months STYRIMP keeps, oldest first, ending with the current month.</summary>
    internal static DateOnly[] Window(DateOnly current) => Enumerable.Range(0, 24).Select(i => current.AddMonths(i - 23)).ToArray();

    private sealed record Period(DateOnly Month, int Invoices, int Verified, string[] Currencies)
    {
        internal string State => Verified > 0 ? "data" : Invoices > 0 ? "unverified" : "none";
    }

    internal async Task<object> Read(Guid customerId, DateOnly? earlier, DateOnly? later, DateOnly current, CancellationToken token)
    {
        var window = Window(current);
        var oldest = window[0];
        var end = current.AddMonths(1);
        // A second spelling of a number is never counted.
        var extra = (await PartnerInvoiceImport.Copies(db, token)).Keys.ToArray();
        var headers = await db.Set<PartnerInvoice>().AsNoTracking()
            .Where(i => i.InvoiceDate >= oldest && i.InvoiceDate < end && !extra.Contains(i.InvoiceNumber))
            .GroupBy(i => new { i.InvoiceDate.Year, i.InvoiceDate.Month, i.Currency, i.Complete })
            .Select(g => new { g.Key.Year, g.Key.Month, g.Key.Currency, g.Key.Complete, Count = g.Count() }).ToArrayAsync(token);
        var periods = window.Select(m =>
        {
            var own = headers.Where(h => h.Year == m.Year && h.Month == m.Month).ToArray();
            return new Period(m, own.Sum(h => h.Count), own.Where(h => h.Complete).Sum(h => h.Count),
                own.Where(h => h.Complete).Select(h => h.Currency).Distinct().Order(StringComparer.Ordinal).ToArray());
        }).ToArray();

        if (earlier == null || later == null)
        {
            // Without a choice, the two latest months that have verified invoices.
            var latest = periods.Where(p => p.State == "data").TakeLast(2).Select(p => p.Month).ToArray();
            if (latest.Length == 2) (earlier, later) = (latest[0], latest[1]);
        }
        var months = periods.Select(p => new
        {
            month = Label(p.Month), state = p.State, invoices = p.Invoices, unverified = p.Invoices - p.Verified,
            currencies = p.Currencies, soFar = p.Month == current
        }).ToArray();
        if (earlier is not DateOnly a || later is not DateOnly b)
            return new { customerId, @from = (string?)null, to = (string?)null, months, rows = Array.Empty<object>(), totals = Array.Empty<object>(),
                truncated = false, omitted = 0, unassigned = Array.Empty<object>() };

        var first = periods.Single(p => p.Month == a);
        var second = periods.Single(p => p.Month == b);
        var aEnd = a.AddMonths(1);
        var bEnd = b.AddMonths(1);

        // One narrow row per stored line of this customer in the two months. The grouping runs in the database.
        var lines = db.Set<PartnerInvoiceLine>().AsNoTracking()
            .Join(db.Set<PartnerInvoice>().AsNoTracking(), l => l.InvoiceNumber, i => i.InvoiceNumber, (l, i) => new { l, i })
            .Where(x => x.i.Complete && !extra.Contains(x.i.InvoiceNumber) && x.l.CustomerId == customerId &&
                (x.i.InvoiceDate >= a && x.i.InvoiceDate < aEnd || x.i.InvoiceDate >= b && x.i.InvoiceDate < bEnd))
            .Select(x => new
            {
                x.i.Currency, x.l.ProductId, x.l.SkuId, x.l.ProductName, x.l.SkuName, x.l.Subtotal,
                // Without an ID only the names tell two products apart.
                Named = x.l.ProductId == "" || x.l.SkuId == "" ? x.l.ProductName + "\n" + x.l.SkuName : "",
                Frequency = x.l.BillingFrequency.ToLower() == "monthly" ? Monthly :
                    x.l.BillingFrequency.ToLower() == "annual" || x.l.BillingFrequency.ToLower() == "annually" ||
                    x.l.BillingFrequency.ToLower() == "yearly" || x.l.BillingFrequency.ToLower() == "triennial" ||
                    x.l.BillingFrequency.ToLower() == "triennially" ? Once : Other,
                Second = x.i.InvoiceDate >= b,
                Credit = x.l.Subtotal < 0 || x.l.CreditReason != "",
                Regular = x.l.ChargeType.ToLower() == "new" || x.l.ChargeType.ToLower() == "renew" || x.l.ChargeType.ToLower() == "cyclecharge",
                Seats = x.l.BillableQuantity ?? x.l.Quantity
            })
            // A credit is a credit. Everything else that is not a regular charge is another charge, for example added seats.
            .Select(x => new
            {
                x.Currency, x.ProductId, x.SkuId, x.ProductName, x.SkuName, x.Named, x.Subtotal, x.Frequency, x.Second, x.Credit,
                Change = !x.Credit && !x.Regular,
                // Only regular charges carry a seat quantity. A credit or another charge could count seats twice.
                Counted = !x.Credit && x.Regular && x.Seats != null, x.Seats
            });

        object[] rows = [];
        object[] totals = [];
        var omitted = 0;
        if (first.State == "data" && second.State == "data")
        {
            // Only a currency that both months have gives a difference. Those rows come first, so the limit never hides one.
            var shared = first.Currencies.Intersect(second.Currencies).ToArray();
            var grouped = lines.GroupBy(x => new { x.Currency, x.Frequency, x.ProductId, x.SkuId, x.Named }).Select(g => new
            {
                g.Key.Currency, g.Key.Frequency, g.Key.ProductId, g.Key.SkuId, g.Key.Named,
                ProductName = g.Max(x => x.ProductName), SkuName = g.Max(x => x.SkuName),
                FromAmount = g.Sum(x => x.Second ? 0 : x.Subtotal), ToAmount = g.Sum(x => x.Second ? x.Subtotal : 0),
                FromLines = g.Count(x => !x.Second), ToLines = g.Count(x => x.Second),
                FromCredit = g.Sum(x => !x.Second && x.Credit ? x.Subtotal : 0), ToCredit = g.Sum(x => x.Second && x.Credit ? x.Subtotal : 0),
                FromCreditLines = g.Count(x => !x.Second && x.Credit), ToCreditLines = g.Count(x => x.Second && x.Credit),
                FromChange = g.Sum(x => !x.Second && x.Change ? x.Subtotal : 0), ToChange = g.Sum(x => x.Second && x.Change ? x.Subtotal : 0),
                FromChangeLines = g.Count(x => !x.Second && x.Change), ToChangeLines = g.Count(x => x.Second && x.Change),
                FromSeats = g.Sum(x => !x.Second && x.Counted ? x.Seats : 0), ToSeats = g.Sum(x => x.Second && x.Counted ? x.Seats : 0),
                FromCounted = g.Count(x => !x.Second && x.Counted), ToCounted = g.Count(x => x.Second && x.Counted)
            });
            var found = await grouped.OrderByDescending(x => shared.Contains(x.Currency)).ThenByDescending(x => Math.Abs(x.ToAmount - x.FromAmount)).ThenBy(x => x.Currency)
                .ThenBy(x => x.Frequency).ThenBy(x => x.ProductId).ThenBy(x => x.SkuId).ThenBy(x => x.Named).Take(MaxRows + 1).ToArrayAsync(token);
            omitted = found.Length > MaxRows ? await grouped.CountAsync(token) - MaxRows : 0;
            rows = found.Take(MaxRows).Select(x =>
            {
                var left = first.Currencies.Contains(x.Currency);
                var right = second.Currencies.Contains(x.Currency);
                return (object)new
                {
                    x.Currency, frequency = Name(x.Frequency), x.ProductId, x.SkuId, x.ProductName, x.SkuName,
                    @from = left ? Side(x.FromAmount, x.FromLines, x.FromCredit, x.FromCreditLines, x.FromChange, x.FromChangeLines, x.FromSeats, x.FromCounted) : null,
                    to = right ? Side(x.ToAmount, x.ToLines, x.ToCredit, x.ToCreditLines, x.ToChange, x.ToChangeLines, x.ToSeats, x.ToCounted) : null,
                    difference = left && right ? x.ToAmount - x.FromAmount : (decimal?)null
                };
            }).ToArray();
            var sums = await lines.GroupBy(x => new { x.Currency, x.Frequency }).Select(g => new
            {
                g.Key.Currency, g.Key.Frequency, From = g.Sum(x => x.Second ? 0 : x.Subtotal), To = g.Sum(x => x.Second ? x.Subtotal : 0),
                FromLines = g.Count(x => !x.Second), ToLines = g.Count(x => x.Second)
            }).OrderBy(x => x.Currency).ThenBy(x => x.Frequency).ToArrayAsync(token);
            totals = sums.Select(x =>
            {
                var left = first.Currencies.Contains(x.Currency);
                var right = second.Currencies.Contains(x.Currency);
                return (object)new
                {
                    x.Currency, frequency = Name(x.Frequency), @from = left ? (decimal?)x.From : null, to = right ? (decimal?)x.To : null,
                    fromLines = x.FromLines, toLines = x.ToLines, difference = left && right ? x.To - x.From : (decimal?)null
                };
            }).ToArray();
        }

        // Lines of a tenant that is no customer of STYRIMP are counted and named, never assigned to this customer.
        var orphans = await db.Set<PartnerInvoiceLine>().AsNoTracking()
            .Join(db.Set<PartnerInvoice>().AsNoTracking(), l => l.InvoiceNumber, i => i.InvoiceNumber, (l, i) => new { l, i })
            .Where(x => x.i.Complete && !extra.Contains(x.i.InvoiceNumber) && x.l.CustomerId == null &&
                (x.i.InvoiceDate >= a && x.i.InvoiceDate < aEnd || x.i.InvoiceDate >= b && x.i.InvoiceDate < bEnd))
            .GroupBy(x => new { x.i.InvoiceNumber, x.i.InvoiceDate.Year, x.i.InvoiceDate.Month })
            .Select(g => new { g.Key.InvoiceNumber, g.Key.Year, g.Key.Month, Count = g.Count() }).ToArrayAsync(token);
        var unassigned = new[] { a, b }.Select(m => (Month: m, Own: orphans.Where(o => o.Year == m.Year && o.Month == m.Month).ToArray()))
            .Where(x => x.Own.Length > 0).Select(x => new
            {
                month = Label(x.Month), lines = x.Own.Sum(o => o.Count), invoices = x.Own.Length,
                numbers = x.Own.OrderByDescending(o => o.Count).ThenBy(o => o.InvoiceNumber, StringComparer.Ordinal)
                    .Take(MaxNumbers).Select(o => o.InvoiceNumber).ToArray()
            }).ToArray();

        return new { customerId, @from = Label(a), to = Label(b), months, rows, totals, truncated = omitted > 0, omitted, unassigned };
    }

    private static object Side(decimal amount, int lines, decimal credit, int creditLines, decimal change, int changeLines, decimal? seats, int counted) => new
    {
        amount, lines, credit, creditLines, change, changeLines, quantity = counted > 0 ? seats : null
    };
}

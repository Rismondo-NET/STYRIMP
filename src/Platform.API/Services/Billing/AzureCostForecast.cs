using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.API.Services.Billing;

internal sealed record AzureCostForecast(DateOnly? Through, int MonthDays, decimal? Total, string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Cost = null,
    DateOnly? From = null, int MissingDays = 0, int WithoutProjection = 0)
{
    internal sealed record Subscription(Guid Id, string? Name, decimal Amount, DateOnly? First, int RecordedDays);

    // Usage dates and the export's billing month are UTC, even when Vienna is already in the next month.
    // Age the sample at publication, so waiting another day cannot turn a partial day into a complete one.
    internal static DateOnly? Cutoff(AzureCostSnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.Billed || snapshot.Month != AzureCostImport.PeriodMonth("current", now)) return null;
        return DateOnly.FromDateTime(snapshot.SyncedAt.UtcDateTime).AddDays(-3);
    }

    internal static Task<List<Subscription>> SubscriptionsAsync(IQueryable<AzureCost> rows,
        AzureCostSnapshot snapshot, DateTimeOffset now, CancellationToken token)
    {
        var start = snapshot.Month;
        var through = Cutoff(snapshot, now) ?? start.AddDays(-1);
        return rows.GroupBy(x => x.AzureSubscriptionId).OrderBy(g => g.Key)
            .Select(g => new Subscription(g.Key, g.Max(x => x.SubscriptionName), g.Sum(x => x.Cost),
                g.Min(x => x.UsageDate >= start && x.UsageDate <= through ? (DateOnly?)x.UsageDate : null),
                g.Where(x => x.UsageDate >= start && x.UsageDate <= through).Select(x => x.UsageDate).Distinct().Count()))
            .ToListAsync(token);
    }

    internal static async Task<(AzureCostForecast? Report, Dictionary<Guid, AzureCostForecast> Subscriptions)> ReadAsync(
        IQueryable<AzureCost> rows, IEnumerable<Subscription> selected, AzureCostSnapshot snapshot,
        DateTimeOffset now, bool enabled, bool failed, bool partner, decimal? factor, CancellationToken token)
    {
        if (Cutoff(snapshot, now) is not { } through) return (null, []);
        var start = snapshot.Month;
        var monthDays = DateTime.DaysInMonth(start.Year, start.Month);
        var reason = !enabled ? "off" : failed ? "failed" :
            snapshot.KeptEarlierData || snapshot.SyncedAt < now.AddHours(-48) || snapshot.SyncedAt > now ? "stale" :
            !partner && factor == null ? "unpriced" : through < start.AddDays(6) ? "tooEarly" : null;
        if (reason != null)
            return (new(null, monthDays, null, !partner && reason is "off" or "failed" ? "stale" : reason), []);

        // One stored row per service and day. Count only positive charges as evidence of recurrence.
        // Credits, single-day services and charges outside the sample month remain in Amount once.
        var end = start.AddDays(monthDays);
        var services = await rows.Where(x => x.Cost > 0 && x.UsageDate >= start && x.UsageDate < end)
            .GroupBy(x => new { x.AzureSubscriptionId, x.Service })
            .Where(g => g.Count(x => x.UsageDate <= through) >= 2)
            .Select(g => new
            {
                Id = g.Key.AzureSubscriptionId,
                Sample = g.Sum(x => x.UsageDate <= through ? x.Cost : 0m),
                Recent = g.Sum(x => x.UsageDate > through ? x.Cost : 0m)
            }).ToListAsync(token);
        var recurring = services.ToLookup(x => x.Id);

        AzureCostForecast Estimate(decimal amount, DateOnly? from, int gaps, int shortHistories) =>
            new(through, monthDays, factor is decimal rate ? Pricing.RoundPrice(amount * rate) : null,
                null, partner ? Pricing.RoundPrice(amount) : null, from, gaps, shortHistories);

        Dictionary<Guid, AzureCostForecast> subscriptions = [];
        decimal total = 0;
        foreach (var sub in selected)
        {
            var days = sub.First is { } first ? through.Day - first.Day + 1 : 0;
            var missing = days - sub.RecordedDays;
            var amount = sub.Amount;
            if (days >= 7)
            {
                var charges = recurring[sub.Id];
                var remaining = charges.Sum(x => x.Sample) * (monthDays - through.Day) / days;
                amount += Math.Max(0, remaining - charges.Sum(x => x.Recent));
            }
            total += amount;
            subscriptions[sub.Id] = Estimate(amount, sub.First, missing, days < 7 ? 1 : 0);
        }
        // Combine unrounded projections. Gaps are counted separately for each subscription.
        var lines = subscriptions.Values;
        var report = Estimate(total, lines.Min(x => x.From), lines.Sum(x => x.MissingDays), lines.Sum(x => x.WithoutProjection));
        return (report, subscriptions);
    }
}

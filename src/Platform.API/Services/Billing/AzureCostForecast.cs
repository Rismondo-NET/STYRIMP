using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.API.Services.Billing;

internal sealed record AzureCostForecast(DateOnly? Through, int MonthDays, decimal? Total, string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Cost = null)
{
    // Usage dates and the export's billing month are UTC, even when Vienna is already in the next month.
    // Age the sample at publication, so waiting another day cannot turn a partial day into a complete one.
    internal static DateOnly? Cutoff(AzureCostSnapshot snapshot, DateTimeOffset now)
    {
        if (snapshot.Billed || snapshot.Month != AzureCostImport.PeriodMonth("current", now)) return null;
        return DateOnly.FromDateTime(snapshot.SyncedAt.UtcDateTime).AddDays(-3);
    }

    internal static async Task<(AzureCostForecast? Report, Dictionary<Guid, AzureCostForecast> Subscriptions)> ReadAsync(
        IQueryable<AzureCost> rows, IEnumerable<Guid> subscriptionIds, AzureCostSnapshot snapshot,
        DateTimeOffset now, bool enabled, bool failed, bool stale, bool partner, decimal? factor, CancellationToken token)
    {
        if (Cutoff(snapshot, now) is not { } through) return (null, []);
        var start = snapshot.Month;
        var monthDays = DateTime.DaysInMonth(start.Year, start.Month);
        var reason = !enabled ? "off" : failed ? "failed" :
            stale || snapshot.SyncedAt < now.AddHours(-48) || snapshot.SyncedAt > now ? "stale" :
            !partner && factor == null ? "unpriced" : through < start.AddDays(6) ? "tooEarly" : null;
        if (reason != null) return (new(null, monthDays, null, reason), []);

        // The store has service labels, not purchase types. Count recognisable purchases and net
        // credits once. Count distinct dates per subscription so another subscription cannot fill a gap.
        var samples = await rows.Where(x => x.UsageDate >= start && x.UsageDate <= through)
            .Select(x => new { x.AzureSubscriptionId, x.UsageDate, x.Cost,
                Label = x.Service.ToLower().Replace(" ", "").Replace("-", "") })
            .GroupBy(x => x.AzureSubscriptionId)
            .Select(g => new
            {
                Id = g.Key, First = g.Min(x => x.UsageDate), Days = g.Select(x => x.UsageDate).Distinct().Count(),
                Amount = g.Sum(x => x.Cost),
                Recurring = g.Sum(x => x.Cost <= 0 || x.Label.Contains("marketplace") || x.Label.Contains("purchase") ||
                    x.Label.Contains("reservation") || x.Label.Contains("savingsplan") ||
                    x.Label.Contains("onetime") || x.Label.Contains("oneoff") ? 0m : x.Cost)
            }).ToDictionaryAsync(x => x.Id, token);

        AzureCostForecast Estimate(decimal amount, decimal recurring)
        {
            var forecast = amount + recurring * (monthDays - through.Day) / through.Day;
            return new(through, monthDays, factor is decimal rate ? Pricing.RoundPrice(forecast * rate) : null,
                null, partner ? Pricing.RoundPrice(forecast) : null);
        }

        Dictionary<Guid, AzureCostForecast> subscriptions = [];
        foreach (var id in subscriptionIds)
        {
            subscriptions[id] = !samples.TryGetValue(id, out var sample) || sample.First != start
                ? new(through, monthDays, null, "partial")
                : sample.Days != through.Day ? new(through, monthDays, null, "gap")
                : Estimate(sample.Amount, sample.Recurring);
        }
        // Never present a subtotal as a customer forecast. Round only after combining the raw amounts.
        var report = subscriptions.Values.FirstOrDefault(x => x.Reason != null)
            ?? Estimate(samples.Values.Sum(x => x.Amount), samples.Values.Sum(x => x.Recurring));
        return (report, subscriptions);
    }
}

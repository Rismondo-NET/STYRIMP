using System.Data;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.API.Services.Billing;

internal static class AzureCostReport
{
    private sealed record Line(string Name, Guid? Id, decimal? Total,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AzureCostForecast? Forecast = null);
    private sealed record PartnerLine(string Name, Guid? Id, decimal? Total, decimal Cost,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AzureCostForecast? Forecast = null);
    private sealed record CustomerReport(string? Month, string[] Months, string? Currency, DateOnly? DataThrough, bool? Billed, DateTimeOffset? LastSyncedAt, bool Stale,
        decimal? Total, decimal? PreviousTotal, Line[] Days, Line[] Subscriptions, Line[] Services,
        Guid? SubscriptionId = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PortalVisible = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AzureCostForecast? Forecast = null);
    private sealed record Part(string Name, Guid? Id, decimal Amount);

    // Allocate fractional cents by rounding the running sum in stable display order.
    private static PartnerLine[] Lines(IEnumerable<Part> parts, decimal? factor)
    {
        decimal sum = 0, cost = 0, price = 0;
        return parts.Select(p =>
        {
            sum += p.Amount;
            var nextCost = Pricing.RoundPrice(sum);
            var nextPrice = Pricing.RoundPrice(sum * (factor ?? 0));
            var line = new PartnerLine(p.Name, p.Id, factor == null ? null : nextPrice - price, nextCost - cost);
            cost = nextCost;
            price = nextPrice;
            return line;
        }).ToArray();
    }

    private static bool IsStale(bool keptEarlierData, DateTimeOffset? success, DateTimeOffset now) =>
        keptEarlierData || success == null || success < now.AddHours(-48);

    internal static async Task<bool> IsStaleAsync(PlatformDbContext db, bool keptEarlierData, DateTimeOffset now, CancellationToken token) =>
        IsStale(keptEarlierData, await db.Set<AzureCostSync>().Select(x => x.LastSuccessAt).SingleAsync(token), now);

    internal static async Task<IResult> ReadAsync(PlatformDbContext db, Guid customerId, string? month, string? subscriptionId, bool partner, DateTimeOffset now, CancellationToken token)
    {
        if (month != null && !DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _)) throw new BillingError("Choose a month in yyyy-MM format.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var customer = await db.Customers.AsNoTracking().Where(x => x.Id == customerId)
            .SingleOrDefaultAsync(token) ?? throw new BillingError("Customer not found. Choose another customer.", 404);
        if (customer.Status != "active") throw new BillingError("Azure costs are unavailable for this customer.", 403);
        var portalVisible = partner ? customer.AllowedModules.Contains("azure-costs", StringComparer.OrdinalIgnoreCase)
            && !customer.DisabledModules.Contains("azure-costs", StringComparer.OrdinalIgnoreCase) : (bool?)null;
        var markup = Pricing.AzureMarkup(customer, await db.BillingSettings.AsNoTracking().SingleAsync(token));
        var factor = markup == null ? (decimal?)null : 1 + markup / 100;
        var own = db.AzureCosts.AsNoTracking().Where(x => x.CustomerId == customerId);
        var snapshots = await db.AzureCostSnapshots.AsNoTracking().Where(x => own.Any(c => c.SnapshotId == x.Id))
            .OrderByDescending(x => x.Month).ToListAsync(token);
        var months = snapshots.Select(x => x.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture)).ToArray();
        month ??= months.FirstOrDefault();
        static BillingError MissingSubscription() => new("Subscription not found for this month. Choose another subscription.", 404);
        if (month == null && subscriptionId != null) throw MissingSubscription();
        if (month == null) return Results.Ok(new CustomerReport(null, [], null, null, null, null, true, null, null, [], [], [], PortalVisible: portalVisible));
        var index = Array.IndexOf(months, month);
        if (index < 0) throw new BillingError("No usage for this month. Choose another month.", 404);
        var snapshot = snapshots[index];
        Guid? selectedId = null;
        var selected = own;
        if (subscriptionId != null)
        {
            if (!Guid.TryParse(subscriptionId, out var id)) throw MissingSubscription();
            selectedId = id;
            selected = own.Where(x => x.AzureSubscriptionId == id);
        }
        var sync = await db.Set<AzureCostSync>().Select(x => new
        {
            x.Enabled, x.LastSuccessAt,
            Failed = db.Set<AzureCostOperation>().Any(op => op.Period == "current" && !op.Completed && op.Problem != null)
        }).SingleAsync(token);
        var stale = IsStale(snapshot.KeptEarlierData, sync.LastSuccessAt, now);
        var previous = snapshots.ElementAtOrDefault(index + 1);
        decimal? previousCost = null;
        if (previous != null && previous.Month.AddMonths(1) == snapshot.Month && previous.Currency == snapshot.Currency)
        {
            // Usage can be reported a few days before or after its billing month.
            var through = previous.Month.AddDays(snapshot.DataThrough.DayNumber - snapshot.Month.DayNumber);
            previousCost = await selected.Where(x => x.SnapshotId == previous.Id && (snapshot.Billed || x.UsageDate <= through))
                .SumAsync(x => x.Cost, token);
        }
        var rows = selected.Where(x => x.SnapshotId == snapshot.Id);
        var days = await rows.GroupBy(x => x.UsageDate).OrderBy(g => g.Key)
            .Select(g => new { Day = g.Key, Amount = g.Sum(x => x.Cost) }).ToListAsync(token);
        if (days.Count == 0 && subscriptionId != null) throw MissingSubscription();
        var subscriptions = await AzureCostForecast.SubscriptionsAsync(own.Where(x => x.SnapshotId == snapshot.Id), snapshot, now, token);
        // Basic exports omit display names. Reuse only this customer's own earlier usage.
        var unnamed = subscriptions.Where(x => string.IsNullOrEmpty(x.Name)).Select(x => x.Id).ToArray();
        Dictionary<Guid, string> names = [];
        if (unnamed.Length > 0)
        {
            names = await (from cost in own
                           join file in db.AzureCostSnapshots on cost.SnapshotId equals file.Id
                           where unnamed.Contains(cost.AzureSubscriptionId) && cost.SubscriptionName != "" && file.Month <= snapshot.Month
                           group new { cost.SubscriptionName, file.SyncedAt } by cost.AzureSubscriptionId into g
                           select new { Id = g.Key, Name = g.OrderByDescending(x => x.SyncedAt).ThenBy(x => x.SubscriptionName).First().SubscriptionName })
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);
        }
        var services = await rows.GroupBy(x => x.Service).OrderBy(g => g.Key)
            .Select(g => new Part(g.Key, null, g.Sum(x => x.Cost))).ToListAsync(token);
        var sum = days.Sum(x => x.Amount);
        decimal? Price(decimal? amount) => amount * factor is decimal price ? Pricing.RoundPrice(price) : null;
        var daily = Lines(days.Select(x => new Part(x.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), null, x.Amount)), factor);
        var subs = Lines(subscriptions.Select(x => new Part(
            string.IsNullOrEmpty(x.Name) ? names.GetValueOrDefault(x.Id) ?? x.Id.ToString() : x.Name, x.Id, x.Amount)), factor);
        var scope = subscriptions.Where(s => selectedId == null || s.Id == selectedId);
        var (forecast, forecasts) = await AzureCostForecast.ReadAsync(rows, scope, snapshot, now,
            sync.Enabled, sync.Failed, partner, factor, token);
        // The selector retains every option. A filtered breakdown has just one independently rounded line.
        for (var i = 0; i < subs.Length; i++)
        {
            var id = subscriptions[i].Id;
            if (selectedId != null && id != selectedId) continue;
            var line = selectedId == null ? subs[i] : subs[i] with { Cost = Pricing.RoundPrice(sum), Total = Price(sum) };
            // The allocated line can be one cent higher than its independently rounded projection.
            if (forecasts.TryGetValue(id, out var projection))
                line = line with { Forecast = projection with
                {
                    Cost = projection.Cost < line.Cost ? line.Cost : projection.Cost,
                    Total = projection.Total < line.Total ? line.Total : projection.Total
                } };
            subs[i] = line;
        }
        var byService = Lines(services, factor);
        if (partner) return Results.Ok(new
        {
            month, months, subscriptionId = selectedId, portalVisible, snapshot.Currency, snapshot.DataThrough, snapshot.Billed, lastSyncedAt = snapshot.SyncedAt, stale, total = Price(sum), previousTotal = Price(previousCost),
            days = daily, subscriptions = subs, services = byService, cost = Pricing.RoundPrice(sum), markupPercent = markup,
            forecast, previousCost = previousCost.HasValue ? Pricing.RoundPrice(previousCost.Value) : (decimal?)null
        });
        static Line[] Public(PartnerLine[] parts) => parts.Select(x => new Line(x.Name, x.Id, x.Total, x.Forecast)).ToArray();
        return Results.Ok(new CustomerReport(month, months, snapshot.Currency, snapshot.DataThrough, snapshot.Billed, snapshot.SyncedAt, stale,
            Price(sum), Price(previousCost), Public(daily), Public(subs), Public(byService), selectedId, Forecast: forecast));
    }
}

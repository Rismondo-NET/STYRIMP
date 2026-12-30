using System.Text.Json;
using System.Text.Json.Serialization;

namespace Platform.Core.Modules.Customers;

// SkuKey must be product-qualified (for example, ProductId:SkuId). Names and terms can change.
// Supply IsUsageBased from LicenseRequestPolicy so legacy and metered offers are excluded too.
public sealed record SeatSubscription(Guid CustomerId, string SubscriptionId, string? SkuKey, string? Name,
    int? Quantity, string? Status, string? Term, bool IsAzurePlan, bool IsUsageBased)
{
    public bool Counts => string.Equals(Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase) && !IsAzurePlan && !IsUsageBased;
}

public sealed record SeatRun(DateOnly From, DateOnly To, int? Quantity, string? SkuKey);

// Version 1 readers ignore the extra fields. A departed subscription contributes zero to their totals.
public sealed record StoredSeat([property: JsonRequired] string SubscriptionId, [property: JsonRequired] string? SkuKey,
    [property: JsonRequired] string? Name, [property: JsonRequired] int? Quantity, SeatRun[]? Runs = null, bool Departed = false)
{
    // Null means that this version cannot read the stored row.
    public static StoredSeat[]? Read(int format, string json)
    {
        if (format != 1) return null;
        try
        {
            var rows = JsonSerializer.Deserialize<StoredSeat?[]>(json);
            return rows == null || rows.Any(r => r?.SubscriptionId == null) ||
                rows.DistinctBy(r => r!.SubscriptionId, StringComparer.OrdinalIgnoreCase).Count() != rows.Length ? null : rows!;
        }
        catch (JsonException) { return null; }
    }

    public static StoredSeat[] Merge(IEnumerable<StoredSeat> current, DateOnly day, StoredSeat[] previous, DateOnly priorDay)
    {
        var old = previous.ToDictionary(r => r.SubscriptionId, StringComparer.OrdinalIgnoreCase);
        var merged = new List<StoredSeat>();
        SeatRun[] History(StoredSeat r) => r.Runs ?? [new(priorDay, priorDay, r.Quantity, r.SkuKey)];
        foreach (var row in current)
        {
            var runs = old.Remove(row.SubscriptionId, out var prior) ? History(prior) : [];
            if (runs.Length == 0 || runs[^1].To < day)
            {
                if (runs.Length > 0 && runs[^1].To == day.AddDays(-1) && runs[^1].Quantity == row.Quantity &&
                    runs[^1].SkuKey == row.SkuKey)
                    runs = [.. runs[..^1], runs[^1] with { To = day }];
                else runs = [.. runs, new(day, day, row.Quantity, row.SkuKey)];
            }
            merged.Add(row with { Runs = runs });
        }
        foreach (var row in old.Values)
            merged.Add(row with { Quantity = 0, Departed = true, Runs = History(row) });
        return merged.ToArray();
    }
}

public sealed record SeatObservation(Guid CustomerId, DateTimeOffset ReadAt, bool Complete, IReadOnlyList<SeatSubscription> Rows)
{
    public void Validate(Guid customerId)
    {
        if (CustomerId != customerId) throw new ArgumentException("The read belongs to another customer.");

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows)
        {
            if (row.CustomerId != customerId) throw new ArgumentException("The subscription belongs to another customer.");
            if (string.IsNullOrWhiteSpace(row.SubscriptionId) || !ids.Add(row.SubscriptionId.Trim()))
                throw new ArgumentException("A subscription ID is missing or repeated.");
        }
    }

    public DateOnly Month
    {
        get
        {
            var day = SubscriptionDates.LocalDate(ReadAt);
            return new(day.Year, day.Month, 1);
        }
    }
}

public enum SeatState { Unknown, Absent, Present }
public readonly record struct SeatCount(SeatState State, long? Quantity);
public sealed record SeatChange(string? SkuKey, string Name, SeatCount Before, SeatCount After)
{
    public long? Delta => After.Quantity - Before.Quantity;
}

public sealed record SeatRead(DateTimeOffset ReadAt, DateOnly Month, bool Complete);
public sealed record SeatComparison(Guid CustomerId, SeatRead? Before, SeatRead? After, IReadOnlyList<SeatChange> Rows)
{
    public static SeatComparison Compare(Guid customerId, SeatObservation? before, SeatObservation? after)
    {
        if (customerId == Guid.Empty) throw new ArgumentException("Choose a customer.", nameof(customerId));
        if (before?.Month >= after?.Month) throw new ArgumentException("Choose two months in chronological order.");

        var unknown = new List<SeatChange>();
        var first = Summarize(customerId, before, unknown);
        var unidentifiedBefore = unknown.Count;
        var last = Summarize(customerId, after, unknown);
        var rows = first.Keys.Union(last.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
            .Select(key =>
            {
                first.TryGetValue(key, out var old);
                last.TryGetValue(key, out var current);
                return new SeatChange(current?.OriginalKey ?? old!.OriginalKey, current?.Name ?? old?.Name ?? "Unnamed product",
                    Count(before, old, unidentifiedBefore > 0), Count(after, current, unknown.Count > unidentifiedBefore));
            }).Concat(unknown).ToArray();
        return new(customerId, Read(before), Read(after), rows);
    }

    private static SeatRead? Read(SeatObservation? observation) =>
        observation == null ? null : new(observation.ReadAt, observation.Month, observation.Complete);

    private sealed record Total(string OriginalKey, string? Name, long? Quantity);

    private static SeatCount Count(SeatObservation? observation, Total? total, bool unidentified)
    {
        if (observation?.Complete != true) return new(SeatState.Unknown, null);
        if (total == null) return unidentified ? new(SeatState.Unknown, null) : new(SeatState.Absent, 0);
        return total.Quantity == null ? new(SeatState.Unknown, null) : new(SeatState.Present, total.Quantity);
    }

    private static Dictionary<string, Total> Summarize(Guid customerId, SeatObservation? observation, List<SeatChange> unknown)
    {
        var totals = new Dictionary<string, Total>(StringComparer.OrdinalIgnoreCase);
        if (observation == null) return totals;
        observation.Validate(customerId);
        foreach (var row in observation.Rows)
        {
            // Match the overview's active seats, independent of billing cycle or commitment.
            if (!row.Counts) continue;

            // Without a product we cannot match across months, even by subscription ID.
            if (row.SkuKey?.Split(':') is not [var product, var sku] ||
                string.IsNullOrWhiteSpace(product) || string.IsNullOrWhiteSpace(sku))
            {
                var count = new SeatCount(SeatState.Unknown, null);
                unknown.Add(new(null, "Unknown product", count, count));
                continue;
            }
            var original = row.SkuKey.Trim();
            sku = sku.Trim();
            var key = product.Trim() + ":" + (sku.All(char.IsAsciiDigit) ? sku.TrimStart('0').PadLeft(1, '0') : sku);
            var name = string.IsNullOrWhiteSpace(row.Name) ? null : row.Name.Trim();
            totals[key] = totals.TryGetValue(key, out var previous)
                ? new(previous.OriginalKey, previous.Name ?? name, previous.Quantity + row.Quantity)
                : new(original, name, row.Quantity);
        }
        return totals;
    }
}

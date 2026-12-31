using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

public static partial class LicenseRoutes
{
    private static async Task<IResult> CompareSeatsAsync(Guid customerId, bool admin, IQueryCollection query,
        PlatformDbContext db, ILogger<SeatComparison> logger, CancellationToken token)
    {
        static bool Month(string? value, out DateOnly month) =>
            DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out month);
        static string Label(DateOnly month) => month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        static object Count(SeatCount value) => new { state = value.State.ToString().ToLowerInvariant(), value.Quantity };

        DateOnly from = default, to = default;
        if (query.Count != 0 && (query.Count != 2 || !Month(query["from"], out from) ||
            !Month(query["to"], out to) || from >= to))
            return Results.BadRequest(new { message = "Choose two different months in chronological order using YYYY-MM." });

        var today = SubscriptionDates.LocalDate(DateTimeOffset.UtcNow);
        var current = new DateOnly(today.Year, today.Month, 1);
        var oldest = current.AddMonths(-23);
        var history = await db.LicenseSeatObservations.AsNoTracking()
            .Where(s => s.CustomerId == customerId && s.Month >= oldest && s.Month <= current)
            .ToListAsync(token);
        var readings = new SortedDictionary<DateOnly, SeatObservation>();
        foreach (var stored in history)
        {
            if (ReadSeatObservation(customerId, stored) is { } observation)
                readings.Add(stored.Month, observation);
            else logger.LogWarning("A saved seat reading could not be read and was omitted.");
        }
        var months = readings.Keys.ToArray();
        if (query.Count == 0)
        {
            if (months.Length > 0) to = months[^1];
            if (months.Length > 1) from = months[^2];
        }
        else if (!months.Contains(from) || !months.Contains(to))
            return Results.BadRequest(new { message = "Choose months with saved seat readings." });

        object? Describe(SeatRead? read) => read == null ? null : new
        {
            month = Label(read.Month), read.ReadAt, soFar = read.Month == current,
            early = read.Month < current && SubscriptionDates.LocalDate(read.ReadAt) < read.Month.AddMonths(1).AddDays(-4)
        };

        var comparison = SeatComparison.Compare(customerId, readings.GetValueOrDefault(from), readings.GetValueOrDefault(to));
        var warning = await db.Customers.AnyAsync(c => c.Id == customerId && c.LicensesLastSyncStatus == "success" &&
            c.LicensesLastSyncError != null, token);
        return Results.Ok(new
        {
            months = months.Select(Label), before = Describe(comparison.Before), after = Describe(comparison.After),
            note = !warning ? null : "The latest sync could not save seat history. " +
                (admin ? "Sync again." : "Ask your partner to sync again."),
            rows = comparison.Rows.Select(row => new
            {
                skuKey = admin ? row.SkuKey : null, row.Name, before = Count(row.Before), after = Count(row.After), row.Delta
            })
        });
    }

    internal static SeatObservation? ReadSeatObservation(Guid customerId, LicenseSeatObservation stored)
    {
        try
        {
            if (stored.FormatVersion != 1) throw new JsonException();
            var rows = JsonSerializer.Deserialize<StoredSeat[]>(stored.Rows) ?? throw new JsonException();
            var observation = new SeatObservation(customerId, stored.ReadAt, true, rows.Where(r => r?.Departed != true).Select(r =>
                r == null ? throw new JsonException() : new SeatSubscription(customerId, r.SubscriptionId,
                    r.SkuKey, r.Name, r.Quantity, "active", null, false, false)).ToArray());
            observation.Validate(customerId);
            if (observation.Month != stored.Month) throw new JsonException();
            return observation;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }
}

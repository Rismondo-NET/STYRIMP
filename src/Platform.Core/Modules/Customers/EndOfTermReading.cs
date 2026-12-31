using System.Globalization;
using System.Text.Json;
using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// What may be kept of one end-of-term answer: the action, the day it takes effect, the scheduled seats and when it was
/// read. Never the answer itself. <see cref="EffectiveDate"/> is the last day of the term the answer belongs to
/// (Microsoft's inclusive UTC day), so an answer for another term is recognised without keeping anything else.
/// Nothing stores or schedules this yet.
/// </summary>
public sealed record EndOfTermReading(string Action, DateOnly EffectiveDate, int? Quantity, DateTimeOffset ReadAt)
{
    /// <summary>A time further ahead of the clock than this says nothing. A few minutes allow for clock drift.</summary>
    internal static readonly TimeSpan ClockDrift = TimeSpan.FromMinutes(5);
    private const string DayFormat = "yyyy-MM-dd";

    /// <summary>
    /// The value of an answer for the term that ends on <paramref name="lastDay"/>, or null when the answer cannot be
    /// tied to that term: an unreadable answer, or one for another term. An answer for this term whose action is not
    /// clear is a value too, because it no longer supports what was read before.
    /// </summary>
    public static EndOfTermReading? From(SubscriptionDetails details, DateOnly lastDay, DateTimeOffset readAt)
    {
        var term = details.EndOfTerm;
        if (details.CommitmentEnd is { } end && Day(end) != lastDay) return null;
        // Microsoft may date the action on the last day or on the day the next term starts.
        if (term.EffectiveDate is { } at
                ? Day(at) != lastDay && Day(at) != lastDay.AddDays(1)
                : details.CommitmentEnd == null) return null;
        var quantity = term.State == "change" ? term.Quantity : null;
        return Valid(term.State, quantity) ? new(term.State, lastDay, quantity, readAt.ToUniversalTime()) : null;
    }

    /// <summary>The stored form, without the read time, which has a column of its own.</summary>
    public string ToJson() => JsonSerializer.Serialize(new
    {
        action = Action,
        effectiveDate = EffectiveDate.ToString(DayFormat, CultureInfo.InvariantCulture),
        quantity = Quantity
    });

    /// <summary>Reads the stored form. Anything incomplete or unexpected counts as never read.</summary>
    public static EndOfTermReading? Parse(string? json, DateTimeOffset? readAt)
    {
        if (string.IsNullOrWhiteSpace(json) || readAt is not { } read) return null;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("effectiveDate", out var date) || date.ValueKind != JsonValueKind.String ||
                !DateOnly.TryParseExact(date.GetString(), DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return null;
            int? quantity = null;
            if (root.TryGetProperty("quantity", out var count) && count.ValueKind != JsonValueKind.Null)
            {
                if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var seats)) return null;
                quantity = seats;
            }
            return Valid(action.GetString()!, quantity) ? new(action.GetString()!, day, quantity, read.ToUniversalTime()) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Whether this still describes the subscription: it is active, its term has not ended, it is the term that was read
    /// and it did not start after the read. A read time far in the future counts as not read.
    /// </summary>
    public bool IsCurrent(LicenseSubscription item, DateTimeOffset now) =>
        ReadAt <= now + ClockDrift && IsActive(item) && Term(item) is { } term && term.LastDay == EffectiveDate &&
        term.LastDay >= SubscriptionDates.LocalDate(now) && !(term.Start > ReadAt);

    internal static bool IsActive(LicenseSubscription item) =>
        string.Equals(item.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase);

    /// <summary>The term in the stored inventory, or null when it names no readable end.</summary>
    internal static (DateOnly LastDay, DateTimeOffset? Start)? Term(LicenseSubscription item) =>
        SubscriptionDates.TryCommitment(item, out var start, out var end) && end is { Year: < 9999 } last
            ? (Day(last), start)
            : null;

    private static DateOnly Day(DateTimeOffset instant) => DateOnly.FromDateTime(instant.UtcDateTime);

    private static bool Valid(string action, int? quantity) => action switch
    {
        "change" => quantity > 0,
        "renew" or "extended" or "cancel" or "unknown" => quantity == null,
        _ => false
    };
}

/// <summary>What is kept per subscription: the last good value and the last read that gave none.</summary>
public sealed record EndOfTermStored(EndOfTermReading? Reading = null, DateTimeOffset? FailedAt = null)
{
    /// <summary>
    /// Takes over the result of one read. A failed read never removes or replaces a value. A value replaces only an
    /// older one, so a late result cannot undo a newer one.
    /// </summary>
    public EndOfTermStored Apply(EndOfTermOutcome outcome, DateTimeOffset now)
    {
        var limit = now + EndOfTermReading.ClockDrift;
        var failed = FailedAt <= limit ? FailedAt : null;
        if (outcome.Reading is not { } fresh)
            return this with { FailedAt = failed > outcome.AttemptedAt ? failed : outcome.AttemptedAt };
        if (Reading is { } kept && kept.ReadAt <= limit && kept.ReadAt >= fresh.ReadAt) return this;
        return new(fresh, failed > fresh.ReadAt ? failed : null);
    }
}

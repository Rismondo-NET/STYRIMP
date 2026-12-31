using System.Text.Json;
using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

public readonly record struct SubscriptionDates(DateTimeOffset? TermEnd, bool NoEndDate, DateTimeOffset? CancellationAllowedUntilDate)
{
    private static readonly TimeZoneInfo Vienna = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");
    public static DateOnly LocalDate(DateTimeOffset instant) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Vienna).Date);
    /// <summary>Midnight in Vienna at the start of that day. Daylight saving changes at 02:00 and 03:00, never then.</summary>
    public static DateTimeOffset DayStart(DateOnly day) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), Vienna), TimeSpan.Zero);

    public bool Matches(string filter, bool? autoRenew, string? term, DateOnly today)
    {
        if (TermEnd == null) return false;
        var days = LocalDate(TermEnd.Value).DayNumber - today.DayNumber;
        if (days < 0 || days > (filter switch { "60" => 60, "90" => 90, _ => 30 })) return false;
        // These v1 filters group settings only. Neither setting establishes the scheduled action.
        if (filter == "ending") return autoRenew == false;
        if (filter != "renewing") return true;
        // A monthly billing plan can still have an annual commitment.
        var duration = term?.Trim().ToUpperInvariant();
        return autoRenew == true && duration is { Length: >= 3 } && duration[0] == 'P' &&
            int.TryParse(duration.AsSpan(1, duration.Length - 2), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var units) &&
            (duration[^1] == 'Y' && units >= 1 || duration[^1] == 'M' && units > 1);
    }

    /// <summary>The dates people see. The payload wins over the stored end.</summary>
    public static SubscriptionDates Read(string? payload, DateTimeOffset? storedEnd = null)
    {
        var (day, instant, cancellation) = Parse(payload);
        // New commerce gives an inclusive calendar day. Its last UTC second can be tomorrow in Vienna.
        // Keep the stated UTC day from every source, without guessing a legacy adjustment.
        var end = Day(day ?? instant ?? Known(storedEnd));
        var unlimited = end is { Year: 9999 };
        return new(unlimited ? null : end, unlimited, cancellation is { Year: 9999 } ? null : cancellation);
    }

    /// <summary>The value for the database and the integration API, exactly as Microsoft sent it.</summary>
    public static DateTimeOffset? StoredEnd(string? payload, DateTimeOffset? storedEnd = null)
    {
        var (day, instant, _) = Parse(payload);
        return day ?? instant ?? Known(storedEnd);
    }

    // Year 1 is an empty .NET date.
    private static DateTimeOffset? Known(DateTimeOffset? value) => value is { Year: 1 } ? null : value;

    private static DateTimeOffset? Day(DateTimeOffset? value) =>
        value is { } date ? new DateTimeOffset(date.UtcDateTime.Date, TimeSpan.Zero) : null;

    private static (DateTimeOffset? Day, DateTimeOffset? Instant, DateTimeOffset? Cancellation) Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return default;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            return root.ValueKind != JsonValueKind.Object ? default : (ReadDate(root, "commitmentEndDate", allowDay: true),
                ReadDate(root, "commitmentEndDateTime"), ReadDate(root, "cancellationAllowedUntilDate"));
        }
        catch (JsonException) { return default; }
    }

    // A missing date can be optional. Never use a fallback to repair conflicting or malformed evidence.
    internal static bool TryCommitment(JsonElement root, out DateTimeOffset? start, out DateTimeOffset? end)
    {
        bool Read(string name, out DateTimeOffset? value)
        {
            var day = ReadDate(root, name, true);
            var instant = ReadDate(root, name + "Time");
            value = instant ?? day;
            if (root.TryGetProperty(name, out _) && day is not { Year: < 9999 } ||
                root.TryGetProperty(name + "Time", out _) && instant is not { Year: < 9999 }) return false;
            // The inclusive end day can be midnight in one field and 23:59:59 in the other.
            return day == null || instant == null || day.Value.UtcDateTime.Date == instant.Value.UtcDateTime.Date;
        }
        var valid = Read("commitmentStartDate", out start) & Read("commitmentEndDate", out end);
        start = start?.AddTicks(-(start.Value.Ticks % 10)); // PostgreSQL microseconds
        return valid && (start == null || end == null || start <= end);
    }

    public static bool TryCommitment(LicenseSubscription item, out DateTimeOffset? start, out DateTimeOffset? end)
    {
        start = null;
        end = item.CommitmentEndAt;
        if (item.RawPayload == null) return true;
        try
        {
            using var doc = JsonDocument.Parse(item.RawPayload, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return doc.RootElement.ValueKind == JsonValueKind.Object && TryCommitment(doc.RootElement, out start, out end) &&
                end?.UtcDateTime.Date == item.CommitmentEndAt?.UtcDateTime.Date;
        }
        catch (JsonException) { return false; }
    }

    internal static DateTimeOffset? ReadDate(JsonElement root, string name, bool allowDay = false)
    {
        if (!root.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.String ||
            !field.TryGetDateTime(out var date) || date.Year == 1 || (!allowDay && field.GetString()!.Length == 10)) return null;
        // A date or timestamp without an offset is UTC, independent of the API host's time zone.
        return date.Kind == DateTimeKind.Unspecified
            ? new DateTimeOffset(date, TimeSpan.Zero)
            : field.TryGetDateTimeOffset(out var instant) ? instant.ToUniversalTime() : null;
    }
}

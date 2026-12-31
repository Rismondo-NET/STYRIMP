using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// What may be kept of one end-of-term answer: the action, the day it takes effect, the scheduled seats and when it was
/// read. Never the answer itself. <see cref="EffectiveDate"/> is the last day of the term the answer belongs to
/// (Microsoft's inclusive UTC day), so an answer for another term is recognised without keeping anything else.
/// </summary>
public sealed record EndOfTermReading(string Action, DateOnly EffectiveDate, int? Quantity, DateTimeOffset ReadAt)
{
    /// <summary>A time further ahead of the clock than this says nothing. A few minutes allow for clock drift.</summary>
    internal static readonly TimeSpan ClockDrift = TimeSpan.FromMinutes(5);
    private const string DayFormat = "yyyy-MM-dd";

    /// <summary>
    /// From this instant on the value is not shown: 48 hours after it was asked, or when the last day of its term is over in
    /// Vienna, whichever comes first. Staff pages get this instant with the value and only compare it.
    /// </summary>
    public DateTimeOffset ExpiresAt => Expiry(ReadAt, EffectiveDate);

    /// <summary>
    /// The precision that is stored. Attempts are compared at it, so a value and a failure within one microsecond are at the
    /// same time, and then the failure counts.
    /// </summary>
    internal static DateTimeOffset Microseconds(DateTimeOffset at) => at.ToUniversalTime().AddTicks(-(at.UtcTicks % 10));

    internal static DateTimeOffset Expiry(DateTimeOffset askedAt, DateOnly? lastDay)
    {
        var age = askedAt.ToUniversalTime() + EndOfTermStored.MaxAge;
        return lastDay is { Year: < 9999 } day && SubscriptionDates.DayStart(day.AddDays(1)) is var over && over < age ? over : age;
    }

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
        return Valid(term.State, quantity) ? new(term.State, lastDay, quantity, Microseconds(readAt)) : null;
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

/// <summary>
/// What staff see of a stored read. <see cref="State"/> is "unknown" when the value is old, belongs to another term or a later
/// attempt failed or could not be stored. <see cref="FailedAt"/> is set only when the last attempt failed.
/// <see cref="AttemptedAt"/> is the attempt that decided this: between two answers the newer one wins, and Unknown on a tie.
/// <see cref="ExpiresAt"/> is set with a value, from then on it is unknown. <see cref="TermDay"/> is the last day of the term
/// this is about: a page that shows another term does not use it.
/// </summary>
public sealed record EndOfTermView(string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Quantity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ReadAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? FailedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? AttemptedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? TermDay = null);

/// <summary>
/// What is kept per subscription: the last good value and the last read that gave none. The value and the failure time are
/// in <c>end_of_term</c>, the read time of the value in <c>end_of_term_read_at</c>. <see cref="UnsavedAt"/> is never
/// stored: a later read gave a value that could not be saved, see <see cref="EndOfTermUnsaved"/>.
/// </summary>
public sealed record EndOfTermStored(EndOfTermReading? Reading = null, DateTimeOffset? FailedAt = null,
    DateTimeOffset? UnsavedAt = null)
{
    /// <summary>An older value is no longer shown, like an inventory that was not synced for as long.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(48);
    private const string FailedName = "failedAt";

    /// <summary>The stored row together with what this process could not store. Every page and plan reads through here.</summary>
    public static EndOfTermStored Read(LicenseSubscription item) =>
        EndOfTermUnsaved.AddTo(item, Parse(item.EndOfTerm, item.EndOfTermReadAt));

    public static EndOfTermStored Parse(string? json, DateTimeOffset? readAt)
    {
        DateTimeOffset? failed = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(json))
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty(FailedName, out var field) &&
                    field.ValueKind == JsonValueKind.String && field.TryGetDateTimeOffset(out var at))
                    failed = at.ToUniversalTime();
            }
        }
        catch (JsonException) { }
        return new(EndOfTermReading.Parse(json, readAt), failed);
    }

    /// <summary>The value of <c>end_of_term</c>, or null when there is nothing to keep.</summary>
    public string? ToJson()
    {
        if (Reading == null && FailedAt == null) return null;
        var json = Reading == null ? new JsonObject() : JsonNode.Parse(Reading.ToJson())!.AsObject();
        if (FailedAt is { } at) json[FailedName] = at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return json.ToJsonString();
    }

    /// <summary>The last attempt gave no value. A failure at the same time as the value counts.</summary>
    public bool Failed => FailedAt != null && !(Reading?.ReadAt > FailedAt);

    /// <summary>The attempt that decides what is shown: the newest one. A time far in the future counts as none.</summary>
    public DateTimeOffset? AttemptedAt(DateTimeOffset now) =>
        new[] { Reading?.ReadAt, FailedAt, UnsavedAt }.Where(at => at <= now + EndOfTermReading.ClockDrift).Max();

    /// <summary>The value that may be used now, or null when it has to be treated as unknown.</summary>
    public EndOfTermReading? Usable(LicenseSubscription item, DateTimeOffset now)
    {
        var limit = now + EndOfTermReading.ClockDrift;
        return Reading is { } value && value.IsCurrent(item, now) && now < value.ExpiresAt &&
            !(Failed && FailedAt <= limit) && !(UnsavedAt > value.ReadAt && UnsavedAt <= limit) ? value : null;
    }

    /// <summary>
    /// What may be shown now for one answer from Partner Center, also a cached one. It counts like a stored read: it has to
    /// belong to the term in the inventory, and a later failure or a later value wins. Only when the inventory names no term
    /// at all is there nothing to compare the answer with.
    /// </summary>
    public EndOfTerm Displayed(LicenseSubscription item, SubscriptionDetails details, DateTimeOffset readAt, DateTimeOffset now)
    {
        readAt = EndOfTermReading.Microseconds(readAt);
        if (EndOfTermReading.Term(item) is { } term)
        {
            var live = EndOfTermReading.From(details, term.LastDay, readAt);
            var next = With(live, readAt, now);
            if (next.Usable(item, now) is not { } usable) return next.Undecided(readAt, now) with { TermDay = term.LastDay };
            var shown = usable == live ? details.EndOfTerm : new(usable.Action, usable.Quantity);
            return shown with { TermDay = term.LastDay, AttemptedAt = usable.ReadAt, ExpiresAt = usable.ExpiresAt };
        }
        // Judged by what the page shows. A term it names but that cannot be read in full contradicts or completes nothing.
        var named = SubscriptionDates.Read(item.RawPayload, item.CommitmentEndAt) is { TermEnd: not null } or { NoEndDate: true };
        var end = details.CommitmentEnd ?? details.EndOfTerm.EffectiveDate;
        var expires = EndOfTermReading.Expiry(readAt, end is { } last ? DateOnly.FromDateTime(last.UtcDateTime) : null);
        return named || AttemptedAt(now) > readAt || (Failed && FailedAt >= readAt) || now >= expires
            ? Undecided(readAt, now)
            : details.EndOfTerm with { AttemptedAt = readAt, ExpiresAt = expires };
    }

    // Unknown, dated by the newer of the answer that was asked about and what is kept.
    private EndOfTerm Undecided(DateTimeOffset readAt, DateTimeOffset now)
    {
        var attempted = AttemptedAt(now) is { } kept && kept > readAt ? kept : readAt;
        return EndOfTerm.Unknown with { AttemptedAt = attempted, FailedAt = Failed && FailedAt == attempted ? attempted : null };
    }

    /// <summary>For staff pages. Null when there is no active license term or nothing was ever tried.</summary>
    public EndOfTermView? View(LicenseSubscription item, DateTimeOffset now)
    {
        if ((Reading == null && FailedAt == null && UnsavedAt == null) || !EndOfTermReading.IsActive(item) ||
            LicenseRequestPolicy.IsUsageBased(item) || EndOfTermReading.Term(item) is not { } term) return null;
        var limit = now + EndOfTermReading.ClockDrift;
        var usable = Usable(item, now);
        return new(usable?.Action ?? "unknown", usable?.Quantity,
            Reading?.ReadAt <= limit ? Reading.ReadAt : null,
            Failed && FailedAt <= limit ? FailedAt : null,
            AttemptedAt(now), usable?.ExpiresAt, term.LastDay);
    }

    /// <summary>
    /// Takes over the result of one read. A failed read never removes or replaces a value. A value replaces only an
    /// older one, so a late result cannot undo a newer one.
    /// </summary>
    public EndOfTermStored Apply(EndOfTermOutcome outcome, DateTimeOffset now) => With(outcome.Reading, outcome.AttemptedAt, now);

    private EndOfTermStored With(EndOfTermReading? fresh, DateTimeOffset attemptedAt, DateTimeOffset now)
    {
        var limit = now + EndOfTermReading.ClockDrift;
        var failed = FailedAt <= limit ? FailedAt : null;
        attemptedAt = EndOfTermReading.Microseconds(attemptedAt);
        if (fresh == null) return this with { FailedAt = failed > attemptedAt ? failed : attemptedAt };
        // At the same time an answer that names no instruction wins, whichever was stored first.
        if (Reading is { } kept && kept.ReadAt <= limit && (kept.ReadAt > fresh.ReadAt ||
            kept.ReadAt == fresh.ReadAt && (fresh.Action != "unknown" || kept.Action == "unknown"))) return this;
        return new(fresh, failed >= fresh.ReadAt ? failed : null, UnsavedAt > fresh.ReadAt ? UnsavedAt : null);
    }
}

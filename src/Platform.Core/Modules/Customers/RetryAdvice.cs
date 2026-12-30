using System.Globalization;
using System.Net.Http.Headers;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// What a person is told when Partner Center asks to wait. Any <c>Retry-After</c> text from the provider becomes a bounded
/// number of seconds: a missing, invalid or past value gives a short default, a huge one stops at a day.
/// </summary>
public static class RetryAdvice
{
    /// <summary>For an answer without a usable time. Matches what the customer list always sent.</summary>
    public static readonly TimeSpan Unknown = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Longest = TimeSpan.FromHours(24);
    private static readonly TimeSpan Shortest = TimeSpan.FromSeconds(1);

    /// <summary>The waiting time named by a header value, or null when it names none.</summary>
    public static TimeSpan? Parse(string? header, DateTimeOffset now)
    {
        if (!RetryConditionHeaderValue.TryParse(header, out var value)) return null;
        // A delay of zero is an answer: retry at once. A date that has passed names nothing.
        if (value.Delta is { } delay) return delay >= TimeSpan.Zero ? delay : null;
        return value.Date is { } date && date > now ? date - now : null;
    }

    public static TimeSpan Bound(TimeSpan? wait) =>
        wait is not { } time ? Unknown : time < Shortest ? Shortest : time > Longest ? Longest : time;

    public static TimeSpan From(string? header, DateTimeOffset now) => Bound(Parse(header, now));

    public static TimeSpan From(string? header) => From(header, DateTimeOffset.UtcNow);

    /// <summary>The value for the <c>Retry-After</c> header of our own answer.</summary>
    public static string Seconds(TimeSpan wait) =>
        Math.Ceiling(Bound(wait).TotalSeconds).ToString(CultureInfo.InvariantCulture);

    public static string Seconds(string? header) => Seconds(From(header));

    /// <summary>Plain words for the time: "in about 2 minutes". It names no clock time, because the reader's time zone is not known here.</summary>
    public static string Describe(TimeSpan wait)
    {
        wait = Bound(wait);
        if (wait <= TimeSpan.FromSeconds(5)) return "in a few seconds";
        if (wait < TimeSpan.FromSeconds(60)) return $"in about {Math.Ceiling(wait.TotalSeconds):0} seconds";
        if (wait <= TimeSpan.FromSeconds(90)) return "in about a minute";
        if (wait < TimeSpan.FromMinutes(55)) return $"in about {Math.Ceiling(wait.TotalMinutes):0} minutes";
        var hours = Math.Ceiling(wait.TotalHours);
        return hours <= 1 ? "in about an hour" : $"in about {hours:0} hours";
    }

    /// <summary>The message of every busy answer. Retrying earlier would only be refused again.</summary>
    public static string BusyMessage(string? header) => BusyMessage(From(header));

    public static string BusyMessage(TimeSpan wait) => $"Partner Center is busy. Try again {Describe(wait)}.";
}

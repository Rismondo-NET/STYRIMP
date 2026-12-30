using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.Customers;

/// <summary>A subscription and the instant until which Microsoft allows a cancellation or seat reduction, as last synced.</summary>
public sealed record ReturnWindowCandidate(string Id, DateTimeOffset Until);

/// <summary>
/// The return windows of one customer that close within 48 hours. When the last complete sync is older, only the
/// number is known and no window counts as open.
/// </summary>
public sealed record ReturnWindowSummary(bool SyncNeeded, int Count, ReturnWindowCandidate[] Closing);

/// <summary>How the filter read the stored dates, so that the list can say why it is empty.</summary>
public sealed record ReturnWindowCheck(bool Fresh, DateTimeOffset? SyncedAt);

/// <summary>
/// The stored `cancellationAllowedUntilDate` says until when Microsoft allows a cancellation or seat reduction. It does not
/// say how many seats can be returned, so nothing here states a number of seats. All comparisons use UTC instants.
/// </summary>
public static class ReturnWindows
{
    /// <summary>The value of the subscription filter "Return window open".</summary>
    public const string Filter = "window";

    /// <summary>Overview shows windows that close within this time. The filter shows every open window.</summary>
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(48);

    /// <summary>The same rule as for renewals: a complete successful sync within 48 hours, and not from the future.</summary>
    public static bool Fresh(DateTimeOffset? sync, DateTimeOffset now) => RenewalWorkflow.Fresh(sync, now);

    /// <summary>Only active subscriptions have a window that matters. Deleted, suspended and disabled ones do not.</summary>
    public static bool Counts(string? status) => string.Equals(status?.Trim(), "active", StringComparison.OrdinalIgnoreCase);

    /// <summary>Open until the deadline. At the deadline itself the window is closed.</summary>
    public static bool IsOpen(DateTimeOffset? until, DateTimeOffset now) => until is { } end && end > now;

    /// <summary>Open, and closing no later than 48 hours from now, inclusive.</summary>
    public static bool ClosesSoon(DateTimeOffset? until, DateTimeOffset now) => IsOpen(until, now) && until!.Value <= now + Horizon;

    /// <summary>
    /// What Overview says about one customer, or null when there is nothing to say. The customer has to be active, have the
    /// Licenses module and automatic license sync on, because only then does the sync keep the dates current.
    /// </summary>
    public static ReturnWindowSummary? Summarize(bool eligible, DateTimeOffset? sync, DateTimeOffset now, IEnumerable<ReturnWindowCandidate> stored)
    {
        if (!eligible) return null;
        var soon = stored.Where(c => ClosesSoon(c.Until, now)).OrderBy(c => c.Until).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
        if (soon.Length == 0) return null;
        return Fresh(sync, now) ? new(false, soon.Length, soon) : new(true, soon.Length, []);
    }

    private sealed record StoredWindow(Guid CustomerId, Guid RowId, string Id, string Payload);

    /// <summary>
    /// Active subscriptions whose stored deadline could lie within the next 48 hours. The day prefix of the stored text is a
    /// loose pre-filter for the database. The exact instant is read and compared here with the shared date parser.
    /// </summary>
    public static async Task<ILookup<Guid, ReturnWindowCandidate>> ReadStoredAsync(PlatformDbContext db, IQueryable<Guid> visibleIds,
        Guid? customerId, DateTimeOffset now, CancellationToken token)
    {
        var first = now.UtcDateTime.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var last = now.UtcDateTime.AddDays(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rows = await db.Database.SqlQuery<StoredWindow>($"""
            SELECT customer_id AS "CustomerId", id AS "RowId", partner_center_subscription_id AS "Id",
                jsonb_build_object('cancellationAllowedUntilDate', raw_payload->'cancellationAllowedUntilDate')::text AS "Payload"
            FROM license_subscriptions
            WHERE (NOT {customerId.HasValue} OR customer_id = {customerId ?? Guid.Empty})
                AND lower(btrim(status, E' \t\n\r')) = 'active'
                AND left(raw_payload->>'cancellationAllowedUntilDate', 10) BETWEEN {first} AND {last}
            """).Where(r => visibleIds.Contains(r.RowId)).ToListAsync(token);
        return rows
            .Select(r => (r.CustomerId, r.Id, Until: SubscriptionDates.Read(r.Payload).CancellationAllowedUntilDate))
            .Where(r => r.Until != null)
            .ToLookup(r => r.CustomerId, r => new ReturnWindowCandidate(r.Id, r.Until!.Value));
    }
}

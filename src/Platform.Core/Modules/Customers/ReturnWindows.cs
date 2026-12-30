using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// A subscription with the instant until which Microsoft allows a cancellation or seat reduction, as last synced.
/// <c>Until</c> is null when the last complete sync is too old for the date to be read, and the name is then unknown too.
/// </summary>
public sealed record ReturnWindowCandidate(string Id, DateTimeOffset? Until, string? Name = null);

/// <summary>What one query read for one customer: the time of the sync it belongs to and its candidates.</summary>
public sealed record StoredReturnWindows(DateTimeOffset Sync, ReturnWindowCandidate[] Rows);

/// <summary>
/// The return windows of one customer that close within 48 hours. When the last complete sync is older, no date was read
/// and <c>Count</c> only says how many subscriptions could have a window in the next days. No window then counts as open.
/// <c>SyncedAt</c> is the sync that the answer belongs to.
/// </summary>
public sealed record ReturnWindowSummary(bool SyncNeeded, int Count, ReturnWindowCandidate[] Closing, DateTimeOffset SyncedAt);

/// <summary>How the filter read the stored dates, so that the list can say why it is empty.</summary>
public sealed record ReturnWindowCheck(bool Fresh, DateTimeOffset? SyncedAt, DateTimeOffset ReadAt);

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
    public static ReturnWindowSummary? Summarize(bool eligible, StoredReturnWindows? stored, DateTimeOffset now)
    {
        if (!eligible || stored == null) return null;
        if (!Fresh(stored.Sync, now))
            return stored.Rows.Length == 0 ? null : new(true, stored.Rows.Length, [], stored.Sync);
        var soon = stored.Rows.Where(c => ClosesSoon(c.Until, now)).OrderBy(c => c.Until).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
        return soon.Length == 0 ? null : new(false, soon.Length, soon, stored.Sync);
    }

    private sealed record StoredWindow(Guid CustomerId, Guid RowId, string Id, DateTimeOffset Sync, string? Name, string? Payload);

    /// <summary>
    /// Active subscriptions that the last complete sync of an eligible customer saw and whose stored deadline could lie within
    /// the next days. The sync time and the rows come from one statement, and only rows with exactly that sync's time count, so a
    /// sync that commits meanwhile cannot make old rows look current. For a customer whose sync is older than 48 hours the dates
    /// are neither read nor sent. The day prefix of the stored text is a loose pre-filter, and the exact instant is read here with
    /// the shared date parser.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, StoredReturnWindows>> ReadStoredAsync(PlatformDbContext db, IQueryable<Guid> visibleIds,
        Guid? customerId, DateTimeOffset now, CancellationToken token)
    {
        var first = now.UtcDateTime.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var last = now.UtcDateTime.AddDays(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var oldest = now.ToUniversalTime().Subtract(Horizon);
        var latest = now.ToUniversalTime();
        var rows = await db.Database.SqlQuery<StoredWindow>($"""
            SELECT s.customer_id AS "CustomerId", s.id AS "RowId", s.partner_center_subscription_id AS "Id",
                c.licenses_last_sync_success_at AS "Sync",
                CASE WHEN c.licenses_last_sync_success_at >= {oldest} AND c.licenses_last_sync_success_at <= {latest}
                    THEN left(coalesce(nullif(btrim(s.friendly_name), ''), nullif(btrim(s.sku_part_number), ''), s.partner_center_subscription_id), 120) END AS "Name",
                CASE WHEN c.licenses_last_sync_success_at >= {oldest} AND c.licenses_last_sync_success_at <= {latest}
                    THEN jsonb_build_object('cancellationAllowedUntilDate', s.raw_payload->'cancellationAllowedUntilDate')::text END AS "Payload"
            FROM license_subscriptions s JOIN customers c ON c.id = s.customer_id
            WHERE (NOT {customerId.HasValue} OR s.customer_id = {customerId ?? Guid.Empty})
                AND c.status = 'active' AND c.licenses_sync_enabled AND 'licenses' = ANY(c.allowed_modules)
                AND c.licenses_last_sync_success_at IS NOT NULL AND s.last_seen_at = c.licenses_last_sync_success_at
                AND lower(btrim(s.status, E' \t\n\r')) = 'active'
                AND left(s.raw_payload->>'cancellationAllowedUntilDate', 10) BETWEEN {first} AND {last}
            """).Where(r => visibleIds.Contains(r.RowId)).ToListAsync(token);
        return rows.GroupBy(r => r.CustomerId).ToDictionary(g => g.Key, g => new StoredReturnWindows(g.First().Sync,
            g.Select(r => (r, Until: r.Payload == null ? null : SubscriptionDates.Read(r.Payload).CancellationAllowedUntilDate))
                // A fresh row without a readable deadline has no window. An old one was not read, so it stays as a possible one.
                .Where(x => x.r.Payload == null || x.Until != null)
                .Select(x => new ReturnWindowCandidate(x.r.Id, x.Until, x.r.Name)).ToArray()));
    }
}

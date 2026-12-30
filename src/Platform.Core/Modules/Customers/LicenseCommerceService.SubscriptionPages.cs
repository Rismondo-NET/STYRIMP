using System.Data;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;

namespace Platform.Core.Modules.Customers;

public sealed record SubscriptionFilter(Guid CustomerId, bool Admin, bool Partner, bool Azure, string Status,
    string Search, string Renewal, string Sort, bool Descending, DateOnly? Today);
public sealed record SubscriptionPosition(Guid Id, string Key, bool Missing);
public sealed record SubscriptionPage(LicenseSubscriptionSummaryItem[] Items, Dictionary<string, int> Counts, int Current, SubscriptionPosition? Next,
    ReturnWindowCheck? ReturnWindow, DateTimeOffset? SyncedAt);
public sealed record OwnedOffer(string? OfferId, string? SkuPartNumber, string? FriendlyName, long Quantity, int Count, bool IsAzurePlan);
public sealed record SubscriptionOwnership(OwnedOffer[] Items, int Total, bool HasAzurePlan);

public sealed partial class LicenseCommerceService
{
    private IQueryable<LicenseSubscription> Subscriptions(Guid customerId, bool azure) =>
        LicenseRequestPolicy.VisibleSubscriptions(dbContext.LicenseSubscriptions.AsNoTracking(), azure)
            .Where(s => s.CustomerId == customerId);

    public async Task<LicenseSubscriptionSummaryItem[]> LookupSubscriptionsAsync(Guid customerId, bool azure, string[] ids, bool staff, CancellationToken token) =>
        await SubscriptionSummariesAsync(customerId, await Subscriptions(customerId, azure)
            .Where(s => ids.Contains(s.PartnerCenterSubscriptionId)).ToArrayAsync(token), token, staff);

    public async Task<SubscriptionOwnership> SubscriptionOwnershipAsync(Guid customerId, bool azure, CancellationToken token)
    {
        // Keep the title fallback for older offers without a product:variant pair.
        var items = await Subscriptions(customerId, azure)
            .Where(s => !new[] { "deleted", "not_returned" }.Contains((s.Status ?? "").Trim().ToLower()))
            .GroupBy(s => new { s.OfferId, s.SkuPartNumber, s.FriendlyName, s.IsAzurePlan })
            .Select(g => new OwnedOffer(g.Key.OfferId, g.Key.SkuPartNumber, g.Key.FriendlyName,
                g.Sum(s => (long)(s.Quantity ?? 0)), g.Count(), g.Key.IsAzurePlan)).ToArrayAsync(token);
        return new(items, items.Sum(i => i.Count), items.Any(i => i.IsAzurePlan));
    }

    private sealed record DateFields(Guid Id, string Payload, DateTimeOffset? Stored, string? Term, bool? AutoRenew);
    private sealed record SubscriptionKey(Guid Id, string Category, string? Value);

    public async Task<SubscriptionPage> PageSubscriptionsAsync(SubscriptionFilter filter, SubscriptionPosition? after, CancellationToken token)
    {
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var visible = Subscriptions(filter.CustomerId, filter.Azure);
        var matches = visible;
        if (filter.Search.Length > 0)
            matches = matches.Where(s => ((s.FriendlyName ?? "") + " " + (s.SkuPartNumber ?? "") + " " + (s.OfferId ?? ""))
                .ToLower().Contains(filter.Search.ToLower()));
        var ids = matches.Select(s => s.Id);
        // Only date filters and date ordering need legacy payload dates. Read just those fields,
        // keeping the exact parsing, fallback and unlimited rules shared with CSV and Overview.
        var dateIds = new List<Guid>();
        var days = new List<string?>();
        // "Return window open" lists active subscriptions whose stored deadline lies ahead, most urgent first.
        // It lists nothing when the last complete sync is older than 48 hours, and says so.
        var window = filter.Renewal == ReturnWindows.Filter;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var synced = await dbContext.Customers.Where(c => c.Id == filter.CustomerId)
            .Select(c => c.LicensesLastSyncSuccessAt).SingleOrDefaultAsync(token);
        var check = window ? new ReturnWindowCheck(ReturnWindows.Fresh(synced, now), synced, now) : null;
        var sort = window && filter.Sort == "default" ? "renewal" : filter.Sort;
        // A stale sync lists nothing, so no date is read. Otherwise only the rows that the last sync saw count, as in Overview.
        if ((filter.Today != null || sort == "renewal") && !(window && !check!.Fresh))
        {
            var fields = dbContext.Database.SqlQuery<DateFields>($"""
                SELECT id AS "Id", commitment_end_at AS "Stored", term_duration AS "Term", auto_renew_enabled AS "AutoRenew",
                    jsonb_build_object('commitmentEndDate', raw_payload->'commitmentEndDate',
                        'commitmentEndDateTime', raw_payload->'commitmentEndDateTime',
                        'cancellationAllowedUntilDate', raw_payload->'cancellationAllowedUntilDate')::text AS "Payload"
                FROM license_subscriptions WHERE customer_id = {filter.CustomerId}
                    AND ({filter.Today == null} OR ((NOT is_azure_plan OR {window}) AND lower(btrim(status, E' \t\n\r')) = 'active'))
                    AND (NOT {window} OR last_seen_at = {synced}::timestamptz)
                """).Where(r => ids.Contains(r.Id));
            await foreach (var row in fields.AsAsyncEnumerable().WithCancellation(token))
            {
                var dates = SubscriptionDates.Read(row.Payload, row.Stored);
                if (window)
                {
                    if (!ReturnWindows.IsOpen(dates.CancellationAllowedUntilDate, now)) continue;
                }
                else if (filter.Today is { } today && !dates.Matches(filter.Renewal, row.AutoRenew, row.Term, today)) continue;
                dateIds.Add(row.Id);
                // Windows are ordered by their deadline to the tick, which the page mark must keep. Other lists by the day the term ends.
                days.Add(window ? dates.CancellationAllowedUntilDate!.Value.UtcDateTime.ToString("yyyyMMddHHmmssfffffff", System.Globalization.CultureInfo.InvariantCulture)
                    : dates.TermEnd?.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        // Keep counts independent of the order and date join, including for an empty page.
        if (filter.Today != null) matches = matches.Where(s => dateIds.Contains(s.Id));
        var groups = await matches.GroupBy(s => (s.Status ?? "").Trim().ToLower())
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(token);
        var counts = new Dictionary<string, int> { ["all"] = groups.Sum(g => g.Count) };
        foreach (var key in new[] { "active", "suspended", "deleted" })
            counts[key] = groups.Where(g => g.Key == key || (key == "deleted" && g.Key == "not_returned")).Sum(g => g.Count);
        var current = filter.Search == "" && filter.Today == null ? counts["all"] - counts["deleted"]
            : await visible.CountAsync(s => !new[] { "deleted", "not_returned" }.Contains((s.Status ?? "").Trim().ToLower()), token);
        if (counts[filter.Status] == 0)
        {
            await tx.CommitAsync(token);
            return new([], counts, current, null, check, synced);
        }

        // The order uses the first 200 characters, so that a page mark stays short. Equal values follow the ID.
        var index = dbContext.Database.SqlQuery<SubscriptionKey>($"""
            SELECT s.id AS "Id", CASE WHEN state = 'not_returned' THEN 'deleted' ELSE state END AS "Category",
                left(CASE {sort}
                  WHEN 'name' THEN lower(coalesce(nullif(btrim(friendly_name),''), nullif(btrim(sku_part_number),''), partner_center_subscription_id))
                  WHEN 'quantity' THEN lpad((quantity::bigint + 2147483648)::text,10,'0')
                  WHEN 'renewal' THEN d.day
                  WHEN 'status' THEN CASE state WHEN 'not_returned' THEN 'no longer listed' ELSE coalesce(nullif(state,''),'unknown') END
                  WHEN 'request' THEN CASE WHEN is_azure_plan THEN 'open azure' WHEN state = 'active' THEN 'request change'
                      WHEN state = 'suspended' THEN 'request reactivation' END
                  WHEN 'billing' THEN lower(nullif(trim(billing_cycle),''))
                  WHEN 'term' THEN lower(nullif(trim(term_duration),''))
                  WHEN 'sku' THEN lower(nullif(trim(sku_part_number),''))
                  WHEN 'offer' THEN lower(nullif(trim(offer_id),''))
                  WHEN 'id' THEN lower(partner_center_subscription_id)
                  WHEN 'seen' THEN to_char(last_seen_at AT TIME ZONE 'UTC','YYYYMMDDHH24MISSUS')
                  ELSE (CASE WHEN state ~ '^(deleted|not_returned|expired|cancelled|canceled|ended|historical)($|[_ -])' THEN '2'
                      WHEN state = 'suspended' THEN '1' ELSE '0' END) ||
                      lpad((2147483647::bigint - coalesce(quantity,0))::text,10,'0') || lower(btrim(coalesce(friendly_name,'')))
                END, 200) AS "Value"
            FROM (SELECT *, lower(btrim(coalesce(status,''), E' \t\n\r')) AS state FROM license_subscriptions
                WHERE customer_id = {filter.CustomerId}) s
            LEFT JOIN unnest({dateIds.ToArray()}::uuid[], {days.ToArray()}::text[]) d(id,day) ON d.id = s.id
            WHERE {filter.Today == null} OR d.id IS NOT NULL
            """).Where(r => ids.Contains(r.Id));
        if (filter.Status != "all") index = index.Where(r => r.Category == filter.Status);
        if (after != null)
            index = after.Missing ? index.Where(r => r.Value == null && r.Id.CompareTo(after.Id) > 0)
                : index.Where(r => r.Value == null || (filter.Descending ? r.Value.CompareTo(after.Key) < 0 : r.Value.CompareTo(after.Key) > 0)
                    || (r.Value == after.Key && r.Id.CompareTo(after.Id) > 0));
        var order = index.OrderBy(r => r.Value == null);
        var keys = await (filter.Descending ? order.ThenByDescending(r => r.Value) : order.ThenBy(r => r.Value))
            .ThenBy(r => r.Id).Take(PageSize + 1).ToListAsync(token);
        var pageIds = keys.Take(PageSize).Select(k => k.Id).ToArray();
        var rows = await visible.Where(s => pageIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, token);
        var items = await SubscriptionSummariesAsync(filter.CustomerId, pageIds.Select(id => rows[id]), token,
            staff: filter.Admin && filter.Partner, planner: filter.Renewal is "30" or "60" or "90");
        await tx.CommitAsync(token);
        var last = keys.Count > PageSize ? keys[PageSize - 1] : null;
        return new(items, counts, current,
            last == null ? null : new(last.Id, last.Value ?? "", last.Value == null), check, synced);
    }
}

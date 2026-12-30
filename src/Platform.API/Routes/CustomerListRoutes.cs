using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static partial class CustomerListRoutes
{
    private const string Root = "/api/v1/admin/customers";
    private const int Size = 50;
    private sealed record Position(Guid Id, string? Key);

    internal static bool Valid(IQueryCollection query, params string[] keys) =>
        query.All(pair => keys.Contains(pair.Key) && pair.Value.Count == 1 && !pair.Value.ToString().Any(char.IsControl))
        && query["search"].ToString().Length <= 256 && query["tags"].ToString().Length <= 2048;

    public static void MapCustomerListRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        IResult Invalid() => jsonMessage(400, "Check the customer filters or reload the list and try again.");
        IResult Forbidden() => jsonMessage(403, "You do not have permission to view these customers.");
        MapExport(app, jsonMessage);

        app.MapGet(Root + "/{customerId:guid}/pending-access", async Task<IResult> (Guid customerId, HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal)) return Forbidden();
            if (http.Request.Query.Count != 0) return Invalid();
            var missingApp = !http.CustomerConfigured();
            var identities = await SignInAccounts.IdentitiesAsync(db, token);
            var row = await db.Customers.Where(c => c.Id == customerId).Select(c => new
            {
                c.Id, c.Name, signInUnavailable = missingApp && c.Status == "active" && c.PortalSignInEnabled,
                oldestPendingAt = identities.Where(i => i.CustomerId == c.Id && i.Status == IdentityState.Pending)
                    .Min(i => (DateTimeOffset?)i.RequestedAt)
            }).SingleOrDefaultAsync(token);
            return row == null ? jsonMessage(404, "This customer is unavailable. Choose another customer.") : Results.Ok(row);
        }).RequireAuthorization();

        app.MapGet(Root + "/overview", async Task<IResult> (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal)) return Forbidden();
            if (http.Request.Query.Count != 0) return Invalid();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            // The alert snapshot has names and order counts. Verify its exact membership and module scope using IDs only.
            var groups = await db.Customers.GroupBy(c => new
            {
                c.Status, Devices = c.AllowedModules.Contains("autopilot"),
                Licenses = c.AllowedModules.Contains("licenses") || c.AllowedModules.Contains("azure")
            }).Select(g => new { g.Key.Status, g.Key.Devices, g.Key.Licenses, Ids = g.Select(c => c.Id).ToArray() }).ToListAsync(token);
            var active = groups.Where(g => g.Status == "active").Sum(g => g.Ids.Length);
            var single = active == 1 ? await db.Customers.Where(c => c.Status == "active")
                .Select(c => new { c.Id, c.Name, c.Status }).SingleAsync(token) : null;
            var devices = Inventory(db, "", "", "", "", "customer", new([], []), false).Where(c => c.AllowedModules.Contains("autopilot"));
            var totals = await devices.Where(c => c.Status == "active").GroupBy(c => 1)
                .Select(g => new { Missing = g.Count(c => c.AutopilotPartnerCenterLastSyncedAt == null),
                    Registered = g.Sum(c => c.AutopilotPartnerCenterDeviceCount) }).SingleOrDefaultAsync(token);
            var failures = await devices.Where(c => c.DeviceFailed).OrderBy(c => c.Name).ThenBy(c => c.Id)
                .Select(c => new { c.Id, c.Name, c.Status, c.AutopilotPartnerCenterLastFailedAt }).ToListAsync(token);
            await tx.CommitAsync(token);
            return Results.Ok(new { groups, active, single, failures, registered = totals?.Missing == 0 ? totals.Registered : (int?)null });
        }).RequireAuthorization();

        app.MapGet(Root + "/page", async Task<IResult> (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            if (!actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal)) return Forbidden();
            var q = http.Request.Query;
            var search = q["search"].ToString().Trim();
            var status = q["status"].ToString();
            var ordering = q["ordering"].ToString();
            var sync = q["sync"].ToString();
            var module = q["module"].ToString();
            var sort = q["sort"].FirstOrDefault() ?? "customer";
            var direction = q["direction"].FirstOrDefault() ?? "asc";
            if (!Valid(q, "search", "status", "ordering", "sync", "module", "sort", "direction", "cursor", "tags", "untagged")
                || !TryTags(q, out var tags, out var untagged)
                || status is not ("" or "active" or "suspended")
                || ordering is not ("" or "approval_required" or "view_only" or "self_service")
                || sync is not ("" or "failed" or "off")
                || module is not ("" or "autopilot" or "licenses" or "azure" or "costs" or "azure-costs" or "invoices" or "prices" or "change-requests")
                || sort is not ("customer" or "tenant" or "status" or "access" or "ordering" or "devices" or "markup" or "azureMarkup" or "deviceSync" or "licenseSync")
                || direction is not ("asc" or "desc")) return Invalid();
            var scope = new { actor.UserId, search, status, ordering, sync, module, sort, direction, tags, untagged };
            Position? after = null;
            if (q.ContainsKey("cursor") && !PageCursor.TryRead("customers", scope, q["cursor"].ToString(), out after)) return Invalid();

            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var all = await db.Customers.GroupBy(c => c.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(token);
            var rows = Inventory(db, search, ordering, sync, module, sort, await SpellingsAsync(db, tags, search, token), untagged);
            var groups = await rows.GroupBy(c => c.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(token);
            var counts = all.ToDictionary(g => g.Key, g => groups.FirstOrDefault(x => x.Key == g.Key)?.Count ?? 0);
            counts[""] = groups.Sum(g => g.Count);
            if (status != "") rows = rows.Where(c => c.Status == status);
            var desc = direction == "desc";
            if (after != null)
                rows = after.Key == null
                    ? rows.Where(c => c.SortKey == null && c.Id.CompareTo(after.Id) > 0)
                    : rows.Where(c => c.SortKey == null || (desc ? c.SortKey.CompareTo(after.Key) < 0 : c.SortKey.CompareTo(after.Key) > 0)
                        || c.SortKey == after.Key && c.Id.CompareTo(after.Id) > 0);
            var ordered = rows.OrderBy(c => c.SortKey == null);
            var items = await (desc ? ordered.ThenByDescending(c => c.SortKey) : ordered.ThenBy(c => c.SortKey))
                .ThenBy(c => c.Id).Take(Size + 1).ToListAsync(token);
            await tx.CommitAsync(token);
            var last = items.Count > Size ? items[Size - 1] : null;
            return Results.Ok(new { items = items.Take(Size), total = counts.GetValueOrDefault(status), counts,
                customerCount = all.Sum(g => g.Count), nextCursor = PageCursor.Write("customers", scope,
                    last == null ? null : new Position(last.Id, last.SortKey)) });
        }).RequireAuthorization();
    }

    private const int MaxFilterTags = 10;

    /// <summary>`tags` is a JSON list of up to 10 tags, `untagged` is "true". Both are optional.</summary>
    internal static bool TryTags(IQueryCollection q, out string[] tags, out bool untagged)
    {
        tags = [];
        untagged = false;
        var flag = q["untagged"].ToString();
        if (flag is not ("" or "true")) return false;
        untagged = flag == "true";
        var text = q["tags"].ToString();
        if (text == "") return true;
        try
        {
            var list = JsonSerializer.Deserialize<string[]>(text);
            if (list is not { Length: > 0 and <= MaxFilterTags }) return false;
            var found = new List<string>();
            foreach (var item in list)
            {
                if (CustomerTags.Normalize(item, out var tag) != null) return false;
                found.Add(tag);
            }
            tags = [.. found.Distinct(CustomerTags.Comparer).Order(StringComparer.Ordinal)];
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Stored spellings: those of the chosen tags, and those that contain the search text.</summary>
    private sealed record TagMatches(string[] Chosen, string[] Found);

    /// <summary>Whether tags match is decided here only. The database lowers some letters differently.</summary>
    private static async Task<TagMatches> SpellingsAsync(PlatformDbContext db, string[] tags, string search, CancellationToken token)
    {
        if (tags.Length == 0 && search == "") return new([], []);
        var stored = await CustomerTagRoutes.InUseAsync(db, token);
        var chosen = stored.Where(tag => tags.Contains(tag, CustomerTags.Comparer)).ToArray();
        // An empty list means no filter. No tag is empty, so [""] matches no customer.
        return new(tags.Length > 0 && chosen.Length == 0 ? [""] : chosen,
            search == "" ? [] : stored.Where(tag => tag.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    private sealed record Row(Guid Id, string Name, string TenantId, string Status, string[] AllowedModules,
        bool AutopilotPartnerCenterSyncEnabled, int AutopilotPartnerCenterDeviceCount,
        DateTimeOffset? AutopilotPartnerCenterLastSyncedAt, DateTimeOffset? AutopilotPartnerCenterLastFailedAt,
        bool LicensesSyncEnabled, DateTimeOffset? LicensesLastSyncSuccessAt, string? LicensesLastSyncStatus,
        string LicensesCommerceMode, decimal? MarkupPercent, decimal? EffectiveMarkup, decimal? EffectiveAzureMarkup,
        string[] Tags, [property: JsonIgnore] string? SortKey, [property: JsonIgnore] bool DeviceFailed);

    // Empty device inventories still have successful audits. Compare at the millisecond precision of Date.parse.
    // The cursor uses fixed-width UTC timestamps and shifted hundredths for signed numeric(6,2) markups.
    // Partner administrators only. A tag filter matches any of its tags, and "untagged" adds customers without tags.
    private static IQueryable<Row> Inventory(PlatformDbContext db, string search, string ordering, string sync, string module, string sort,
        TagMatches tags, bool untagged) =>
        db.Database.SqlQuery<Row>($"""
            WITH devices AS (
                SELECT customer_id, count(*)::int AS devices, max(synced_at) AS synced
                FROM autopilot_partner_center_devices GROUP BY customer_id
            ), attempts AS (
                SELECT customer_id, max(created_at) FILTER (WHERE action = 'autopilot.partner_center_sync.completed') AS completed,
                       max(created_at) FILTER (WHERE action = 'autopilot.partner_center_sync.failed') AS failed
                FROM audit_events WHERE action = 'autopilot.partner_center_sync.failed'
                    OR (action = 'autopilot.partner_center_sync.completed' AND result = 'success')
                GROUP BY customer_id
            ), inventory AS (
                SELECT c.*, coalesce(d.devices, 0) AS devices, greatest(d.synced, a.completed) AS synced, a.failed,
                    coalesce(c.billing_markup_percent, b.markup_percent) AS markup,
                    coalesce(c.azure_markup_percent, b.azure_markup_percent, c.billing_markup_percent, b.markup_percent) AS azure_markup,
                    ARRAY(SELECT lower(m) FROM unnest(c.allowed_modules) m) AS modules
                FROM customers c CROSS JOIN billing_settings b
                LEFT JOIN devices d ON d.customer_id = c.id LEFT JOIN attempts a ON a.customer_id = c.id
                WHERE ({ordering} = '' OR c.licenses_commerce_mode = {ordering})
                    AND ({search} = '' OR strpos(lower(c.name), lower({search})) > 0 OR strpos(lower(c.tenant_id), lower({search})) > 0
                        OR c.tags && {tags.Found})
                    AND ((cardinality({tags.Chosen}) = 0 AND NOT {untagged}) OR ({untagged} AND cardinality(c.tags) = 0)
                        OR c.tags && {tags.Chosen})
            ), states AS (
                SELECT *, (failed IS NOT NULL AND (synced IS NULL OR date_trunc('milliseconds', failed) > date_trunc('milliseconds', synced))) AS device_failed
                FROM inventory
            )
            SELECT device_failed AS "DeviceFailed", id AS "Id", name AS "Name", tenant_id AS "TenantId", status AS "Status", allowed_modules AS "AllowedModules",
                autopilot_partner_center_sync_enabled AS "AutopilotPartnerCenterSyncEnabled", devices AS "AutopilotPartnerCenterDeviceCount",
                synced AS "AutopilotPartnerCenterLastSyncedAt", failed AS "AutopilotPartnerCenterLastFailedAt",
                licenses_sync_enabled AS "LicensesSyncEnabled", licenses_last_sync_success_at AS "LicensesLastSyncSuccessAt",
                licenses_last_sync_status AS "LicensesLastSyncStatus", licenses_commerce_mode AS "LicensesCommerceMode",
                billing_markup_percent AS "MarkupPercent", markup AS "EffectiveMarkup", azure_markup AS "EffectiveAzureMarkup",
                tags AS "Tags",
                CASE {sort}
                    WHEN 'tenant' THEN lower(tenant_id)
                    WHEN 'status' THEN status
                    WHEN 'ordering' THEN licenses_commerce_mode
                    WHEN 'access' THEN coalesce(nullif(concat_ws(', ',
                        CASE WHEN 'autopilot' = ANY(modules) THEN 'devices' END,
                        CASE WHEN 'licenses' = ANY(modules) THEN 'licenses' END,
                        CASE WHEN 'azure' = ANY(modules) THEN 'azure' END,
                        CASE WHEN 'costs' = ANY(modules) THEN 'license billing' END,
                        CASE WHEN 'invoices' = ANY(modules) THEN 'invoices' END,
                        CASE WHEN 'azure-costs' = ANY(modules) THEN 'azure billing' END,
                        CASE WHEN 'prices' = ANY(modules) THEN 'store prices' END,
                        CASE WHEN 'change-requests' = ANY(modules) THEN 'change requests' END), ''), 'none')
                    WHEN 'devices' THEN lpad(devices::text, 10, '0')
                    WHEN 'markup' THEN lpad(((markup * 100)::int + 1000000)::text, 7, '0')
                    WHEN 'azureMarkup' THEN lpad(((azure_markup * 100)::int + 1000000)::text, 7, '0')
                    WHEN 'deviceSync' THEN to_char(synced AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISSUS')
                    WHEN 'licenseSync' THEN to_char(licenses_last_sync_success_at AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISSUS')
                    ELSE lower(name)
                END AS "SortKey"
            FROM states
            WHERE ({module} = '' OR {module} = ANY(modules)) AND (
                {sync} = '' OR ({sync} = 'off' AND (NOT autopilot_partner_center_sync_enabled OR NOT licenses_sync_enabled))
                OR ({sync} = 'failed' AND (
                    device_failed
                    OR lower(btrim(licenses_last_sync_status, U&' \0009\000a\000b\000c\000d\00a0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200a\2028\2029\202f\205f\3000\feff')) IN ('failed', 'error'))))
            """);
}

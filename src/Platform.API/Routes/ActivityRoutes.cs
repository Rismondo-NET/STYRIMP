using Platform.API.Services;
using Platform.Core.Services;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

public static class ActivityRoutes
{
    private static readonly string[] CustomerActions = ActionsFor(ActivityAudience.Customer);
    private static readonly string[] AdminActions = ActionsFor(ActivityAudience.Administrator);
    private static readonly string[] RequestActions = CustomerActions.Where(a => a.StartsWith("licenses.commerce_action.")).ToArray();
    private static readonly string[] DeviceActions = ActivityActions.All.Where(p => p.Value.Area == "devices").Select(p => p.Key).ToArray();
    private static readonly string[] KnownActions = ActivityActions.All.Keys.ToArray();
    private static readonly string[] ResultsFilter = ["success", "failure", "partial", "prepared", "skipped", "requested", "unknown"];

    public static IEndpointRouteBuilder MapActivityRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/customers/{customerId:guid}/activity", (Guid customerId, HttpContext context,
            PlatformDbContext db, CancellationToken token) =>
            ReadAsync(context, db, customerId, ActivityAudience.Customer, token))
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().OpenToDeviceOperators();

        app.MapGet("/api/v1/admin/activity", (HttpContext context, PlatformDbContext db, CancellationToken token) =>
        {
            var roles = context.GetRequiredResolvedRequestContext().Roles;
            if (!HasPartnerRole(roles))
            {
                return Task.FromResult(JsonError(403, "PARTNER_REQUIRED", "You do not have access to the partner console."));
            }

            var audience = roles.Contains("Partner.Admin", StringComparer.Ordinal)
                ? ActivityAudience.Administrator : ActivityAudience.Partner;
            return ReadAsync(context, db, null, audience, token);
        }).RequireAuthorization().OpenToDeviceOperators();

        return app;
    }

    /// <summary>What anyone but an exact partner administrator may read, API credentials included.</summary>
    internal static IQueryable<AuditEvent> WithoutAdministratorActions(IQueryable<AuditEvent> events) =>
        events.Where(e => !AdminActions.Contains(e.Action) &&
            !e.Action.StartsWith("client_secret.") && e.TargetType != "client_secret");

    private static async Task<IResult> ReadAsync(HttpContext context, PlatformDbContext db, Guid? customerId,
        ActivityAudience audience, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        var portal = audience == ActivityAudience.Customer;
        var viewer = context.GetRequiredResolvedRequestContext();
        if (portal && !HasPartnerRole(viewer.Roles) &&
            (viewer.CustomerId != customerId || !CustomerRoles.IsKnown(viewer.Roles)))
            return JsonError(403, "CUSTOMER_ACCESS_REQUIRED", "You do not have access to this customer.");

        var query = context.Request.Query;
        if (query.Any(p => p.Value.Count != 1 || string.IsNullOrWhiteSpace(p.Value) ||
            p.Key is not ("area" or "result" or "actor" or "search" or "from" or "to" or "limit" or "cursor" or "customerId")))
            return Invalid("Check the activity filters and enter one value for each.");

        if (query.TryGetValue("customerId", out var value))
        {
            if (portal || !Guid.TryParseExact(value, "D", out var filterId))
                return Invalid("Choose a valid customer in the partner console.");
            customerId = filterId;
        }
        if (customerId == Guid.Empty) return Invalid("Choose a valid customer.");

        var limit = 50;
        if (query.TryGetValue("limit", out value) &&
            (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100))
            return Invalid("Choose a page size between 1 and 100.");

        var events = db.AuditEvents.AsNoTracking();
        if (customerId.HasValue)
            events = events.Where(e => e.CustomerId == customerId);
        var azureOnly = portal && viewer.CanOpen("azure") && !viewer.CanOpen("licenses");
        if (portal)
        {
            // Everyone reads only the history of the areas they can open.
            var visible = CustomerActions.Where(action => ActivityActions.All[action].Area switch
            {
                "billing" => action.StartsWith("quotation.", StringComparison.Ordinal) && viewer.CanOpen("prices")
                    && (!viewer.IsPartnerUser || viewer.Roles.Contains("Partner.Admin", StringComparer.Ordinal)),
                "devices" => viewer.CanOpen("autopilot"),
                "licenses" => viewer.CanOpen("licenses"),
                "users" => (HasPartnerRole(viewer.Roles) && !viewer.IsDeviceOperatorOnly) || CustomerRoles.CanSeeUsers(viewer.Roles),
                _ => false
            }).ToArray();
            var azure = LicenseRequestPolicy.AzureRequests(db.LicenseCommerceActions);
            // A deleted request has no row left. Its created and deleted events still say what it was.
            var recorded = LicenseRequestPolicy.AzureRequestEvents(db.AuditEvents);
            var azureEvents = events.Where(e => RequestActions.Contains(e.Action) &&
                (azure.Any(a => a.Id == e.TargetId && a.CustomerId == e.CustomerId) ||
                 recorded.Any(r => r.TargetId == e.TargetId && r.CustomerId == e.CustomerId)));
            events = events.Where(e => visible.Contains(e.Action) &&
                (!e.Action.StartsWith("quotation.") || db.Quotations.Any(q =>
                    q.CustomerId == e.CustomerId && q.Id == e.TargetId && q.Status != "draft")));
            if (azureOnly) events = events.Concat(azureEvents);
            else if (!viewer.CanOpen("azure")) events = events.Where(e => !azureEvents.Any(a => a.Id == e.Id));
        }
        if (audience == ActivityAudience.Partner)
            events = events.Where(e => !e.Action.StartsWith("quotation."));
        if (viewer.IsDeviceOperatorOnly)
            events = events.Where(e => DeviceActions.Contains(e.Action));
        if (audience != ActivityAudience.Administrator)
            events = WithoutAdministratorActions(events);

        if (query.TryGetValue("area", out value))
        {
            var area = value.ToString();
            var actions = ActivityActions.All.Where(p => p.Value.Area == area).Select(p => p.Key).ToArray();
            if (area == "other") events = events.Where(e => !KnownActions.Contains(e.Action));
            else if (actions.Length == 0) return Invalid("Choose an activity area from the list.");
            else events = events.Where(e => actions.Contains(e.Action));
        }

        if (!TryDate(query["from"], out var from) || !TryDate(query["to"], out var to) || from >= to)
            return Invalid("Use UTC dates and make sure the end is after the start.");
        if (from.HasValue) events = events.Where(e => e.CreatedAt >= from);
        if (to.HasValue) events = events.Where(e => e.CreatedAt < to);
        if (query.TryGetValue("cursor", out value))
        {
            if (!TryCursor(value.ToString(), out var time, out var id))
                return Invalid("This page reference is invalid. Reload activity and try again.");
            events = events.Where(e => EF.Functions.LessThan(ValueTuple.Create(e.CreatedAt, e.Id), ValueTuple.Create(time, id)));
        }

        var matches = events.Select(e => new
        {
            e.Id, e.CreatedAt, e.Action, e.CustomerId, e.UserId, e.TargetId,
            CouldNotComplete = e.Action == "licenses.commerce_action.rejected" && e.Detail != null &&
                EF.Functions.JsonContains(e.Detail, """{"couldNotComplete":true}"""),
            // Only fixed step labels can appear in Activity or its target search.
            Review = e.Action == "customer.end_service.confirmed" || e.Action == "customer.end_service.undone"
                ? e.TargetType == "subscriptions" ? "Subscriptions and auto-renewal" :
                  e.TargetType == "azure" ? "Azure commitments" :
                  e.TargetType == "gdap" ? "Delegated admin relationships (GDAP)" :
                  e.TargetType == "reseller" ? "Reseller relationship" :
                  e.TargetType == "consent" ? "Customer Portal app and consent" :
                  e.TargetType == "guests" ? "Former guest accounts" : null
                : null,
            Result = e.Action == "licenses.sync.skipped" ? "skipped" :
                e.Result == "failure" || e.Result == "failed" ? "failure" :
                e.Result == "success" || e.Result == "partial" || e.Result == "prepared" || e.Result == "requested" ? e.Result : "unknown"
        });
        if (query.TryGetValue("result", out value))
        {
            var result = value.ToString();
            if (!ResultsFilter.Contains(result)) return Invalid("Choose a result from the list.");
            matches = matches.Where(e => e.Result == result);
        }

        // Without an actor filter, look up users only for the page we will return.
        var actor = query["actor"].ToString().Trim().ToLowerInvariant();
        if (actor.Length > 100 || actor.Any(char.IsControl)) return Invalid("Enter an actor name of up to 100 characters.");
        var search = query["search"].ToString().Trim().ToLowerInvariant();
        if (search.Length > 100 || search.Any(char.IsControl)) return Invalid("Enter up to 100 characters to search activity.");
        if (actor.Length == 0 && search.Length == 0)
            matches = matches.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(limit + 1);

        // Search the same label the reader sees, never a hidden partner name.
        var rows = from e in matches
                   join u in db.Users on e.UserId equals u.Id into actors
                   from user in actors.DefaultIfEmpty()
                   select new
                   {
                       e.Id, e.CreatedAt, e.Action, e.CustomerId, e.TargetId, e.Result, e.CouldNotComplete, e.Review,
                       Actor = e.UserId == null ? "System" :
                           e.UserId == Guid.Empty ? "Unknown user" :
                           portal && (user == null || user.CustomerId != customerId || user.HomeTenantId != viewer.HomeTenantId)
                               ? "Your partner" :
                           user == null || string.IsNullOrWhiteSpace(user.DisplayName) ? "Unknown user" : user.DisplayName
                   };
        if (actor.Length != 0)
            rows = rows.Where(row => row.Actor.ToLower().Contains(actor));

        // A target ID alone never authorizes reading its data. Apply the same area limit to the join and the search.
        var requests = RequestTargets(db);
        if (azureOnly) requests = requests.Where(r => r.Azure);
        else if (portal && !viewer.CanOpen("azure")) requests = requests.Where(r => !r.Azure);
        // Names of added and removed tags are for partner administrators only.
        var administrator = audience == ActivityAudience.Administrator;
        var tagChanges = TagChanges(db).Where(t => administrator);
        var visibleRows = from row in rows
            join target in requests on new
            {
                row.CustomerId,
                Id = RequestActions.Contains(row.Action) ? row.TargetId : null
            } equals new { CustomerId = (Guid?)target.CustomerId, Id = (Guid?)target.Id } into targets
            from request in targets.DefaultIfEmpty()
            join change in tagChanges on row.Id equals change.Id into changes
            from tagChange in changes.DefaultIfEmpty()
            let targetUser = row.Action == "user.role.changed" || row.Action == "guest.suspended" ||
                row.Action == "guest.reinstated" ? db.Users
                .Where(u => u.Id == row.TargetId && u.CustomerId == row.CustomerId && u.CustomerId != null
                    && (!portal || u.HomeTenantId == viewer.HomeTenantId))
                .Select(u => u.DisplayName).FirstOrDefault() : null
            let quotation = row.Action.StartsWith("quotation.") ? db.Quotations
                .Where(q => q.Id == row.TargetId && q.CustomerId == row.CustomerId && (!portal || q.Status != "draft"))
                .Select(q => "Q-" + (q.Number < 100000 ? q.Number.ToString().PadLeft(6, '0') : q.Number.ToString()) + " v" + q.Version.ToString())
                .FirstOrDefault() : null
            let count = row.Action.StartsWith("autopilot.") ? db.AutopilotBatches
                .Where(b => b.Id == row.TargetId && b.CustomerId == row.CustomerId)
                .Select(b => (int?)b.Total).FirstOrDefault() : null
            select new
            {
                row.Id, row.CreatedAt, row.Action, row.Actor, row.Result, row.CustomerId, row.CouldNotComplete,
                CustomerName = portal ? null : db.Customers.Where(c => c.Id == row.CustomerId).Select(c => c.Name).FirstOrDefault(),
                RequestId = request.Live == true ? row.TargetId : null,
                Target = row.Review ?? request.Label ?? tagChange.Label ?? targetUser ?? quotation ?? (count == null ? null : count == 1 ? "1 device" : count.ToString() + " devices")
            };
        if (search.Length != 0)
            visibleRows = visibleRows.Where(row => row.Actor.ToLower().Contains(search) ||
                row.Target != null && row.Target.ToLower().Contains(search));

        var page = await visibleRows.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Take(limit + 1).ToListAsync(token);
        var items = page.Take(limit).Select(row =>
        {
            var action = ActivityActions.All.GetValueOrDefault(row.Action, ActivityActions.Unknown);
            var message = !row.CouldNotComplete ? action.Message :
                portal ? ActivityActions.CouldNotComplete : ActivityActions.CouldNotCompleteForStaff;
            return new ActivityItem(row.Id, row.CreatedAt, row.Actor, action.Area, message, row.Result!,
                row.Target, action.Destination, portal || row.CustomerId == Guid.Empty ? null : row.CustomerId, row.CustomerName, row.RequestId);
        }).ToArray();
        var nextCursor = page.Count > limit ? $"{items[^1].CreatedAt.UtcTicks:D19}-{items[^1].Id:N}" : null;
        return Results.Ok(new { items, nextCursor });
    }

    private sealed record TagChange(Guid Id, string? Label);

    private static IQueryable<TagChange> TagChanges(PlatformDbContext db) => db.Database.SqlQuery<TagChange>($"""
        SELECT id AS "Id", nullif(concat_ws(' · ',
            'Added: ' || (SELECT string_agg(tag, ', ' ORDER BY n) FROM jsonb_array_elements_text(
                CASE WHEN jsonb_typeof(detail->'added') = 'array' THEN detail->'added' ELSE '[]'::jsonb END) WITH ORDINALITY AS list(tag, n)),
            'Removed: ' || (SELECT string_agg(tag, ', ' ORDER BY n) FROM jsonb_array_elements_text(
                CASE WHEN jsonb_typeof(detail->'removed') = 'array' THEN detail->'removed' ELSE '[]'::jsonb END) WITH ORDINALITY AS list(tag, n))), '') AS "Label"
        FROM audit_events WHERE action = 'customer.tags.changed'
        """);

    private sealed record RequestTarget(Guid CustomerId, Guid Id, bool Live, bool Azure, string Label);

    // Keep the projection in PostgreSQL so search and paging see exactly the display text.
    // After physical deletion only the local, allow-listed fields of the deletion snapshot survive.
    private static IQueryable<RequestTarget> RequestTargets(PlatformDbContext db) => db.Database.SqlQuery<RequestTarget>($"""
        SELECT r.customer_id AS "CustomerId", r.id AS "Id", r.live AS "Live",
            (r.kind IN ('azure_plan_create', 'azure_subscription_create') OR
                (r.kind IN ('suspend','reactivate','cancel') AND r.azure)) AS "Azure",
            concat_ws(' · ', CASE r.kind
                WHEN 'buy' THEN 'New licenses' WHEN 'change_quantity' THEN 'Seat change'
                WHEN 'suspend' THEN 'Subscription suspension' WHEN 'reactivate' THEN 'Subscription reactivation'
                WHEN 'cancel' THEN 'Subscription cancellation' WHEN 'azure_plan_create' THEN 'New Azure plan'
                WHEN 'azure_subscription_create' THEN 'New Azure subscription' END,
                left(coalesce(nullif(r.azure_name, ''), nullif(r.product, ''), nullif(s.friendly_name, ''),
                    r.sku, r.offer, r.subscription), 256),
                CASE WHEN r.quantity ~ '^[0-9]+$' THEN r.quantity || ' seats'
                     WHEN r.delta ~ '^-?[0-9]+$' THEN (CASE WHEN r.delta LIKE '-%' THEN '' ELSE '+' END) || r.delta || ' seats' END,
                CASE WHEN r.renewal IS NOT NULL THEN 'At renewal ' || r.renewal END)
                AS "Label"
        FROM (
            SELECT customer_id, id, true AS live, action_type AS kind,
                coalesce(metadata->'azureSubscription' = 'true'::jsonb, false) AS azure, target_azure_subscription_name AS azure_name,
                CASE WHEN jsonb_typeof(metadata->'productTitle') = 'string' THEN metadata->>'productTitle' END AS product, target_sku_id AS sku, target_offer_id AS offer,
                partner_center_subscription_id AS subscription, requested_quantity::text AS quantity, requested_seat_delta::text AS delta,
                to_char(renewal_date, 'DD.MM.YYYY') AS renewal
            FROM license_commerce_actions
            UNION ALL
            SELECT customer_id, target_id, false, detail->>'ActionType',
                coalesce(detail->'metadata'->'AzureSubscription' = 'true'::jsonb, false),
                CASE WHEN jsonb_typeof(detail->'TargetAzureSubscriptionName') = 'string' THEN detail->>'TargetAzureSubscriptionName' END,
                CASE WHEN jsonb_typeof(detail->'metadata'->'ProductTitle') = 'string' THEN detail->'metadata'->>'ProductTitle' END,
                CASE WHEN jsonb_typeof(detail->'TargetSkuId') = 'string' THEN detail->>'TargetSkuId' END,
                CASE WHEN jsonb_typeof(detail->'TargetOfferId') = 'string' THEN detail->>'TargetOfferId' END,
                CASE WHEN jsonb_typeof(detail->'PartnerCenterSubscriptionId') = 'string' THEN detail->>'PartnerCenterSubscriptionId' END,
                detail->>'RequestedQuantity', detail->>'RequestedSeatDelta',
                CASE WHEN detail->>'RenewalDate' ~ '^[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]$' THEN
                    substr(detail->>'RenewalDate', 9, 2) || '.' || substr(detail->>'RenewalDate', 6, 2) || '.' || left(detail->>'RenewalDate', 4) END
            FROM audit_events
            WHERE action = 'licenses.commerce_action.deleted' AND target_type = 'license_commerce_action'
                AND customer_id IS NOT NULL AND target_id IS NOT NULL
        ) r
        LEFT JOIN license_subscriptions s ON s.customer_id = r.customer_id AND s.partner_center_subscription_id = r.subscription
            AND NOT r.azure AND r.kind NOT IN ('azure_plan_create','azure_subscription_create')
        WHERE r.kind IN ('buy','change_quantity','suspend','reactivate','cancel','azure_plan_create','azure_subscription_create')
        """);

    private static bool TryDate(string? value, out DateTimeOffset? date)
    {
        date = null;
        if (value is null) return true;
        if (!DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        date = parsed;
        return true;
    }

    private static bool TryCursor(string value, out DateTimeOffset time, out Guid id)
    {
        time = default;
        id = default;
        if (value.Length != 52 || value[19] != '-' ||
            !long.TryParse(value.AsSpan(0, 19), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks <= 0 || ticks > DateTimeOffset.MaxValue.Ticks || ticks % 10 != 0 ||
            !Guid.TryParseExact(value.AsSpan(20), "N", out id) || id == Guid.Empty) return false;
        time = new DateTimeOffset(ticks, TimeSpan.Zero);
        return true;
    }

    private static string[] ActionsFor(ActivityAudience audience) =>
        ActivityActions.All.Where(p => p.Value.Audience == audience).Select(p => p.Key).ToArray();

    private static bool HasPartnerRole(IEnumerable<string> roles) =>
        roles.Contains("Partner.Admin", StringComparer.OrdinalIgnoreCase)
        || roles.Contains("Partner.DeviceOperator", StringComparer.OrdinalIgnoreCase);

    private static IResult Invalid(string message) => JsonError(400, "INVALID_ACTIVITY_FILTER", message);
    private static IResult JsonError(int status, string code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private sealed record ActivityItem(Guid Id, DateTimeOffset CreatedAt, string Actor, string Area,
        string Message, string Result, string? Target, string? Destination,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CustomerId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CustomerName,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RequestId);
}

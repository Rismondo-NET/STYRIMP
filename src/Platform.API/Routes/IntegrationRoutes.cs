using Platform.Core.Services;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.API.Services.Billing;
using Platform.API.Services.Certificates;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.API.Routes;

internal static class IntegrationActions
{
    internal const string Devices = "devices:read", Subscriptions = "subscriptions:read", Requests = "requests:read",
        Billing = "billing:read", Activity = "activity:read", Platform = "platform:read";
    internal static readonly string[] Customer = ["customers:read", Devices, Subscriptions, Requests, Billing, Activity];
    internal static readonly string[] All = [.. Customer, Platform];
}

public static class IntegrationRoutes
{
    public static void MapIntegrationRoutes(this IEndpointRouteBuilder app)
    {
        // The console can list credentials without contacting the HTTPS listener.
        app.MapGet("/api/v1/admin/certificate/credentials", async (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage API credentials.");
            var rows = await db.CertificateCredentials.AsNoTracking().OrderByDescending(c => c.CreatedAt).ToListAsync(token);
            return Results.Ok(rows.Select(CertificateRoutes.Public));
        }).RequireAuthorization();

        var api = app.MapGroup("/api/v1/integration")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = CertificateAuthentication.Method })
            .SkipResolvedRequestContext();
        api.MapGet("", (HttpContext http) =>
        {
            if (http.Request.Query.Count != 0) return InvalidQuery();
            var row = CertificateAuthentication.Current(http);
            return Results.Ok(new { row.Name, expiresAt = CertificateRoutes.Expiry(row), row.Actions,
                customerIds = row.Actions.Any(IntegrationActions.Customer.Contains) ? row.CustomerIds : Array.Empty<Guid>() });
        }).WithMetadata(new CertificateAccess(false, IntegrationActions.All));

        api.MapGet("/platform", (HttpContext http, IConfiguration config, UpdateExchange updates) =>
            http.Request.Query.Count != 0 ? InvalidQuery() :
                Results.Ok(new { installedVersion = config["STYRIMP_VERSION"], availableVersion = updates.AnnouncedVersion() }))
            .WithMetadata(new CertificateAccess(false, [IntegrationActions.Platform]));

        api.MapGet("/customers", async (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (Page.Parse(http.Request.Query) is not { } page) return InvalidQuery();
            var rows = await page.Rows(ScopedCustomers(http, db))
                .Select(c => new Entry(c.Id, new { c.Id, c.Name, c.Status, modules = c.AllowedModules })).ToListAsync(token);
            return page.Result(rows);
        }).WithMetadata(new CertificateAccess(false, IntegrationActions.Customer));

        void MapCustomer(string path, string action) =>
            api.MapGet("/customers/{customerId:guid}/" + path,
                (Guid customerId, HttpContext http, PlatformDbContext db, CancellationToken token) =>
                    CustomerAsync(customerId, action, http, db, token))
                .WithMetadata(new CertificateAccess(false, [action]));

        MapCustomer("devices", IntegrationActions.Devices);
        MapCustomer("subscriptions", IntegrationActions.Subscriptions);
        MapCustomer("requests", IntegrationActions.Requests);
        MapCustomer("billing-estimate", IntegrationActions.Billing);
        MapCustomer("activity", IntegrationActions.Activity);
    }

    private static IQueryable<Customer> ScopedCustomers(HttpContext http, PlatformDbContext db)
    {
        var ids = CertificateAuthentication.Current(http).CustomerIds;
        var customers = db.Customers.AsNoTracking();
        return ids == null ? customers : customers.Where(c => ids.Contains(c.Id));
    }

    private static async Task<IResult> CustomerAsync(Guid id, string action, HttpContext http, PlatformDbContext db, CancellationToken token)
    {
        var status = await ScopedCustomers(http, db).Where(c => c.Id == id).Select(c => c.Status).SingleOrDefaultAsync(token);
        if (status == null) return MissingCustomer();
        if (status != "active") return Error(409, "CUSTOMER_SUSPENDED", "This customer is suspended. Ask a partner administrator to reactivate it.");
        // Only these two lists keep a time that shows what is new.
        var changes = action is IntegrationActions.Requests or IntegrationActions.Activity;
        if (Page.Parse(http.Request.Query, changes) is not { } page) return InvalidQuery();

        switch (action)
        {
            case IntegrationActions.Devices:
                return page.Result(await page.Rows(db.AutopilotPartnerCenterDevices.Where(d => d.CustomerId == id))
                    .Select(d => new Entry(d.Id, new
                    {
                        id = d.PartnerCenterDeviceId, serialNumber = d.Serial, d.Manufacturer, d.Model,
                        productKeyPresent = !string.IsNullOrWhiteSpace(d.WindowsProductId),
                        hardwareHashPresent = !string.IsNullOrWhiteSpace(d.HardwareHash),
                        d.DeviceGroupId, deviceGroupName = string.IsNullOrWhiteSpace(d.DeviceGroupName) ? d.DeviceGroupId : d.DeviceGroupName,
                        d.UploadedBy, d.UploadedDate, d.PolicyId, d.ProfileId, snapshotSyncedAt = d.SyncedAt
                    })).ToListAsync(token));
            case IntegrationActions.Subscriptions:
                return page.Result(await page.Rows(db.LicenseSubscriptions.Where(s => s.CustomerId == id))
                    .Select(s => new Entry(s.Id, new
                    {
                        s.Id, s.PartnerCenterSubscriptionId, s.FriendlyName, s.SkuId, s.SkuPartNumber, s.Quantity, s.Status,
                        s.IsAzurePlan, s.TermDuration, s.BillingCycle, s.AutoRenewEnabled, s.CommitmentEndAt, s.LastSeenAt
                    })).ToListAsync(token));
            case IntegrationActions.Requests:
                return page.Result(await page.Rows(db.LicenseCommerceActions.Where(r => r.CustomerId == id && (page.Since == null || r.UpdatedAt >= page.Since)))
                    .Select(r => new Entry(r.Id, new
                    {
                        r.Id, r.ActionType, r.Status, r.RenewalDate, r.RequestedQuantity, r.RequestedSeatDelta, r.TargetSkuId,
                        r.PartnerCenterSubscriptionId, r.TargetAzureSubscriptionName, r.CreatedAt, r.UpdatedAt
                    })).ToListAsync(token));
            case IntegrationActions.Activity:
                return page.Result(await page.Rows(ActivityRoutes.WithoutAdministratorActions(
                    db.AuditEvents.Where(e => e.CustomerId == id && (page.Since == null || e.CreatedAt >= page.Since))))
                    .Select(e => new Entry(e.Id, Activity(e.Id, e.CreatedAt, e.Action, e.Result))).ToListAsync(token));
            case IntegrationActions.Billing:
                try
                {
                    var estimates = http.RequestServices.GetRequiredService<EstimateService>();
                    var estimate = (await estimates.EstimateAsync(id, token)).ForCustomer();
                    return page.Result(estimate.Subscriptions.Where(s => page.After == null || s.Id.CompareTo(page.After.Value) > 0)
                        .OrderBy(s => s.Id).Take(page.Limit + 1)
                        .Select(s => new Entry(s.Id, new { s.Id, s.BillingCycle, s.UnitPrice, s.Total, s.Currency })).ToList());
                }
                catch (BillingError e) when (e.Status == 404) { return MissingCustomer(); }
            default:
                return Error(403, "ACTION_REQUIRED", "This credential does not allow this action.");
        }
    }

    internal static object Activity(Guid id, DateTimeOffset createdAt, string key, string? result)
    {
        var action = ActivityActions.All.GetValueOrDefault(key, ActivityActions.Unknown);
        if (key == "licenses.sync.skipped") result = "skipped";
        return new { id, createdAt, action.Area, action.Message, result = result switch
        {
            "success" or "partial" or "prepared" or "skipped" => result,
            "failure" or "failed" => "failure",
            _ => "unknown"
        } };
    }

    // Only the row key travels in the cursor. Every page reapplies the same scope and customer filters.
    private sealed record Entry(Guid Key, object Item);
    private sealed record Page(int Limit, Guid? After, DateTimeOffset? Since)
    {
        internal static Page? Parse(IQueryCollection query, bool changes = false)
        {
            if (query.Any(p => p.Value.Count != 1 || !(p.Key is "limit" or "cursor" || changes && p.Key == "since"))) return null;
            DateTimeOffset? since = null;
            if (query.TryGetValue("since", out var time))
            {
                if (!DateTimeOffset.TryParseExact(time, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return null;
                since = parsed;
            }
            var limit = 50;
            if (query.TryGetValue("limit", out var size) &&
                (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 200)) return null;
            if (!query.TryGetValue("cursor", out var cursor)) return new(limit, null, since);
            return Guid.TryParseExact(cursor, "D", out var after) ? new(limit, after, since) : null;
        }

        internal IQueryable<T> Rows<T>(IQueryable<T> query) where T : class
        {
            if (After is { } cursor) query = query.Where(row => EF.Property<Guid>(row, "Id").CompareTo(cursor) > 0);
            return query.AsNoTracking().OrderBy(row => EF.Property<Guid>(row, "Id")).Take(Limit + 1);
        }

        internal IResult Result(List<Entry> rows) => Results.Ok(new
        {
            items = rows.Take(Limit).Select(row => row.Item),
            nextCursor = rows.Count > Limit ? rows[Limit - 1].Key.ToString("D") : null
        });
    }

    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static IResult MissingCustomer() => Error(404, "CUSTOMER_NOT_FOUND", "Customer not found. Check the customer ID.");
    private static IResult InvalidQuery() => Error(400, "INVALID_QUERY", "Only lists accept a limit from 1 to 200 and a cursor from the previous page. Requests and activity also accept since as a UTC time such as 2027-01-31T08:00:00Z.");
}

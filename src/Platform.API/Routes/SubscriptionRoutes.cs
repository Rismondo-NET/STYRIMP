using Platform.API.Services;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

public static partial class LicenseRoutes
{
    private static void MapSubscriptionReads(IEndpointRouteBuilder app)
    {
        foreach (var operation in new[] { "page", "lookup", "ownership", "seat-comparison" })
        {
            var adminRoute = app.MapGet("/api/v1/admin/customers/{customerId:guid}/licenses/subscriptions/" + operation,
                (Guid customerId, HttpContext context, ILicenseCommerceService service, CancellationToken token) =>
                {
                    if (!HasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                        return Task.FromResult(Results.Json(new { message = "You do not have access to the partner console." }, statusCode: 403));
                    return ReadSubscriptionsAsync(customerId, true, operation, context, service, token);
                }).RequireAuthorization();
            if (operation == "seat-comparison") adminRoute.RequireModule("licenses");
            app.MapGet("/api/v1/customers/{customerId:guid}/licenses/subscriptions/" + operation,
                (Guid customerId, HttpContext context, ILicenseCommerceService service, CancellationToken token) =>
                    ReadSubscriptionsAsync(customerId, false, operation, context, service, token))
                .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("licenses");
        }
    }

    private static async Task<IResult> ReadSubscriptionsAsync(Guid customerId, bool admin, string operation, HttpContext context,
        ILicenseCommerceService service, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = context.GetRequiredResolvedRequestContext();
        var azure = actor.CanOpen("azure");
        var query = context.Request.Query;
        try
        {
            if (actor.IsPartnerUser)
            {
                var db = context.RequestServices.GetRequiredService<PlatformDbContext>();
                if (!await db.Customers.AnyAsync(c => c.Id == customerId, token))
                    return Results.NotFound(new { message = "Customer not found. Choose another customer." });
            }
            if (operation == "seat-comparison")
            {
                return await CompareSeatsAsync(customerId, admin, query, context.RequestServices.GetRequiredService<PlatformDbContext>(),
                    context.RequestServices.GetRequiredService<ILogger<SeatComparison>>(), token);
            }
            if (operation == "ownership")
                return Results.Ok(await service.SubscriptionOwnershipAsync(customerId, azure, token));
            if (operation == "lookup")
            {
                var ids = query["id"];
                if (query.Count != 1 || ids.Count is < 1 or > 50 || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl)))
                    return Results.BadRequest(new { message = "Choose between 1 and 50 subscription IDs." });
                return Results.Ok(await service.LookupSubscriptionsAsync(customerId, azure, ids.Select(id => id!).ToArray(), admin && actor.IsPartnerUser, token));
            }

            return await SubscriptionPageAsync(customerId, admin, actor.IsPartnerUser, actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal), azure, query, service, token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return Results.Json(new { message = "Could not load subscriptions. Try again." }, statusCode: 500);
        }
    }

    private static async Task<IResult> SubscriptionPageAsync(Guid customerId, bool admin, bool partner, bool exactAdmin, bool azure,
        IQueryCollection query, ILicenseCommerceService service, CancellationToken token)
    {
        const string list = "subscriptions";
        var status = query["status"].FirstOrDefault() ?? "active";
        var sort = query["sort"].FirstOrDefault() ?? "default";
        var direction = query["direction"].FirstOrDefault() ?? "asc";
        var renewal = query["renewal"].ToString();
        if (query.Any(p => p.Value.Count != 1 || p.Value.ToString().Any(char.IsControl) || p.Value.ToString().Length > (p.Key == "cursor" ? 4096 : 256)
                || p.Key is not ("status" or "search" or "renewal" or "sort" or "direction" or "cursor"))
            || status is not ("all" or "active" or "suspended" or "deleted")
            || renewal is not ("" or "30" or "60" or "90" or "ending" or "renewing" or ReturnWindows.Filter)
            // Return windows are for partner staff. Customers do not get this filter.
            || (renewal == ReturnWindows.Filter && !(admin && partner))
            || sort is not ("default" or "name" or "quantity" or "status" or "renewal" or "request" or "billing" or "term" or "sku" or "offer" or "id" or "seen")
            || direction is not ("asc" or "desc"))
            return Results.BadRequest(new { message = "Check the subscription filters and order and use a search of up to 256 characters." });

        // The role has to be spelled exactly, as for the other alerts that only administrators receive.
        if (renewal == ReturnWindows.Filter && !exactAdmin)
            return Results.Json(new { message = "You do not have access to return windows." }, statusCode: 403);
        var filter = new SubscriptionFilter(customerId, admin, partner, azure, status, query["search"].ToString().Trim(),
            renewal, sort, direction == "desc", renewal == "" ? null : SubscriptionDates.LocalDate(DateTimeOffset.UtcNow));
        SubscriptionPosition? after = null;
        if (query.TryGetValue("cursor", out var cursor) && !PageCursor.TryRead(list, filter, cursor.ToString(), out after))
            return Results.BadRequest(new { message = "This page link is invalid or expired. Reload the list and try again." });
        var page = await service.PageSubscriptionsAsync(filter, after, token);
        var nextCursor = PageCursor.Write(list, filter, page.Next);
        // The window filter also says whether the stored dates were fresh enough to be read as open windows.
        return page.ReturnWindow is { } check
            ? Results.Ok(new { page.Items, page.Current, total = page.Counts[status], page.Counts, page.SyncedAt, nextCursor, returnWindow = new { syncNeeded = !check.Fresh, syncedAt = check.SyncedAt, readAt = check.ReadAt } })
            : Results.Ok(new { page.Items, page.Current, total = page.Counts[status], page.Counts, page.SyncedAt, nextCursor });
    }
}

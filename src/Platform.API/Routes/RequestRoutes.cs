using Platform.API.Services;
using Microsoft.EntityFrameworkCore;
using Platform.API.Contracts.Admin;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

public static class RequestRoutes
{
    public static void MapRequestRoutes(this IEndpointRouteBuilder app, Func<IEnumerable<string>, bool> hasPartnerRole,
        Func<int, string, IResult> jsonMessage)
    {
        app.MapGet("/api/v1/admin/requests", async (Guid? requestId, HttpContext context) =>
        {
            var actor = Actor(context);
            if (!LicenseRequestPolicy.IsAdmin(actor)) return Forbidden();
            return await HandleAsync(context, null, async (service, token) =>
                Results.Ok(await service.ListPartnerRequestsAsync(actor, requestId, token)));
        }).RequireAuthorization();

        app.MapGet("/api/v1/admin/requests/page", async Task<IResult> (HttpContext context) => await ReadPage(context, false)).RequireAuthorization();
        app.MapGet("/api/v1/admin/requests/export", async Task<IResult> (HttpContext context) => await ReadPage(context, true)).RequireAuthorization();

        async Task<IResult> ReadPage(HttpContext context, bool export)
        {
            var actor = Actor(context);
            if (!LicenseRequestPolicy.IsAdmin(actor)) return Forbidden();
            return await HandleAsync(context, null, async (service, token) =>
            {
                var query = RequestPageQuery.Parse(context.Request.Query, export);
                if (export)
                    return Results.File(await service.ExportRequestsAsync(actor, query.Filter, query.Columns, token),
                        "text/csv; charset=utf-8", "requests.csv");
                var page = await service.PageRequestsAsync(actor, query.Filter, query.After, query.RequestId, token);
                return Results.Ok(new
                {
                    page.Items, page.Counts, page.Linked, total = page.Counts[query.Filter.Status], nextCursor = query.Cursor(page.Next)
                });
            });
        }

        foreach (var module in new[] { "licenses", "azure" })
        {
            var azure = module == "azure";
            var admin = "/api/v1/admin/customers/{customerId:guid}/" + module + "/actions";
            var customer = "/api/v1/customers/{customerId:guid}/" + module + "/actions";

            app.MapGet(admin, (Guid customerId, HttpContext context) => ListAsync(context, customerId, true)).RequireAuthorization();
            app.MapPost(admin, (Guid customerId, CreateLicenseCommerceActionInput input, HttpContext context) =>
                CreateAsync(context, customerId, input, true)).RequireAuthorization();
            app.MapPost(admin + "/{actionId:guid}/decision", (Guid customerId, Guid actionId, RequestDecision input, HttpContext context) =>
                ChangeAsync(context, customerId, actionId, input, true)).RequireAuthorization();
            app.MapDelete(admin + "/{actionId:guid}", (Guid customerId, Guid actionId, HttpContext context) =>
                ChangeAsync(context, customerId, actionId, null, true)).RequireAuthorization();

            app.MapGet(customer, (Guid customerId, HttpContext context) => ListAsync(context, customerId, false))
                .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule(module);
            app.MapPost(customer, (Guid customerId, CreateLicenseCommerceActionInput input, HttpContext context) =>
                CreateAsync(context, customerId, input, false)).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule(module);
            app.MapPost(customer + "/{actionId:guid}/cancel", (Guid customerId, Guid actionId, HttpContext context) =>
                ChangeAsync(context, customerId, actionId, new("cancel", null), false))
                .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule(module);

            async Task<IResult> ListAsync(HttpContext context, Guid customerId, bool partner)
            {
                var actor = Actor(context);
                if (!CanRead(actor, partner)) return Forbidden();
                return await HandleAsync(context, customerId, async (service, token) =>
                    Results.Ok(await service.ListActionsAsync(customerId, actor, azure, token)));
            }

            async Task<IResult> CreateAsync(HttpContext context, Guid customerId, CreateLicenseCommerceActionInput input, bool partner)
            {
                var actor = Actor(context);
                if (!CanRead(actor, partner)) return Forbidden();
                if (actor.IsPartnerUser ? azure && !LicenseRequestPolicy.IsAdmin(actor) : !CustomerRoles.CanRequestLicenses(actor.Roles))
                    return jsonMessage(403, "You do not have permission to submit requests for this customer.");
                return await HandleAsync(context, customerId, async (service, token) =>
                    Results.Ok(await service.CreateActionAsync(customerId, input, actor, azure, token)));
            }

            async Task<IResult> ChangeAsync(HttpContext context, Guid customerId, Guid actionId, RequestDecision? input, bool partner)
            {
                var actor = Actor(context);
                if (!CanRead(actor, partner) || (partner && !LicenseRequestPolicy.IsAdmin(actor))) return Forbidden();
                var deleting = HttpMethods.IsDelete(context.Request.Method);
                if (!deleting && (string.IsNullOrEmpty(input?.Decision) || input.Decision == "delete"))
                    return jsonMessage(400, "Choose approval, rejection, completion or withdrawal.");

                return await HandleAsync(context, customerId, async (service, token) =>
                {
                    var decision = deleting ? "delete" : input!.Decision;
                    var updated = await service.ChangeActionAsync(customerId, actionId, actor, azure, decision, input?.Note, token);
                    // The combined Orders inbox also sends Azure decisions through the licenses route.
                    if (partner && !azure && decision == "complete" && updated is
                        { AzureSubscription: false, ActionType: not ("azure_plan_create" or "azure_subscription_create") })
                        // The refresh owns its scope and reports its own failures, so the decision does not wait for Partner Center.
                        _ = context.RequestServices.GetRequiredService<InventoryRefresh>().RunAsync(customerId, false, RefreshReason.Completion);
                    return updated is null ? Results.Ok(new { id = actionId }) : Results.Ok(updated);
                });
            }
        }

        bool CanRead(AuthenticatedUserContext actor, bool partner) => partner || actor.IsPartnerUser
            ? hasPartnerRole(actor.Roles) : CustomerRoles.IsKnown(actor.Roles);
        IResult Forbidden() => jsonMessage(403, "You do not have permission to perform this action.");

        async Task<IResult> HandleAsync(HttpContext context, Guid? customerId, Func<ILicenseCommerceService, CancellationToken, Task<IResult>> run)
        {
            context.Response.Headers.CacheControl = "no-store";
            var token = context.RequestAborted;
            try
            {
                if (customerId is Guid id)
                {
                    var db = context.RequestServices.GetRequiredService<PlatformDbContext>();
                    var status = await db.Customers.Where(c => c.Id == id).Select(c => c.Status).SingleOrDefaultAsync(token);
                    if (status is null) return jsonMessage(404, "Customer not found. Choose another customer.");
                    if (status != "active") return jsonMessage(403, "Requests are unavailable for this customer.");
                }
                return await run(context.RequestServices.GetRequiredService<ILicenseCommerceService>(), token);
            }
            catch (KeyNotFoundException)
            {
                return jsonMessage(404, "Request not found. Reload the list to see current requests.");
            }
            catch (LicenseRequestRejectedException ex)
            {
                return jsonMessage(ex.IsForbidden ? 403 : 400, ex.Message);
            }
            catch (RequestConflictException ex)
            {
                return Results.Json(new { message = ex.Message, status = ex.Status }, statusCode: 409);
            }
            catch (AzureInventoryException ex)
            {
                if (ex.RetryAfter is not null) context.Response.Headers.RetryAfter = ex.RetryAfter;
                return jsonMessage(ex.StatusCode, ex.Message);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return jsonMessage(500, "Requests are unavailable. Reload the list and try again.");
            }
        }
    }

    private static AuthenticatedUserContext Actor(HttpContext context)
    {
        var user = context.GetRequiredResolvedRequestContext();
        return new()
        {
            CanOpenAzure = user.CanOpen("azure"), UserId = user.UserId, Roles = user.Roles, IsPartnerUser = user.IsPartnerUser,
            Customer = user.CustomerId is Guid id ? new CustomerSummary { Id = id } : null
        };
    }
}

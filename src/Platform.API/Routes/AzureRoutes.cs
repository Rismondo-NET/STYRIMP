using Platform.API.Services;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

public static class AzureRoutes
{
    public static IEndpointRouteBuilder MapAzureRoutes(this IEndpointRouteBuilder app,
        Func<IEnumerable<string>, bool> hasPartnerRole, Func<int, string, IResult> jsonMessage)
    {
        app.MapGet("/api/v1/admin/customers/{customerId:guid}/azure/subscriptions",
            (Guid customerId, HttpContext context, AzureInventoryService inventory) =>
            {
                if (!hasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                    return Task.FromResult(jsonMessage(403, "You do not have access to the partner console."));

                return ReadAsync(customerId, context, inventory);
            }).RequireAuthorization();

        app.MapGet("/api/v1/customers/{customerId:guid}/azure/subscriptions",
            (Guid customerId, HttpContext context, AzureInventoryService inventory) =>
            {
                var user = context.GetRequiredResolvedRequestContext();
                var allowed = user.IsPartnerUser ? hasPartnerRole(user.Roles)
                    : CustomerRoles.IsKnown(user.Roles);
                if (!allowed)
                    return Task.FromResult(jsonMessage(403, "You do not have access to Azure subscriptions."));

                return ReadAsync(customerId, context, inventory);
            }).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("azure");

        return app;

        async Task<IResult> ReadAsync(Guid customerId, HttpContext context, AzureInventoryService inventory)
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                return Results.Ok(await inventory.ReadAsync(customerId, context.RequestAborted));
            }
            catch (AzureInventoryException ex)
            {
                if (ex.RetryAfter is not null) context.Response.Headers.RetryAfter = ex.RetryAfter;
                return jsonMessage(ex.StatusCode, ex.Message);
            }
        }
    }
}

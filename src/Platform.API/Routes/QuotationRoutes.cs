using Platform.API.Services;
using Platform.API.Services.Billing;

namespace Platform.API.Routes;

public static class QuotationRoutes
{
    public static void MapQuotationRoutes(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin/customers/{customerId:guid}").RequireAuthorization();
        var portal = app.MapGroup("/api/v1/customers/{customerId:guid}").RequireAuthorization()
            .RequireCustomerScope().OpenToCustomers().RequireModule("prices");
        Map(admin, true);
        Map(portal, false);
        admin.MapPost("/quotations", async (Guid customerId, HttpContext http, QuotationService service, CancellationToken token) =>
            Results.Ok(await service.CreateAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                await BillingRoutes.ReadAsync<EstimateInput>(http, token, 128 * 1024), token)));
    }

    private static void Map(RouteGroupBuilder group, bool staff)
    {
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            if (staff ? !actor.IsPartnerUser || !actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal) : actor.IsPartnerUser)
                return Results.Json(new { message = "You do not have permission to open these quotations." }, statusCode: 403);
            return await BillingRoutes.HandleAsync(context, next);
        });
        group.MapGet("/quotations", async (Guid customerId, HttpContext http, QuotationService service, CancellationToken token) =>
            Results.Ok(await service.ListAsync(customerId, staff, http.Request.Query, token)));
        group.MapGet("/quotations/{id:guid}/pdf", (Guid customerId, Guid id, QuotationService service, CancellationToken token) =>
            service.PdfAsync(customerId, id, staff, token));
        string[] actions = staff ? ["edit", "send", "revise", "withdraw", "delete", "convert"] : ["accept", "decline"];
        foreach (var action in actions)
            group.MapPost("/quotations/{id:guid}/" + action, async (Guid customerId, Guid id, HttpContext http,
                QuotationService service, CancellationToken token) => Results.Ok(await service.ChangeAsync(customerId,
                    id, http.GetRequiredResolvedRequestContext(), action, await BillingRoutes.ReadAsync<QuotationChange>(
                        http, token, action == "edit" ? 128 * 1024 : 8192), token)));
    }
}

using Platform.API.Services;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

public static class InventoryRoutes
{
    public static void MapInventoryRoutes(this IEndpointRouteBuilder app, Func<IEnumerable<string>, bool> HasPartnerRole)
    {
        foreach (var area in new[] { "licenses", "devices" })
        {
            var devices = area == "devices";
            app.MapPost("/api/v1/customers/{customerId:guid}/" + area + "/refresh", RefreshAsync)
                .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule(devices ? "autopilot" : "licenses");
            var partner = app.MapPost("/api/v1/admin/customers/{customerId:guid}/" + area + "/refresh",
                (Guid customerId, HttpContext context, InventoryRefresh refresh) =>
                {
                    if (!HasPartnerRole(context.GetRequiredResolvedRequestContext().Roles))
                        return Task.FromResult(Results.Json(new { message = "You do not have access to the partner console." }, statusCode: 403));
                    return RefreshAsync(customerId, context, refresh);
                }).RequireAuthorization();
            if (devices) partner.OpenToDeviceOperators();

            async Task<IResult> RefreshAsync(Guid customerId, HttpContext context, InventoryRefresh refresh)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(await refresh.RunAsync(customerId, devices));
            }
        }

        // Overview must not walk the live Partner Center list on each render.
        app.MapGet("/api/v1/customers/{customerId:guid}/devices/overview", async (Guid customerId,
            PlatformDbContext db, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var automatic = await db.Customers.Where(c => c.Id == customerId).Select(c => (bool?)c.AutopilotPartnerCenterSyncEnabled).SingleOrDefaultAsync(token);
            if (automatic == null) return Results.Json(new { message = "Customer not found. Choose another customer." }, statusCode: 404);
            var items = await db.AutopilotPartnerCenterDevices.Where(d => d.CustomerId == customerId)
                .Select(d => new
                {
                    d.DeviceGroupId, d.DeviceGroupName, d.UploadedDate, SerialNumber = d.Serial, d.Manufacturer, d.Model,
                    HardwareHashPresent = !string.IsNullOrWhiteSpace(d.HardwareHash),
                    ProductKeyPresent = !string.IsNullOrWhiteSpace(d.WindowsProductId), d.SyncedAt
                }).ToListAsync(token);
            var syncedAt = items.Max(d => (DateTimeOffset?)d.SyncedAt) ??
                await db.AuditEvents.Where(e => e.CustomerId == customerId && e.Action == "autopilot.partner_center_sync.completed")
                    .MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);
            return Results.Ok(new { items, totalCount = items.Count, syncedAt, automatic });
        }).RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule("autopilot");
    }
}

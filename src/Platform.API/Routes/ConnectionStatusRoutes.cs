using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal static class ConnectionStatusRoutes
{
    internal static void MapConnectionStatusRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/admin/connection-status", ReadAsync)
            .RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
    }

    private static async Task<IResult> ReadAsync(HttpContext http, PlatformDbContext db, IConfiguration config,
        GeneralSettingsExchange exchange, InventoryRefresh refresh, CancellationToken token)
    {
        if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
            return Results.Json(new { message = "Only partner administrators can review connection status." }, statusCode: 403);

        var now = DateTimeOffset.UtcNow;
        var report = new ConnectionStatus(db, config, exchange, refresh, now, token);
        return Results.Ok(new { readAt = now, rows = await report.ReadAsync() });
    }
}

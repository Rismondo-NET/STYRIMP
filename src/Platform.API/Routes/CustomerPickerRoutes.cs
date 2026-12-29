using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class CustomerPickerRoutes
{
    private sealed record Position(string Name, Guid Id);
    private sealed record Choice(Guid Id, string Name, string TenantId, string Status);

    public static void MapCustomerPickerRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        const string root = "/api/v1/admin/customers";
        IResult Invalid() => jsonMessage(400, "Check the customer address or reload the list and try again.");
        IResult Forbidden() => jsonMessage(403, "You do not have permission to view these customers.");
        static bool Partner(IEnumerable<string> roles) => roles.Contains("Partner.Admin") || roles.Contains("Partner.DeviceOperator");

        app.MapGet(root + "/selection", async Task<IResult> (HttpContext http, PlatformDbContext db, ICustomerAdminService service, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            if (!Partner(actor.Roles)) return Forbidden();
            var q = http.Request.Query;
            if (!CustomerListRoutes.Valid(q, "customerId")) return Invalid();
            var value = q["customerId"].FirstOrDefault();
            Guid? id = null;
            if (value != null && value != "none")
            {
                if (!Guid.TryParseExact(value, "D", out var parsed) || value.Length != 36) return Invalid();
                id = parsed;
            }
            var row = value == "none" ? null : await service.SelectedCustomerAsync(id, token);
            var hasCustomers = row != null || await db.Customers.AnyAsync(token);
            return Results.Ok(new { hasCustomers, customer = actor.IsDeviceOperatorOnly ? row?.ForDevices() : row });
        }).RequireAuthorization().OpenToDeviceOperators();

        app.MapGet(root + "/picker", async Task<IResult> (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            if (!Partner(actor.Roles)) return Forbidden();
            var q = http.Request.Query;
            if (!CustomerListRoutes.Valid(q, "search", "cursor", "mode")) return Invalid();
            var search = q["search"].ToString().Trim().ToLowerInvariant();
            var mode = q["mode"].FirstOrDefault() ?? "picker";
            if (mode is not ("picker" or "commands")) return Invalid();
            var scope = new { actor.UserId, actor.IsDeviceOperatorOnly, search, mode };
            Position? after = null;
            if (q.ContainsKey("cursor") && !PageCursor.TryRead("picker", scope, q["cursor"].ToString(), out after)) return Invalid();
            var rows = db.Customers.AsNoTracking();
            if (mode == "commands")
            {
                foreach (var word in search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    rows = rows.Where(c => c.Name.ToLower().Contains(word));
            }
            else if (search.Length > 0) rows = rows.Where(c => c.Name.ToLower().Contains(search) || c.TenantId.ToLower().Contains(search));
            var total = await rows.CountAsync(token);
            if (after != null) rows = rows.Where(c => c.Name.CompareTo(after.Name) > 0 || c.Name == after.Name && c.Id.CompareTo(after.Id) > 0);
            var items = await rows.OrderBy(c => c.Name).ThenBy(c => c.Id).Take(51)
                .Select(c => new Choice(c.Id, c.Name, c.TenantId, c.Status)).ToListAsync(token);
            var last = items.Count > 50 ? items[49] : null;
            return Results.Ok(new { items = items.Take(50), total, counts = new { all = total },
                nextCursor = PageCursor.Write("picker", scope, last == null ? null : new Position(last.Name, last.Id)) });
        }).RequireAuthorization().OpenToDeviceOperators();

        // Certificate scopes need every choice, and sign-in settings match tenant IDs to their own rows.
        app.MapGet(root + "/directory", async Task<IResult> (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal)) return Forbidden();
            if (http.Request.Query.Count != 0) return Invalid();
            return Results.Ok(await db.Customers.OrderBy(c => c.Name).ThenBy(c => c.Id)
                .Select(c => new Choice(c.Id, c.Name, c.TenantId, c.Status)).ToListAsync(token));
        }).RequireAuthorization();
    }
}

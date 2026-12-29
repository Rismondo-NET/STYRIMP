using Platform.API.Services;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class FlytimpRoutes
{
    internal sealed class NoStore;
    private sealed record LinkInput(string? BaseUrl, string? Credential, DateOnly? CredentialExpiresAt);
    private sealed record Visibility(bool? ShowToCustomer);

    public static void MapFlytimpRoutes(this IEndpointRouteBuilder app, Func<IEnumerable<string>, bool> hasPartnerRole,
        Func<int, string, IResult> jsonMessage)
    {
        var admin = app.MapGroup("/api/v1/admin/customers/{customerId:guid}").RequireAuthorization().WithMetadata(new NoStore());
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var roles = http.GetRequiredResolvedRequestContext().Roles;
            var read = http.Request.Method is "GET" or "POST";
            if (!hasPartnerRole(roles) || !read && !roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "You do not have permission to manage this connection.");
            try { return await next(context); }
            catch (DbUpdateConcurrencyException) { return jsonMessage(409, "The connection changed. Reload the page."); }
        });

        admin.MapGet("/flytimp", (Guid customerId, PlatformDbContext db, FlytimpRefresh refresh, CancellationToken token) =>
            Status(customerId, db, refresh, false, false, token)).OpenToDeviceOperators();
        admin.MapPost("/flytimp/refresh", (Guid customerId, PlatformDbContext db, FlytimpRefresh refresh, CancellationToken token) =>
            Status(customerId, db, refresh, false, true, token)).OpenToDeviceOperators();

        app.MapGet("/api/v1/customers/{customerId:guid}/software", (Guid customerId, HttpContext http, PlatformDbContext db,
            FlytimpRefresh refresh, CancellationToken token) =>
        {
            // The scope only proves the customer. A user without a role known here may not open Overview either.
            var roles = http.GetRequiredResolvedRequestContext().Roles;
            return hasPartnerRole(roles) || CustomerRoles.IsKnown(roles) ? Status(customerId, db, refresh, true, false, token)
                : Task.FromResult(jsonMessage(403, "You do not have access to this customer."));
        })
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().WithMetadata(new NoStore());

        async Task<IResult> Status(Guid id, PlatformDbContext db, FlytimpRefresh refresh, bool portal, bool manual, CancellationToken token)
        {
            var status = await db.Customers.Where(c => c.Id == id).Select(c => c.Status).SingleOrDefaultAsync(token);
            if (status == null) return jsonMessage(404, "Customer not found. Choose another customer.");
            if (manual && status != "active") return jsonMessage(409, "Reactivate the customer before refreshing software.");
            if (manual && await refresh.Run(id, true) is { } refusal) return jsonMessage(refusal.Status, refusal.Message);
            var link = await db.FlytimpLinks.AsNoTracking().SingleOrDefaultAsync(l => l.CustomerId == id, token);
            if (portal && (link?.ShowToCustomer != true || status != "active") || manual && link == null)
                return jsonMessage(404, "Software reporting is unavailable.");
            if (link == null)
            {
                var baseUrl = await db.FlytimpLinks.OrderByDescending(l => l.CreatedAt).Select(l => l.BaseUrl).FirstOrDefaultAsync(token);
                return Results.Ok(new { linked = false, baseUrl });
            }
            var refreshing = !manual && status == "active" && refresh.Due(link);
            if (refreshing) _ = refresh.Run(id, false);
            var summary = link.Summary == null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(link.Summary);
            if (portal) return Results.Ok(new { summary, link.SummaryAt, refreshing, unavailable = link.UserErrorReason != null });
            return Results.Ok(new { linked = true, link.BaseUrl, link.FlytimpCustomerName, link.CredentialExpiresAt,
                link.ShowToCustomer, summary, link.SummaryAt, link.LastAttemptAt, link.UserErrorReason, refreshing,
                unavailable = link.UserErrorReason != null });
        }

        admin.MapPut("/flytimp", async (Guid customerId, LinkInput input, HttpContext http, PlatformDbContext db,
            FlytimpRefresh refresh, IAuditService audit, CancellationToken token) =>
        {
            var address = FlytimpClient.Address(input.BaseUrl);
            if (address == null) return jsonMessage(400, "Enter an HTTPS host and optional port without a path.");
            if (string.IsNullOrWhiteSpace(input.Credential) || input.Credential.Length > 4096 ||
                input.Credential.Any(c => c < 33 || c > 126))
                return jsonMessage(400, "Enter the FLYTIMP credential without spaces.");
            using var reservation = refresh.Reserve(customerId);
            if (reservation == null) return jsonMessage(409, "A FLYTIMP read is in progress. Try again shortly.");
            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customerId, token);
            if (customer == null) return jsonMessage(404, "Customer not found. Choose another customer.");
            if (customer.Status != "active") return jsonMessage(409, "Reactivate the customer before linking FLYTIMP.");
            var link = await db.FlytimpLinks.FindAsync([customerId], token);
            var adding = link == null;
            link ??= new FlytimpLink { CustomerId = customerId, CreatedAt = DateTimeOffset.UtcNow };
            link.BaseUrl = address;
            link.CredentialExpiresAt = input.CredentialExpiresAt;
            if (await refresh.Read(link, customer.TenantId, input.Credential, token) is { } error)
                return jsonMessage(400, error);
            link.UserErrorReason = null;
            link.LastAttemptAt = DateTimeOffset.UtcNow;
            if (adding) db.FlytimpLinks.Add(link);
            link.UpdatedAt = DateTimeOffset.UtcNow;
            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                adding ? "flytimp.linked" : "flytimp.credential.replaced", "customer", customerId, "success", Detail(link), token);
            return Results.Ok(new { message = "Connection saved." });
        });

        admin.MapPut("/flytimp/visibility", async (Guid customerId, Visibility input, HttpContext http,
            PlatformDbContext db, IAuditService audit, CancellationToken token) =>
        {
            if (input.ShowToCustomer is not bool show) return jsonMessage(400, "Choose whether to show software reporting.");
            var link = await db.FlytimpLinks.FindAsync([customerId], token);
            if (link == null) return jsonMessage(404, "Link FLYTIMP first.");
            link.ShowToCustomer = show;
            link.UpdatedAt = DateTimeOffset.UtcNow;
            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                "flytimp.visibility", "customer", customerId, "success", Detail(link), token);
            return Results.Ok(new { message = "Connection saved." });
        });

        admin.MapDelete("/flytimp", async (Guid customerId, HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token) =>
        {
            var link = await db.FlytimpLinks.FindAsync([customerId], token);
            if (link == null) return jsonMessage(404, "FLYTIMP is already unlinked.");
            db.FlytimpLinks.Remove(link);
            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                "flytimp.unlinked", "customer", customerId, "success", Detail(link), token);
            return Results.Ok(new { message = "Revoke the credential in FLYTIMP too." });
        });
    }

    private static object Detail(FlytimpLink link) => new { link.BaseUrl, link.FlytimpCustomerName };
}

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
    private sealed record LinkInput(string? BaseUrl, string? Credential, DateOnly? CredentialExpiresAt, string? FlytimpCustomerId);
    private sealed record Visibility(bool? ShowToCustomer);

    public static void MapFlytimpRoutes(this IEndpointRouteBuilder app, Func<IEnumerable<string>, bool> hasPartnerRole,
        Func<int, string, IResult> jsonMessage)
    {
        var admin = app.MapGroup("/api/v1/admin/customers/{customerId:guid}").RequireAuthorization().WithMetadata(new NoStore());
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var roles = http.GetRequiredResolvedRequestContext().Roles;
            var read = http.GetEndpoint()?.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>() != null;
            if (!hasPartnerRole(roles) || !read && !roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "You do not have permission to manage this connection.");
            try { return await next(context); }
            catch (DbUpdateConcurrencyException) { return jsonMessage(409, "The connection changed. Reload the page."); }
        });

        const string listPath = "/api/v1/admin/flytimp";
        app.MapGet(listPath, async (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "You do not have permission to manage this connection.");
            return Results.Ok(await Connections(db, token));
        }).RequireAuthorization().WithMetadata(new NoStore());

        app.MapGet(listPath + "/page", async (HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "You do not have permission to manage this connection.");
            var query = http.Request.Query;
            var search = query["search"].ToString().Trim();
            var view = query["view"].ToString();
            var sort = query["sort"].ToString();
            var direction = query["direction"].ToString();
            var scope = new { search, view, sort, direction };
            Guid customerId = default;
            if (query.Any(pair => pair.Key is not ("search" or "view" or "sort" or "direction" or "cursor" or "customerId")
                    || pair.Value.Count != 1 || pair.Value.ToString().Any(char.IsControl))
                || query["search"].ToString().Length > 256
                || view is not ("" or "ready" or "needs_attention" or "not_configured" or "unavailable")
                || sort is not ("" or "customer" or "state" or "workspace" or "address" or "expiry" or "report" or "visible")
                || direction is not ("" or "asc" or "desc")
                || query.ContainsKey("customerId") && !Guid.TryParseExact(query["customerId"], "D", out customerId))
                return jsonMessage(400, "Check the customer, search, connection status and sort order.");
            ConnectionMark? mark = null;
            if (query.ContainsKey("cursor") && !PageCursor.TryRead(listPath, scope, query["cursor"].ToString(), out mark))
                return jsonMessage(400, "The connection list has expired. Reload the page.");

            var all = await Connections(db, token);
            var counts = all.Select(row => row.State).Distinct().ToDictionary(state => state, _ => 0);
            counts[""] = 0;
            bool Matches(string? value) => value?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;
            var matching = new List<Connection>();
            foreach (var row in all)
            {
                if (!Matches(row.Name) && !Matches(row.TenantId) && !Matches(row.BaseUrl) && !Matches(row.FlytimpCustomerName)) continue;
                counts[""]++;
                counts[row.State]++;
                if (view == "" || view == row.State) matching.Add(row);
            }
            string? Value(Connection row) => sort switch
            {
                "state" => row.State switch { "ready" => "Connected", "needs_attention" => "Needs attention",
                    "not_configured" => "Not set up", _ => "Unavailable" },
                "workspace" => row.FlytimpCustomerName, "address" => row.BaseUrl,
                "expiry" => row.CredentialExpiresAt?.ToString("O"), "report" => row.SummaryAt?.ToString("O"),
                "visible" => !row.ShowToCustomer ? "Hidden" : row.Status != "active" ? "Hidden while suspended"
                    : row.PortalVisible ? "Visible" : "Access paused",
                _ => row.Name
            };
            var comparer = PageCursor.Order(direction == "desc");
            var page = matching.OrderBy(Value, comparer).ThenBy(row => row.CustomerId).SkipWhile(row =>
            {
                if (mark == null) return false;
                var diff = comparer.Compare(Value(row), mark.Value);
                return diff < 0 || diff == 0 && row.CustomerId.CompareTo(mark.CustomerId) <= 0;
            }).Take(51).ToArray();
            var nextCursor = page.Length <= 50 ? null : PageCursor.Write(listPath, scope,
                new ConnectionMark(Value(page[49]), page[49].CustomerId));
            var addresses = all.Where(row => row.BaseUrl != null).CountBy(row => row.BaseUrl!)
                .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(10).Select(pair => pair.Key);
            var linked = query.ContainsKey("customerId") ? all.Find(row => row.CustomerId == customerId) : null;
            return Results.Ok(new { items = page.Take(50).Select(row => new
            {
                id = row.CustomerId, row.CustomerId, row.Name, row.TenantId, row.Status, row.Linked, row.BaseUrl,
                row.FlytimpCustomerName, row.CredentialExpiresAt, row.ShowToCustomer, row.SummaryAt, row.PortalVisible,
                row.LastAttemptAt, row.UserErrorReason, row.State, row.Ready, row.ReadyReason
            }), counts, total = matching.Count, nextCursor, addresses, linked });
        }).RequireAuthorization().WithMetadata(new NoStore());

        admin.MapGet("/flytimp", (Guid customerId, bool? storedOnly, PlatformDbContext db, FlytimpRefresh refresh, CancellationToken token) =>
            Status(customerId, db, refresh, false, false, token, storedOnly == true)).OpenToDeviceOperators();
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

        async Task<IResult> Status(Guid id, PlatformDbContext db, FlytimpRefresh refresh, bool portal, bool manual, CancellationToken token, bool storedOnly = false)
        {
            var customer = await db.Customers.Where(c => c.Id == id).Select(c => new { c.Status, c.AccessHold }).SingleOrDefaultAsync(token);
            if (customer == null) return jsonMessage(404, "Customer not found. Choose another customer.");
            var status = customer.Status;
            if (manual && status != "active") return jsonMessage(409, "Reactivate the customer before refreshing software.");
            if (manual && await refresh.Run(id, true) is { } refusal) return jsonMessage(refusal.Status, refusal.Message);
            var link = await db.FlytimpLinks.AsNoTracking().SingleOrDefaultAsync(l => l.CustomerId == id, token);
            if (portal && (link?.ShowToCustomer != true || status != "active") || manual && link == null)
                return jsonMessage(404, "Software reporting is unavailable.");
            var health = FlytimpHealth.Check(link != null, link?.SummaryAt, link?.CredentialExpiresAt, link?.UserErrorReason);
            if (link == null)
            {
                var baseUrl = await db.FlytimpLinks.OrderByDescending(l => l.CreatedAt).Select(l => l.BaseUrl).FirstOrDefaultAsync(token);
                return Results.Ok(new { linked = false, portalVisible = false, baseUrl, health.State, health.Ready, health.ReadyReason });
            }
            var refreshing = !storedOnly && !manual && status == "active" && refresh.Due(link);
            if (refreshing) _ = refresh.Run(id, false);
            var summary = FlytimpClient.Current(link.Summary, link.SummaryAt);
            if (portal) return Results.Ok(new { summary, link.SummaryAt, refreshing, unavailable = link.UserErrorReason != null });
            var portalVisible = link.ShowToCustomer && status == "active" && !customer.AccessHold && !await db.Access.IsHeldAsync(token);
            return Results.Ok(new { linked = true, portalVisible, health.State, health.Ready, health.ReadyReason, link.BaseUrl, link.FlytimpCustomerName, link.CredentialExpiresAt,
                link.ShowToCustomer, summary, link.SummaryAt, link.LastAttemptAt, link.UserErrorReason, refreshing,
                unavailable = link.UserErrorReason != null });
        }

        admin.MapPost("/flytimp/test", Verify);
        admin.MapPut("/flytimp", Verify);

        async Task<IResult> Verify(Guid customerId, LinkInput input, HttpContext http, PlatformDbContext db,
            FlytimpRefresh refresh, IAuditService audit, CancellationToken token)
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
            var previousAddress = link.BaseUrl;
            var previousId = link.FlytimpCustomerId;
            link.BaseUrl = address;
            link.CredentialExpiresAt = input.CredentialExpiresAt;
            if (await refresh.Read(link, customer.TenantId, input.Credential, token) is { } error)
                return jsonMessage(400, error);
            if (HttpMethods.IsPost(http.Request.Method))
                return Results.Ok(new { link.FlytimpCustomerId, link.FlytimpCustomerName, customer.TenantId });
            if (input.FlytimpCustomerId != null && input.FlytimpCustomerId != link.FlytimpCustomerId)
                return jsonMessage(409, "The FLYTIMP customer changed. Test the connection again.");
            var changed = !adding && (previousAddress != address || previousId != link.FlytimpCustomerId);
            var hidden = changed && link.ShowToCustomer;
            if (changed)
            {
                link.ShowToCustomer = false;
                // Also hide if visibility was enabled during verification.
                db.Entry(link).Property(l => l.ShowToCustomer).IsModified = true;
            }
            link.UserErrorReason = null;
            link.LastAttemptAt = DateTimeOffset.UtcNow;
            if (adding) db.FlytimpLinks.Add(link);
            link.UpdatedAt = DateTimeOffset.UtcNow;
            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                adding ? "flytimp.linked" : "flytimp.credential.replaced", "customer", customerId, "success", Detail(link, hidden), token);
            return Results.Ok(new { message = hidden
                ? "Connection saved. Portal visibility was turned off. Turn it on again in Portal access."
                : "Connection saved." });
        }

        admin.MapPut("/flytimp/visibility", async (Guid customerId, Visibility input, HttpContext http,
            PlatformDbContext db, FlytimpRefresh refresh, IAuditService audit, CancellationToken token) =>
        {
            if (input.ShowToCustomer is not bool show) return jsonMessage(400, "Choose whether to show software reporting.");
            // Showing waits for a running read or replacement, so its result is part of the check. Hiding never waits.
            using var reservation = show ? refresh.Reserve(customerId) : null;
            if (show && reservation == null) return jsonMessage(409, "A FLYTIMP read is in progress. Try again shortly.");
            var link = await db.FlytimpLinks.FindAsync([customerId], token);
            var health = FlytimpHealth.Check(link != null, link?.SummaryAt, link?.CredentialExpiresAt, link?.UserErrorReason);
            if (show && !health.Ready) return jsonMessage(409, health.ReadyReason!);
            if (link == null) return jsonMessage(404, health.ReadyReason!);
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

    private sealed record ConnectionMark(string? Value, Guid CustomerId);
    private sealed record Connection(Guid CustomerId, string Name, string TenantId, string Status, bool Linked,
        string? BaseUrl, string? FlytimpCustomerName, DateOnly? CredentialExpiresAt, bool ShowToCustomer,
        DateTimeOffset? SummaryAt, bool PortalVisible, DateTimeOffset? LastAttemptAt, string? UserErrorReason,
        string State, bool Ready, string? ReadyReason);

    // All status counts and the state order use Check. Keep credentials and report JSON out of this projection.
    private static async Task<List<Connection>> Connections(PlatformDbContext db, CancellationToken token)
    {
        var rows = await (from customer in db.Customers
                          join link in db.FlytimpLinks on customer.Id equals link.CustomerId into links
                          from link in links.DefaultIfEmpty()
                          orderby customer.Name, customer.Id
                          select new
                          {
                              customer.Id, customer.Name, customer.TenantId, customer.Status, customer.AccessHold,
                              Linked = link != null, link.BaseUrl, link.FlytimpCustomerName, link.CredentialExpiresAt,
                              Show = link != null && link.ShowToCustomer,
                              link.SummaryAt, link.LastAttemptAt, link.UserErrorReason
                          }).ToListAsync(token);
        var paused = await db.Access.IsHeldAsync(token);
        return rows.ConvertAll(row =>
        {
            var health = FlytimpHealth.Check(row.Linked, row.SummaryAt, row.CredentialExpiresAt, row.UserErrorReason);
            return new Connection(row.Id, row.Name, row.TenantId, row.Status, row.Linked, row.BaseUrl,
                row.FlytimpCustomerName, row.CredentialExpiresAt, row.Show, row.SummaryAt,
                row.Show && row.Status == "active" && !row.AccessHold && !paused,
                row.LastAttemptAt, row.UserErrorReason, health.State, health.Ready, health.ReadyReason);
        });
    }

    private static object Detail(FlytimpLink link, bool hidden = false) => hidden
        ? new { link.BaseUrl, link.FlytimpCustomerName, visibilityTurnedOff = true }
        : new { link.BaseUrl, link.FlytimpCustomerName };
}

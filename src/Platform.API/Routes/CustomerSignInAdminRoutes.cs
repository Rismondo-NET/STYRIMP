using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class CustomerSignInAdminRoutes
{
    private sealed record GuestSwitch(bool? ExpectedEnabled, bool? Enabled);
    private sealed record Switch(bool? ExpectedEnabled, bool? Enabled, int? ExpectedApproved);

    internal static void MapCustomerSignInAdminRoutes(this IEndpointRouteBuilder app,
        Func<int, string, IResult> message)
    {
        var group = app.MapGroup("/api/v1/admin/customer-sign-in").RequireAuthorization()
            .WithMetadata(new FlytimpRoutes.NoStore());
        static bool Admin(HttpContext http) =>
            http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);
        IResult Denied() => message(403, "Only partner administrators can manage customer sign-in.");

        group.MapGet("", async (HttpContext http, PlatformDbContext db, ICustomerAccessHold hold, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            var paused = await hold.IsHeldAsync(token);
            var counts = db.CustomerIdentities.GroupBy(i => i.CustomerId).Select(g => new
            {
                CustomerId = g.Key,
                Approved = g.Count(i => i.Status == IdentityState.Approved),
                Pending = g.Count(i => i.Status == IdentityState.Pending),
                Oldest = g.Min(i => i.Status == IdentityState.Pending ? (DateTimeOffset?)i.RequestedAt : null)
            });
            var customers = await (from c in db.Customers
                                   join count in counts on c.Id equals count.CustomerId into matches
                                   from count in matches.DefaultIfEmpty()
                                   orderby c.Name, c.Id
                                   select new
                                   {
                                       c.Id, c.Name, c.Status, enabled = c.PortalSignInEnabled, paused = paused || c.AccessHold,
                                       approved = (int?)count.Approved ?? 0, pending = (int?)count.Pending ?? 0,
                                       oldestPendingAt = count.Oldest,
                                       // Everyone linked to the customer who was not moved to customer sign-in, or was moved back.
                                       guests = db.Users.Count(u => u.CustomerId == c.Id &&
                                           !db.CustomerIdentities.Any(i => i.UserId == u.Id && (i.GuestKey == null || i.GuestBlocked)))
                                   }).ToListAsync(token);
            return Results.Ok(new
            {
                configured = http.CustomerConfigured(), customers, pending = customers.Sum(c => c.pending),
                paused = paused || customers.Any(c => c.paused),
                newGuests = await db.AccessStates.AnyAsync(s => s.NewGuests, token)
            });
        });

        // Guests of the partner directory with a customer role in Entra. Unrelated to the approvals below.
        group.MapPost("/new-guests", async (GuestSwitch input, HttpContext http, PlatformDbContext db,
            ICustomerAccessHold hold, IAuditService audit, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            if (input.Enabled is not bool enabled || input.ExpectedEnabled != !enabled)
                return message(400, "Choose a change and include the previous setting.");

            await using var tx = await db.Database.BeginTransactionAsync(token);
            // Every access change takes this lock before it touches the state row.
            await db.Access.LockAsync(token);
            if (enabled && (await hold.IsHeldAsync(token) || await db.Customers.AnyAsync(c => c.AccessHold, token)))
                return message(409, "Customer access is paused. Finish the review first, then turn on new guests.");
            var state = await db.AccessStates.SingleOrDefaultAsync(token);
            if (state == null || state.NewGuests != input.ExpectedEnabled)
                return message(409, "The setting changed. Check the latest setting and try again.");
            state.NewGuests = enabled;
            await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId,
                "new_guests.changed", "access", state.Installation, "success", new { enabled }, token);
            await tx.CommitAsync(token);
            return Results.NoContent();
        });

        group.MapPost("/{customerId:guid}", async (Guid customerId, Switch input, HttpContext http,
            PlatformDbContext db, ICustomerAccessHold hold, IAuditService audit, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            if (input.Enabled is not bool enabled || input.ExpectedEnabled != !enabled || !enabled && input.ExpectedApproved == null)
                return message(400, "Choose a change and include the previous setting. To turn sign-in off, include the number of approved people.");

            await using var tx = await db.Database.BeginTransactionAsync(token);
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR NO KEY UPDATE")
                .SingleOrDefaultAsync(token);
            if (customer == null) return message(404, "Customer not found. Reload the customer list.");
            if (customer.PortalSignInEnabled != input.ExpectedEnabled ||
                input.ExpectedApproved is int count && count != await db.CustomerIdentities.CountAsync(
                    i => i.CustomerId == customerId && i.Status == IdentityState.Approved, token))
                return message(409, "The setting or number of approvals changed. Review the customer and try again.");
            if (enabled && (!http.CustomerConfigured() || customer.Status != "active" || customer.AccessHold || await hold.IsHeldAsync(token)))
                return message(409, "Sign-in cannot be enabled. Check the customer, app and recovery status.");

            customer.PortalSignInEnabled = enabled;
            customer.UpdatedAt = DateTimeOffset.UtcNow;
            // AuditService saves both tracked changes together, including the access record update.
            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                "customer_sign_in.changed", "customer", customerId, "success", new { enabled }, token);
            await tx.CommitAsync(token);
            return Results.NoContent();
        });

        group.MapGet("/requests", async (HttpContext http, PlatformDbContext db, Guid? customerId, string? state,
            string? search, Guid? id, DateTimeOffset? before, Guid? beforeId, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            if (before.HasValue != beforeId.HasValue || before?.Offset is { } offset && offset != TimeSpan.Zero ||
                search?.Length > 256 || state is not (null or "Closed") && !Enum.GetNames<IdentityState>().Contains(state))
                return message(400, "Check the filters and reload the request list.");

            var query = from i in db.CustomerIdentities.AsNoTracking()
                        join c in db.Customers on i.CustomerId equals c.Id
                        where (customerId == null || i.CustomerId == customerId) && (id == null || i.Id == id)
                        select new { i, c.Name };
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLowerInvariant();
                query = query.Where(r => r.Name.ToLower().Contains(term) || (r.i.DisplayName ?? "").ToLower().Contains(term)
                    || (r.i.Email ?? "").ToLower().Contains(term) || r.i.ObjectId.ToString().Contains(term));
            }
            var counts = await query.GroupBy(r => r.i.Status).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key.ToString(), g => g.Count, token);
            if (state == "Closed")
                query = query.Where(r => r.i.Status == IdentityState.Rejected || r.i.Status == IdentityState.Revoked);
            else if (state != null)
            {
                var status = Enum.Parse<IdentityState>(state);
                query = query.Where(r => r.i.Status == status);
            }
            if (before is { } time && beforeId is { } key)
                query = query.Where(r => r.i.RequestedAt < time || r.i.RequestedAt == time && r.i.Id.CompareTo(key) < 0);

            var rows = await query.OrderByDescending(r => r.i.RequestedAt).ThenByDescending(r => r.i.Id)
                .Take(51).Select(r => new
                {
                    r.i.Id, r.i.CustomerId, customer = r.Name, r.i.TenantId, r.i.UserId, r.i.ObjectId,
                    r.i.DisplayName, r.i.Email, status = r.i.Status.ToString(), r.i.Role, r.i.RequestedAt,
                    r.i.LastSignInAt, r.i.DecidedAt, revision = CustomerIdentityService.DecisionRevision(r.i.DecidedAt),
                    r.i.GuestBlocked, wasGuest = r.i.GuestKey != null
                }).ToListAsync(token);
            return Results.Ok(new { counts, items = rows.Take(50), more = rows.Count > 50 });
        });

        group.MapGet("/{customerId:guid}/guests", async (Guid customerId, HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            var candidates = await db.Users.Where(u => u.CustomerId == customerId &&
                !db.CustomerIdentities.Any(i => i.UserId == u.Id)).OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
                .Select(u => new { u.Id, u.DisplayName, u.Email, u.EntraOid, u.HomeTenantId }).ToListAsync(token);
            var tenant = await db.Customers.Where(c => c.Id == customerId).Select(c => c.TenantId).SingleOrDefaultAsync(token);
            return Results.Ok(candidates.Where(u => Guid.TryParse(tenant, out var expected) &&
                Guid.TryParse(u.HomeTenantId, out var actual) && actual == expected)
                .Select(u => new { u.Id, u.DisplayName, u.Email, u.EntraOid }));
        });
    }
}

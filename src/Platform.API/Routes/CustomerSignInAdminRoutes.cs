using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class CustomerSignInAdminRoutes
{
    private sealed record Position(string Key, Guid Id);
    private sealed record GuestChange([property: System.Text.Json.Serialization.JsonRequired] DateTimeOffset? ExpectedSuspendedAt, bool? Suspended);

    private sealed record GuestSwitch(bool? ExpectedEnabled, bool? Enabled);
    private sealed record Switch(bool? ExpectedEnabled, bool? Enabled, int? ExpectedApproved);

    private static (Guid? ClientId, string? Problem) AppStatus(HttpContext http)
    {
        try
        {
            var store = http.RequestServices.GetRequiredService<EncryptedClientSecretStore>();
            var clientId = store.ReadCustomerId();
            return (clientId, clientId != null ? null : store.Enabled ? "missing" : "storage");
        }
        catch (ClientSecretException) { return (null, "unreadable"); }
    }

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
            var guests = SignInAccounts.Guests(db).GroupBy(u => u.CustomerId).Select(g => new
            {
                CustomerId = g.Key, Total = g.Count(), Suspended = g.Count(u => u.GuestSuspendedAt != null)
            });
            var approvals = SignInAccounts.Approved(db).GroupBy(i => i.CustomerId)
                .Select(g => new { CustomerId = g.Key, Total = g.Count() });
            var pending = db.CustomerIdentities.Where(i => i.Status == IdentityState.Pending).GroupBy(i => i.CustomerId)
                .Select(g => new { CustomerId = g.Key, Total = g.Count() });
            // Recovery can recreate a restriction with a synthetic RequestedAt. Join the original creation events once.
            var requests = db.AuditEvents.Where(e => e.Action == "customer_identity.requested" && e.Result == "success");
            var counts = from i in SignInAccounts.Identities(db)
                         join e in requests.Select(e => new { e.CustomerId, e.TargetId }).Distinct()
                             on new { CustomerId = (Guid?)i.CustomerId, TargetId = (Guid?)i.Id } equals e into events
                         from creation in events.DefaultIfEmpty()
                         group new { i, creation.TargetId } by i.CustomerId into g
                         select new
                         {
                             CustomerId = g.Key,
                             Approved = g.Count(x => x.i.Status == IdentityState.Approved),
                             Oldest = g.Min(x => x.i.Status == IdentityState.Pending ? (DateTimeOffset?)x.i.RequestedAt : null),
                             LastSignIn = g.Max(x => x.i.LastSignInAt),
                             LastRequest = g.Max(x => x.TargetId != null ? (DateTimeOffset?)x.i.RequestedAt : null)
                         };
            var appStatus = AppStatus(http);
            var customers = await (from c in db.Customers
                                   join approval in approvals on c.Id equals approval.CustomerId into approvedRows
                                   from approval in approvedRows.DefaultIfEmpty()
                                   join waiting in pending on c.Id equals waiting.CustomerId into pendingRows
                                   from waiting in pendingRows.DefaultIfEmpty()
                                   join count in counts on c.Id equals count.CustomerId into matches
                                   from count in matches.DefaultIfEmpty()
                                   join guest in guests on c.Id equals guest.CustomerId into guestCounts
                                   from guest in guestCounts.DefaultIfEmpty()
                                   orderby c.Name, c.Id
                                   select new
                                   {
                                       c.Id, c.Name, c.Status, enabled = c.PortalSignInEnabled, paused = paused || c.AccessHold,
                                       approved = (int?)approval.Total ?? 0, pending = (int?)waiting.Total ?? 0,
                                       hasCustomerAccounts = ((int?)count.Approved ?? 0) > 0,
                                       oldestPendingAt = count.Oldest,
                                       lastSignInSeen = count.LastSignIn, lastRequestSeen = count.LastRequest,
                                       hasGuestAccounts = guest.Total > guest.Suspended ? true : false,
                                       guests = (int?)guest.Total ?? 0, suspendedGuests = (int?)guest.Suspended ?? 0
                                   }).ToListAsync(token);
            return Results.Ok(new
            {
                configured = appStatus.ClientId.HasValue, appStatus.ClientId, appProblem = appStatus.Problem, customers, pending = customers.Sum(c => c.pending),
                paused = paused || customers.Any(c => c.paused),
                newGuests = await db.AccessStates.AnyAsync(s => s.NewGuests, token)
            });
        });

        group.MapGet("/guests", async (HttpContext http, PlatformDbContext db,
            ICustomerAccessHold hold, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            IResult Invalid() => message(400, "Check the guest filters and reload the list.");
            var q = http.Request.Query;
            Guid? customerId = null;
            if (q.TryGetValue("customerId", out var value))
            {
                if (!Guid.TryParse(value, out var id) || id == Guid.Empty) return Invalid();
                customerId = id;
            }
            var search = q["search"].ToString().Trim().ToLowerInvariant();
            var state = q["state"].FirstOrDefault() ?? "all";
            var sort = q["sort"].FirstOrDefault() ?? "displayName";
            var direction = q["direction"].FirstOrDefault() ?? "asc";
            if (!CustomerListRoutes.Valid(q, "customerId", "search", "state", "sort", "direction", "cursor") ||
                state is not ("all" or "active" or "suspended") || direction is not ("asc" or "desc") ||
                sort is not ("displayName" or "customer" or "email" or "state" or "entraOid")) return Invalid();
            var scope = new { http.GetRequiredResolvedRequestContext().UserId, customerId, search, state, sort, direction };
            Position? after = null;
            if (q.ContainsKey("cursor") && !PageCursor.TryRead("guests", scope, q["cursor"].ToString(), out after)) return Invalid();

            var paused = await hold.IsHeldAsync(token);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
            var rows = from u in SignInAccounts.Guests(db).AsNoTracking()
                       join c in db.Customers on u.CustomerId equals c.Id
                       where (customerId == null || c.Id == customerId) && (search == "" ||
                           c.Name.ToLower().Contains(search) || u.DisplayName.ToLower().Contains(search) ||
                           u.Email.ToLower().Contains(search) || u.EntraOid.ToLower().Contains(search))
                       select new
                       {
                           u.Id, customerId = c.Id, customer = c.Name, customerStatus = c.Status, paused = paused || c.AccessHold,
                           u.DisplayName, u.Email, u.EntraOid, suspendedAt = u.GuestSuspendedAt,
                           key = sort == "customer" ? c.Name.ToLower() : sort == "email" ? u.Email.ToLower() :
                               sort == "state" ? (u.GuestSuspendedAt == null ? "active" : "suspended") :
                               sort == "entraOid" ? u.EntraOid.ToLower() : u.DisplayName.ToLower()
                       };
            var groups = await rows.GroupBy(r => r.suspendedAt != null)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, token);
            var counts = new Dictionary<string, int> { ["all"] = groups.Values.Sum(),
                ["active"] = groups.GetValueOrDefault(false), ["suspended"] = groups.GetValueOrDefault(true) };
            if (state != "all") rows = rows.Where(r => (r.suspendedAt != null) == (state == "suspended"));
            var desc = direction == "desc";
            if (after != null)
                rows = rows.Where(r => (desc ? r.key.CompareTo(after.Key) < 0 : r.key.CompareTo(after.Key) > 0) ||
                    r.key == after.Key && r.Id.CompareTo(after.Id) > 0);
            var page = await (desc ? rows.OrderByDescending(r => r.key) : rows.OrderBy(r => r.key))
                .ThenBy(r => r.Id).Take(51).ToListAsync(token);
            var items = page.Take(50).Select(r => new { r.Id, r.customerId, r.customer, r.customerStatus, r.paused,
                r.DisplayName, r.Email, r.EntraOid, r.suspendedAt });
            return Results.Ok(new { items, counts, total = counts[state], nextCursor = PageCursor.Write("guests", scope,
                page.Count > 50 ? new Position(page[49].key, page[49].Id) : null) });
        });

        group.MapPost("/{customerId:guid}/guests/{userId:guid}", async (Guid customerId, Guid userId,
            HttpContext http, PlatformDbContext db, ICustomerAccessHold hold, IAuditService audit, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            IResult Invalid() => message(400, "Choose a change and include the previous suspension time in UTC.");
            if (!http.Request.HasJsonContentType()) return Invalid();
            GuestChange? input;
            try { input = await http.Request.ReadFromJsonAsync<GuestChange>(token); }
            catch (System.Text.Json.JsonException) { return Invalid(); }
            if (input?.Suspended is not bool suspend || input.ExpectedSuspendedAt?.Offset is { } offset && offset != TimeSpan.Zero)
                return Invalid();
            IResult Changed() => message(409, "Guest access changed. Reload the guest list and check the customer and sign-in.");
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR NO KEY UPDATE")
                .SingleOrDefaultAsync(token);
            if (customer == null) return Changed();
            if (!suspend && (customer.Status != "active" || customer.AccessHold || await hold.IsHeldAsync(token)))
                return message(409, "The customer is suspended or paused. Restore customer access before reinstating this guest.");
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM users WHERE id = {userId} FOR NO KEY UPDATE", token);
            var guest = await db.GuestUsers().SingleOrDefaultAsync(u => u.Id == userId && u.CustomerId == customerId, token);
            if (guest == null || guest.GuestSuspendedAt != input.ExpectedSuspendedAt ||
                suspend == guest.GuestSuspendedAt.HasValue) return Changed();

            guest.UpdatedAt = DateTimeOffset.UtcNow;
            guest.GuestSuspendedAt = suspend ? guest.UpdatedAt : null;
            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                suspend ? "guest.suspended" : "guest.reinstated", "User", userId, "success", new { userId }, token);
            await tx.CommitAsync(token);
            return Results.NoContent();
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
                input.ExpectedApproved is int count && count != await SignInAccounts.Approved(db).CountAsync(i => i.CustomerId == customerId, token))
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

            var query = from i in SignInAccounts.Identities(db).AsNoTracking()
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
                    r.i.DisplayName, r.i.Email, status = r.i.Status.ToString(), r.i.Role, r.i.MayRequestChanges, r.i.RequestedAt,
                    r.i.LastSignInAt, r.i.DecidedAt, revision = CustomerIdentityService.DecisionRevision(r.i.DecidedAt, r.i.MayRequestChanges),
                    r.i.GuestBlocked, wasGuest = r.i.GuestKey != null
                }).ToListAsync(token);
            return Results.Ok(new { counts, items = rows.Take(50), more = rows.Count > 50 });
        });

        group.MapGet("/{customerId:guid}/guests", async (Guid customerId, HttpContext http, PlatformDbContext db, CancellationToken token) =>
        {
            if (!Admin(http)) return Denied();
            var candidates = await db.Users.Where(u => u.CustomerId == customerId &&
                !db.CustomerIdentities.Any(i => i.UserId == u.Id)).OrderBy(u => u.DisplayName).ThenBy(u => u.Id)
                .Select(u => new { u.Id, u.DisplayName, u.Email, u.EntraOid, u.HomeTenantId, suspendedAt = u.GuestSuspendedAt }).ToListAsync(token);
            var tenant = await db.Customers.Where(c => c.Id == customerId).Select(c => c.TenantId).SingleOrDefaultAsync(token);
            return Results.Ok(candidates.Where(u => Guid.TryParse(tenant, out var expected) &&
                Guid.TryParse(u.HomeTenantId, out var actual) && actual == expected)
                .Select(u => new { u.Id, u.DisplayName, u.Email, u.EntraOid, u.suspendedAt }));
        });
    }
}

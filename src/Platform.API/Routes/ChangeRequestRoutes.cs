using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class ChangeRequestRoutes
{
    private const string Module = "change-requests";
    private sealed record Position(DateTimeOffset CreatedAt, Guid Id);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Create(Guid ClientKey, string? Kind, string? SubjectAddress, string? SubjectName,
        string? ContainerAddress, string? ContainerName, string? ProductId, string? Note);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Decision(string? Action, string? Reason, string? ExpectedStatus);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Completion(string[]? Confirmed);

    internal static void MapChangeRequestRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> message)
    {
        var customer = app.MapGroup("/api/v1/customers/{customerId:guid}/change-requests")
            .RequireAuthorization().RequireCustomerScope().OpenToCustomers().RequireModule(Module)
            .WithMetadata(new FlytimpRoutes.NoStore());
        customer.AddEndpointFilter((context, next) =>
        {
            var http = context.HttpContext;
            var actor = http.GetRequiredResolvedRequestContext();
            return http.Features.Get<CustomerPerson>() != null && actor.MayRequestChanges && !actor.IsPartnerUser
                ? next(context) : ValueTask.FromResult<object?>(Denied());
        });
        customer.MapGet("", (Guid customerId, HttpContext http, PlatformDbContext db) => Page(customerId, http, db));
        customer.MapGet("/products", async (Guid customerId, PlatformDbContext db, CancellationToken token) =>
            Results.Ok(await LicenseCommerceService.ChangeProductsAsync(db, customerId, token)));
        customer.MapPost("", Submit);
        customer.MapPost("/{id:guid}/withdraw", (Guid customerId, Guid id, HttpContext http, PlatformDbContext db, IAuditService audit) =>
            Change(customerId, id, http, db, audit, "withdraw"));

        var admin = app.MapGroup("/api/v1/admin").RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
        admin.AddEndpointFilter((context, next) =>
        {
            var actor = context.HttpContext.GetRequiredResolvedRequestContext();
            return actor.IsPartnerUser && actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal)
                ? next(context) : ValueTask.FromResult<object?>(Denied());
        });
        admin.MapGet("/change-requests", (Guid? customerId, HttpContext http, PlatformDbContext db) => Page(customerId, http, db));
        var request = admin.MapGroup("/customers/{customerId:guid}/change-requests/{id:guid}");
        request.MapGet("/preview", Preview);
        request.MapPost("/decision", (Guid customerId, Guid id, Decision input, HttpContext http, PlatformDbContext db, IAuditService audit) =>
            input.Action is "approve" or "reject" && input.ExpectedStatus is "pending" or "approved"
                ? Change(customerId, id, http, db, audit, input.Action, input.Reason, expectedStatus: input.ExpectedStatus)
                : Task.FromResult(message(400, "Choose approve or reject and include the status shown.")));
        request.MapPost("/complete", (Guid customerId, Guid id, Completion input, HttpContext http, PlatformDbContext db, IAuditService audit) =>
            Change(customerId, id, http, db, audit, "complete", confirmed: input.Confirmed));
        request.MapDelete("", (Guid customerId, Guid id, HttpContext http, PlatformDbContext db, IAuditService audit) =>
            Change(customerId, id, http, db, audit, "delete"));

        IResult Denied() => message(403, "You cannot access these requests. Contact your partner.");
        IResult Conflict() => message(409, "This request conflicts with an existing request. Refresh the list and check its status.");

        async Task<IResult> Preview(Guid customerId, Guid id, HttpContext http, PlatformDbContext db)
        {
            var token = http.RequestAborted;
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customerId, token);
            if (customer?.Status == "suspended")
                return message(403, "This customer is suspended. Reactivate it before changing its requests.");
            if (customer?.Status != "active") return Denied();
            var row = await db.ChangeRequests.AsNoTracking().SingleOrDefaultAsync(r => r.CustomerId == customerId && r.Id == id, token);
            if (row == null) return message(404, "Request not found. Refresh the list.");
            if (row.Status is not ("pending" or "approved"))
                return message(409, "This request is closed. Refresh the list.");
            if (row.Kind is not ("assign_license" or "disable_user"))
                return message(400, "There are no additional details for this kind of request.");

            var preview = row.Kind == "assign_license"
                ? Results.Ok(await ChangeRequestPreview.SeatsAsync(db, customer, row, token))
                : Results.Ok(await ChangeRequestPreview.MatchesAsync(db, customer, row, token));
            await tx.CommitAsync(token);
            return preview;
        }

        async Task<IResult> Page(Guid? customerId, HttpContext http, PlatformDbContext db)
        {
            var q = http.Request.Query;
            var search = q["search"].ToString().Trim().ToLowerInvariant();
            var kind = q["kind"].ToString();
            var status = q["status"].ToString();
            var cursor = q["cursor"].ToString();
            var scope = new { customerId, http.GetRequiredResolvedRequestContext().IsPartnerUser, search, kind, status };
            Position? after = null;
            if (search.Length > 256 || search.Contains('\0') || kind != "" && !AccountRequestPolicy.Kinds.Contains(kind) ||
                status is not ("" or "pending" or "approved" or "completed" or "rejected" or "cancelled") ||
                cursor != "" && !PageCursor.TryRead(Module, scope, cursor, out after))
                return message(400, "Check the filters and start again from the first page.");

            var query = from r in db.ChangeRequests.AsNoTracking()
                        join c in db.Customers on r.CustomerId equals c.Id
                        where c.Status == "active" && (customerId == null || c.Id == customerId)
                        select new { r, c.Name };
            if (kind != "") query = query.Where(x => x.r.Kind == kind);
            if (search != "") query = query.Where(x => x.Name.ToLower().Contains(search) ||
                x.r.SubjectAddress.Contains(search) || (x.r.SubjectName ?? "").ToLower().Contains(search) ||
                (x.r.ContainerAddress ?? "").Contains(search) || (x.r.ContainerName ?? "").ToLower().Contains(search) ||
                (x.r.ProductTitle ?? "").ToLower().Contains(search));
            var token = http.RequestAborted;
            var checkAuthors = scope.IsPartnerUser && !await http.RequestServices.GetRequiredService<ICustomerAccessHold>().IsHeldAsync(token);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var counts = await query.GroupBy(x => x.r.Status).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, token);
            counts["all"] = counts.Values.Sum();
            foreach (var key in new[] { "pending", "approved", "completed", "rejected", "cancelled" })
                counts.TryAdd(key, 0);
            if (status != "") query = query.Where(x => x.r.Status == status);
            if (after != null) query = query.Where(x => x.r.CreatedAt < after.CreatedAt ||
                x.r.CreatedAt == after.CreatedAt && x.r.Id.CompareTo(after.Id) < 0);
            var rows = await query.OrderByDescending(x => x.r.CreatedAt).ThenByDescending(x => x.r.Id)
                .Take(51).Select(x => new
                {
                    x.r, x.Name,
                    createdByName = db.Users.Where(u => u.Id == x.r.CreatedByUserId && u.CustomerId == x.r.CustomerId &&
                        u.DisplayName.Trim() != "").Select(u => u.DisplayName).FirstOrDefault(),
                    decidedByName = scope.IsPartnerUser ? db.Users.Where(u => u.Id == x.r.DecidedBy && u.CustomerId == null &&
                        u.DisplayName.Trim() != "").Select(u => u.DisplayName).FirstOrDefault() : null,
                    completedByName = scope.IsPartnerUser ? db.Users.Where(u => u.Id == x.r.CompletedBy && u.CustomerId == null &&
                        u.DisplayName.Trim() != "").Select(u => u.DisplayName).FirstOrDefault() : null
                }).ToListAsync(token);
            var authors = new HashSet<(Guid Customer, Guid User)>();
            if (checkAuthors && rows.Count > 0)
            {
                var ids = rows.Select(x => x.r.CreatedByUserId).Distinct().ToArray();
                var candidates = await (from i in db.CustomerIdentities
                                        join u in db.Users on i.UserId equals u.Id
                                        join c in db.Customers on i.CustomerId equals c.Id
                                        where ids.Contains(u.Id) && u.CustomerId == c.Id && c.Status == "active" &&
                                            !c.AccessHold && c.PortalSignInEnabled && i.Status == IdentityState.Approved && i.MayRequestChanges
                                        select new { c.Id, c.TenantId, c.AllowedModules, c.DisabledModules, i.Role,
                                            Tenant = i.TenantId, i.ObjectId, User = u.Id, u.HomeTenantId, u.EntraOid }).ToListAsync(token);
                var uniqueTenants = (await db.Customers.Select(c => c.TenantId).ToListAsync(token))
                    .Select(id => Guid.TryParse(id, out var tenant) ? tenant : Guid.Empty)
                    .GroupBy(id => id).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
                foreach (var a in candidates)
                    if (IdentityStates.IsAssignable(a.Role) && Guid.TryParse(a.TenantId, out var tenant) && tenant == a.Tenant && uniqueTenants.Contains(tenant) &&
                        a.HomeTenantId == tenant.ToString() && a.EntraOid == a.ObjectId.ToString() &&
                        a.AllowedModules.Contains(Module, StringComparer.OrdinalIgnoreCase) &&
                        !a.DisabledModules.Contains(Module, StringComparer.OrdinalIgnoreCase))
                        authors.Add((a.Id, a.User));
            }
            await tx.CommitAsync(token);
            var nextCursor = PageCursor.Write(Module, scope, rows.Count > 50 ? new Position(rows[49].r.CreatedAt, rows[49].r.Id) : null);
            var items = rows.Take(50).Select(x => new
            {
                x.r.Id, x.r.CustomerId, customerName = x.Name, x.r.CreatedByUserId, x.createdByName, x.decidedByName, x.completedByName,
                x.r.Kind, x.r.Status,
                x.r.SubjectAddress, x.r.SubjectName, x.r.ContainerAddress, x.r.ContainerName, x.r.ProductId, x.r.ProductTitle,
                x.r.Note, x.r.DecidedBy, x.r.DecidedAt, x.r.Reason, x.r.CompletedBy, x.r.CompletedAt, x.r.Confirmed,
                x.r.CreatedAt, x.r.UpdatedAt, checklist = AccountRequestPolicy.Checklist(x.r.Kind)
            });
            if (!scope.IsPartnerUser) return Results.Ok(new { items, counts, nextCursor });
            var adminItems = items.Select(item => new
            {
                item.Id, item.CustomerId, item.customerName, item.CreatedByUserId, item.createdByName, item.decidedByName,
                item.completedByName, item.Kind, item.Status, item.SubjectAddress, item.SubjectName, item.ContainerAddress,
                item.ContainerName, item.ProductId, item.ProductTitle, item.Note, item.DecidedBy, item.DecidedAt, item.Reason,
                item.CompletedBy, item.CompletedAt, item.Confirmed, item.CreatedAt, item.UpdatedAt, item.checklist,
                authorCanRequest = authors.Contains((item.CustomerId, item.CreatedByUserId))
            });
            return Results.Ok(new { items = adminItems, counts, nextCursor });
        }

        async Task<IResult> Submit(Guid customerId, Create input, HttpContext http, PlatformDbContext db, IAuditService audit)
        {
            var token = http.RequestAborted;
            var actor = http.GetRequiredResolvedRequestContext();
            var kind = input.Kind;
            var subject = input.SubjectAddress?.Trim().ToLowerInvariant();
            var container = input.ContainerAddress?.Trim().ToLowerInvariant();
            var named = kind is "create_user" or "create_shared_mailbox";
            var group = kind == "create_distribution_group";
            var license = kind is "assign_license" or "remove_license";
            if (input.ClientKey == Guid.Empty || kind == null || !AccountRequestPolicy.Kinds.Contains(kind) ||
                !AccountRequestPolicy.ValidAddress(subject) || !Name(input.SubjectName, named) || !Name(input.ContainerName, group) ||
                (kind.Contains("group") || kind.Contains("mailbox_member") ? !AccountRequestPolicy.ValidAddress(container) : container != null) ||
                subject == container || (license ? input.ProductId is not { Length: > 0 and <= 256 } : input.ProductId != null) ||
                !Text(input.Note) || named && AccountRequestPolicy.Reserved(subject!) || group && AccountRequestPolicy.Reserved(container!))
                return message(400, "Check the kind, addresses, names and product. Use at most 500 characters for notes and never enter passwords.");

            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await Lock(db, customerId, http, true)) return Denied();
            var previous = await db.ChangeRequests.SingleOrDefaultAsync(r => r.CustomerId == customerId && r.ClientKey == input.ClientKey, token);
            if (previous != null)
                return previous.CreatedByUserId == actor.UserId && previous.Kind == kind && previous.SubjectAddress == subject &&
                    previous.SubjectName == input.SubjectName?.Trim() && previous.ContainerAddress == container &&
                    previous.ContainerName == input.ContainerName?.Trim() && previous.ProductId == input.ProductId &&
                    previous.Note == input.Note?.Trim() ? Results.Ok(new { previous.Id, previous.Status }) : Conflict();
            // A retry after staff deleted the row must not reopen it.
            var deleted = System.Text.Json.JsonSerializer.Serialize(new { input.ClientKey, action = "delete" });
            if (await db.AuditEvents.AnyAsync(e => e.CustomerId == customerId && e.Action == "change_request.changed" &&
                EF.Functions.JsonContains(e.Detail!, deleted), token)) return Conflict();
            if (await db.ChangeRequests.CountAsync(r => r.CustomerId == customerId &&
                (r.Status == "pending" || r.Status == "approved"), token) >= 100)
                return message(409, "This customer has 100 open requests. Close an open request before submitting another.");
            var product = license ? (await LicenseCommerceService.ChangeProductsAsync(db, customerId, token))
                .SingleOrDefault(p => p.ProductId == input.ProductId) : null;
            if (license && product == null) return message(400, "Choose a product from the current list of active seat subscriptions.");
            var now = DateTimeOffset.UtcNow;
            var row = new ChangeRequest
            {
                Id = Guid.NewGuid(), CustomerId = customerId, CreatedByUserId = actor.UserId, ClientKey = input.ClientKey,
                Kind = kind, Status = "pending", SubjectAddress = subject!, SubjectName = input.SubjectName?.Trim(),
                ContainerAddress = container, ContainerName = input.ContainerName?.Trim(), Note = input.Note?.Trim(),
                ProductId = product?.ProductId, ProductTitle = product?.ProductTitle, CreatedAt = now, UpdatedAt = now
            };
            // The customer lock serializes submissions. Avoid logging a database error for normal conflicts.
            // The partial unique index remains authoritative for any other writer.
            var target = kind switch
            {
                "create_user" or "create_shared_mailbox" => $"create:{subject}",
                "create_distribution_group" => $"create:{container}",
                "disable_user" or "enable_user" => $"login:{subject}",
                "assign_license" or "remove_license" => $"license:{subject}:{input.ProductId!.ToLowerInvariant()}",
                _ => $"{kind[(kind.IndexOf('_') + 1)..].Replace('_', ':')}:{container}:{subject}"
            };
            if (await db.ChangeRequests.AnyAsync(r => r.CustomerId == customerId &&
                (r.Status == "pending" || r.Status == "approved") && EF.Property<string>(r, "target") == target, token))
                return Conflict();
            db.Add(row);
            try { await Save(audit, row, actor.UserId, "create", token); }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505", TableName: "change_requests" })
            {
                return Conflict();
            }
            await tx.CommitAsync(token);
            return Results.Ok(new { row.Id, row.Status });
        }

        async Task<IResult> Change(Guid customerId, Guid id, HttpContext http, PlatformDbContext db, IAuditService audit,
            string action, string? reason = null, string[]? confirmed = null, string? expectedStatus = null)
        {
            var token = http.RequestAborted;
            var user = http.GetRequiredResolvedRequestContext().UserId;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await Lock(db, customerId, http, action == "withdraw"))
                return action == "withdraw" ? Denied() :
                    message(403, "This customer is suspended. Reactivate it before changing its requests.");
            var row = await db.ChangeRequests.SingleOrDefaultAsync(r => r.CustomerId == customerId && r.Id == id, token);
            if (row == null) return message(404, "Request not found. Refresh the list.");
            var now = DateTimeOffset.UtcNow;
            if (expectedStatus != null && expectedStatus != row.Status)
                return message(409, "The request status changed. Refresh the list and review it before deciding.");
            switch (action)
            {
                case "withdraw" when row.Status == "pending":
                    if (row.CreatedByUserId != user) return Denied();
                    row.Status = "cancelled";
                    break;
                case "delete" when row.Status is "pending" or "rejected" or "cancelled":
                    db.Remove(row);
                    break;
                case "approve" when row.Status == "pending":
                case "reject" when row.Status is "pending" or "approved":
                    if (!Text(reason) || (action == "reject" ? string.IsNullOrWhiteSpace(reason) : reason != null))
                        return message(400, "Give a reason of up to 500 characters only when rejecting a request.");
                    row.Reason = reason?.Trim();
                    row.DecidedAt = now;
                    row.DecidedBy = user;
                    row.Status = action == "approve" ? "approved" : "rejected";
                    break;
                case "complete" when row.Status == "approved":
                    var codes = AccountRequestPolicy.Checklist(row.Kind).Select(c => c.Code).ToArray();
                    if (confirmed == null || confirmed.Length != codes.Length || !codes.ToHashSet().SetEquals(confirmed))
                        return message(400, "Review and confirm every checklist item before completing the request.");
                    row.Confirmed = codes;
                    row.CompletedAt = now;
                    row.CompletedBy = user;
                    row.Status = "completed";
                    break;
                default: return Conflict();
            }
            row.UpdatedAt = now;
            await Save(audit, row, user, action, token);
            await tx.CommitAsync(token);
            return Results.NoContent();
        }
    }

    private static bool Name(string? value, bool required) => required
        ? AccountRequestPolicy.ValidName(value) : value == null;
    private static bool Text(string? value) => value == null || value.Length <= 500 &&
        !value.Any(c => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\u061C' ||
            char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    private static async Task<bool> Lock(PlatformDbContext db, Guid customerId, HttpContext http, bool portal)
    {
        var token = http.RequestAborted;
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {customerId} FOR NO KEY UPDATE", token);
        if (!portal) return await db.Customers.AnyAsync(c => c.Id == customerId && c.Status == "active", token);
        // Re-check after waiting for any concurrent change to the grant, customer or module.
        var facts = await http.Identities().ReadAsync(http.Features.Get<CustomerPerson>()!, token);
        return facts is { MayRequestChanges: true } && IdentityStates.RoleOf(facts) != null &&
            facts.CustomerId == customerId && facts.UserId == http.GetRequiredResolvedRequestContext().UserId &&
            facts.Modules.Contains(Module, StringComparer.OrdinalIgnoreCase);
    }

    private static Task Save(IAuditService audit, ChangeRequest row, Guid user, string action, CancellationToken token) =>
        audit.WriteAsync(row.CustomerId, user, "change_request.changed", "change_request", row.Id, "success",
            new { action, row.ClientKey, row.Kind, row.Status, row.Confirmed }, token);
}

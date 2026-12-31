using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;
using Platform.Devices.Modules.Autopilot;

namespace Platform.API.Routes;

internal static class EndServiceRoutes
{
    private const string Confirm = "customer.end_service.confirmed", Undo = "customer.end_service.undone";
    private static readonly string[] Steps = ["subscriptions", "azure", "gdap", "reseller", "consent", "guests"];
    private sealed record Decision(string? Step, bool? Confirmed, Guid? Revision);

    private static IQueryable<AuditEvent> History(PlatformDbContext db, Guid id) =>
        db.AuditEvents.AsNoTracking().Where(e => e.CustomerId == id && e.TargetId == id && e.Result == "success" &&
            (e.Action == Confirm || e.Action == Undo) && Steps.Contains(e.TargetType!) &&
            !db.AuditEvents.Any(r => r.CustomerId == id && r.Action == "customer.reactivated" &&
                r.Result == "success" && r.CreatedAt > e.CreatedAt));

    private static void LogFailure(HttpContext http, string check, Exception error) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("EndService")
            .LogWarning("End service check {Check} failed ({ExceptionType}).", check, error.GetType().Name);

    internal static void MapEndServiceRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        var group = app.MapGroup("/api/v1/admin/customers/{customerId:guid}/end-service")
            .RequireAuthorization().RequireCustomerScope().WithMetadata(new FlytimpRoutes.NoStore());
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            if (!actor.IsPartnerUser || !actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "Only partner administrators can review the end of service.");
            try { return await next(context); }
            catch (Exception error) when (!http.RequestAborted.IsCancellationRequested)
            {
                LogFailure(http, HttpMethods.IsPost(http.Request.Method) ? "confirmation" : "customer", error);
                return jsonMessage(503, "Could not check the end of service. Refresh the checklist before trying again.");
            }
        });

        IResult Missing() => jsonMessage(404, "Customer not found. Choose another customer.");
        group.MapGet("", async (Guid customerId, HttpContext http, PlatformDbContext db, ICustomerAdminService customers, CancellationToken token) =>
        {
            var customer = await db.Customers.AsNoTracking().Where(c => c.Id == customerId).Select(c => new
            {
                c.Id, c.Status, c.PortalSignInEnabled, c.AccessHold, c.LicensesSyncEnabled, c.AutopilotPartnerCenterSyncEnabled,
                c.LicensesLastSyncSuccessAt, c.LicensesLastSyncStatus, accountingLinked = c.AccountingNumber != null,
                c.LicensesCommerceMode, c.AllowedModules
            }).SingleOrDefaultAsync(token);
            if (customer == null) return Missing();

            // Each check reads local evidence independently. A failed read must never look like an empty list.
            async Task<object?> Check<T>(string name, Func<Task<T>> read)
            {
                try { return await read(); }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    LogFailure(http, name, error);
                    return null;
                }
            }

            var now = DateTimeOffset.UtcNow;
            var today = SubscriptionDates.LocalDate(now);
            var requests = await Check("requests", async () =>
            {
                var counts = await db.LicenseCommerceActions.Where(a => a.CustomerId == customerId)
                    .GroupBy(a => a.Status).Select(g => new { status = g.Key, count = g.Count() }).ToListAsync(token);
                var waiting = counts.Where(x => LicenseRequestPolicy.WaitingStates.Contains(x.status)).Sum(x => x.count);
                var approved = counts.Where(x => x.status is "approved" or "renewal_approved").Sum(x => x.count);
                var other = counts.Where(x => x.status is not ("executed" or "rejected" or "cancelled")).Sum(x => x.count) - waiting - approved;
                return new { waiting, approved, other };
            });
            var changes = await Check("changes", () => db.ChangeRequests.CountAsync(r => r.CustomerId == customerId &&
                (r.Status == "pending" || r.Status == "approved"), token));
            var quotations = await Check("quotations", () => db.Quotations.CountAsync(q => q.CustomerId == customerId && q.ConvertedAt == null &&
                (q.Status == "draft" || (q.ValidUntil >= today && (q.Status == "sent" || q.Status == "accepted"))), token));
            var operations = await Check("operations", async () =>
            {
                var (running, unknown) = await DeviceOperationReader.CountForSwitchAsync(db, token, customerId);
                return new { running, unknown };
            });
            var devices = await Check("devices", async () =>
            {
                var item = await customers.SelectedCustomerAsync(customerId, token);
                return item == null ? null : new { syncedAt = item.AutopilotPartnerCenterLastSyncedAt,
                    failedAt = item.AutopilotPartnerCenterLastFailedAt };
            });
            var subscriptions = await Check("subscriptions", async () =>
            {
                var rows = await db.LicenseSubscriptions.Where(s => s.CustomerId == customerId)
                    .OrderBy(s => s.CommitmentEndAt).ThenBy(s => s.Id)
                    .Select(s => new { s.FriendlyName, s.SkuPartNumber, s.Status, s.LastSeenAt, s.CommitmentEndAt }).ToListAsync(token);
                var sync = customer.LicensesLastSyncSuccessAt;
                var uncertain = rows.Count(s => s.Status?.Trim().ToLowerInvariant() switch
                {
                    "deleted" => false,
                    null or "" or "unknown" or LicenseRequestPolicy.NotReturnedStatus => true,
                    _ => s.LastSeenAt != sync
                });
                var current = RenewalWorkflow.Fresh(sync, now) && customer.LicensesLastSyncStatus is not ("failed" or "error") && uncertain == 0;
                var active = rows.Where(s => string.Equals(s.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase))
                    .Select(s => new { name = s.FriendlyName ?? s.SkuPartNumber ?? "Subscription", s.CommitmentEndAt });
                return new { current, uncertain, active };
            });
            var people = await Check("people", async () =>
            {
                var identities = (await SignInAccounts.IdentitiesAsync(db, token)).TagWith("End service")
                    .Where(i => i.CustomerId == customerId);
                return new { approved = await identities.CountAsync(i => i.Status == IdentityState.Approved, token),
                    pending = await identities.CountAsync(i => i.Status == IdentityState.Pending, token) };
            });
            var webhooks = await Check("webhooks", async () =>
            {
                var hooks = db.Webhooks.Where(h => h.Enabled && (h.ExpiresAt == null || h.ExpiresAt > now));
                return new { dedicated = await hooks.CountAsync(h => h.CustomerId == customerId, token),
                    shared = await hooks.CountAsync(h => h.CustomerId == null, token) };
            });
            var credentials = await Check("credentials", async () =>
            {
                var keys = db.CertificateCredentials.Where(k => k.RevokedAt == null && k.ExpiresAt > now &&
                    k.Actions.Any(a => IntegrationActions.Customer.Contains(a)) && (k.CustomerIds == null || k.CustomerIds.Contains(customerId)));
                return new { dedicated = await keys.CountAsync(k => k.CustomerIds != null && k.CustomerIds.Length == 1, token),
                    shared = await keys.CountAsync(k => k.CustomerIds == null || k.CustomerIds.Length > 1, token) };
            });
            var flytimp = await Check("flytimp", () => db.FlytimpLinks.AnyAsync(f => f.CustomerId == customerId, token));
            var azureCostMonths = await Check("azureCostMonths", () => db.AzureCosts.Where(c => c.CustomerId == customerId)
                .Select(c => c.SnapshotId).Distinct().CountAsync(token));
            var invoices = await Check("invoices", async () =>
            {
                var extra = (await PartnerInvoiceImport.Copies(db, token)).Keys.ToArray();
                return await db.Set<PartnerInvoiceLine>().Where(l => l.CustomerId == customerId &&
                    db.Set<PartnerInvoice>().Any(i => i.InvoiceNumber == l.InvoiceNumber && i.Complete && !extra.Contains(i.InvoiceNumber)))
                    .Select(l => l.InvoiceNumber).Distinct().CountAsync(token);
            });
            var confirmations = await Check("confirmations", () => History(db, customerId)
                .GroupBy(e => e.TargetType).Select(g => g.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
                    .Select(e => new { step = e.TargetType, revision = e.Id, confirmed = e.Action == Confirm, at = e.CreatedAt,
                        by = db.Users.Where(u => u.Id == e.UserId && u.CustomerId == null).Select(u => u.DisplayName).FirstOrDefault() })
                    .First()).ToListAsync(token));

            return Results.Ok(new { customer, checkedAt = now, requests, changes, quotations, operations, devices, subscriptions,
                people, webhooks, credentials, flytimp, azureCostMonths, invoices, confirmations });
        });

        group.MapPost("/confirmation", async (Guid customerId, Decision input, HttpContext http, PlatformDbContext db,
            IAuditService audit, CancellationToken token) =>
        {
            if (input.Step == null || !Steps.Contains(input.Step) || input.Confirmed == null)
                return jsonMessage(400, "Choose a listed step and confirm it or undo its confirmation.");

            // Serialise changes per customer. Even an undo has a revision, so stale tabs cannot overwrite it.
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            if (await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(token) == null) return Missing();
            var latest = await History(db, customerId).Where(e => e.TargetType == input.Step)
                .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).FirstOrDefaultAsync(token);
            if (input.Revision != latest?.Id || input.Confirmed == (latest?.Action == Confirm))
                return jsonMessage(409, "This confirmation has changed. Refresh the checklist and check it again.");

            await audit.WriteAsync(customerId, http.GetRequiredResolvedRequestContext().UserId,
                input.Confirmed.Value ? "customer.end_service.confirmed" : "customer.end_service.undone", input.Step, customerId, "success", new { input.Step }, token);
            await transaction.CommitAsync(token);
            return Results.Ok(new { input.Step, input.Confirmed });
        });
    }
}

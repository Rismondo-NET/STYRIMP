using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Services;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal static class SetupRoutes
{
    internal static bool? MissingExpiry(IReadOnlyList<ClientSecretMetadata> apps)
    {
        if (apps.Any(c => c.Configured && !c.Unreadable && c.ExpiresAt == null)) return true;
        return apps.Any(c => c.Unreadable) ? null : false;
    }

    /// <summary>Optional detail for the checklist. Each value is true or false for recorded evidence and null when it could not be read.</summary>
    private static async Task<object> FirstCustomerAsync(PlatformDbContext db, IConfiguration config, InventoryRefresh refresh,
        GeneralSettingsExchange exchange, bool? synced, CancellationToken token)
    {
        async Task<T?> Read<T>(Func<Task<T>> read) where T : struct
        {
            try { return await read(); }
            catch (Exception) when (!token.IsCancellationRequested) { return null; }
        }

        // Adding a customer starts with devices only. A recorded choice is a changed module list or extra modules at creation.
        var modulesChosen = await Read(() => db.Customers.AsNoTracking().TagWith("Partner setup")
            .AnyAsync(c => c.AllowedModules.Length > 1 || !c.AllowedModules.Contains("autopilot"), token));
        if (modulesChosen == false)
            modulesChosen = await Read(() => db.AuditEvents.TagWith("Partner setup").AnyAsync(e => e.Action == "customer.allowed_modules.updated", token));
        var pending = await Read(() => db.CustomerIdentities.TagWith("Partner setup").CountAsync(i => i.Status == IdentityState.Pending &&
            db.Customers.Any(c => c.Id == i.CustomerId && c.Status == "active"), token));

        string? state = null;
        DateTimeOffset? startedAt = null;
        Guid? startedFor = null;
        try
        {
            var marker = await db.AuditEvents.AsNoTracking().TagWith("Partner setup").Where(e => e.Action == FirstCustomerSync.Marker)
                .OrderBy(e => e.CreatedAt).Select(e => new { e.CustomerId, e.CreatedAt }).FirstOrDefaultAsync(token);
            if (marker == null) state = "none";
            else
            {
                startedAt = marker.CreatedAt;
                startedFor = marker.CustomerId;
                var devices = db.AuditEvents.TagWith("Partner setup").Where(e => e.CustomerId == marker.CustomerId && e.CreatedAt >= marker.CreatedAt);
                var failedAt = await devices.Where(e => e.Action == "autopilot.partner_center_sync.failed").MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);
                var doneAt = await devices.Where(e => e.Action == "autopilot.partner_center_sync.completed").MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);
                var licenses = await db.Customers.AsNoTracking().TagWith("Partner setup").Where(c => c.Id == marker.CustomerId)
                    .Select(c => new { c.LicensesLastSyncStatus, c.LicensesLastSyncAttemptAt }).SingleOrDefaultAsync(token);
                var failed = (failedAt != null && (doneAt == null || failedAt > doneAt)) ||
                    (licenses is { LicensesLastSyncStatus: "failed" } && licenses.LicensesLastSyncAttemptAt >= marker.CreatedAt);
                // A wait ends in a retry by itself, so it comes before a failure that the wait caused.
                state = synced == true ? "done" : refresh.WaitingUntil != null ? "waiting" : failed ? "failed" : "queued";
            }
        }
        catch (Exception) when (!token.IsCancellationRequested) { state = null; startedAt = null; startedFor = null; }

        bool? backupEnabled;
        try { backupEnabled = exchange.ReadBackups()?.Values.Enabled; }
        catch (Exception) when (!token.IsCancellationRequested) { backupEnabled = null; }
        return new { jobsEnabled = FirstCustomerSync.JobsEnabled(config), modulesChosen, pendingRequests = pending,
            sync = state == null ? null : new { state, customerId = startedFor, startedAt, waitUntil = state == "waiting" ? refresh.WaitingUntil : null }, backupEnabled };
    }

    internal static void MapSetupRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/admin/setup", async (HttpContext http, PlatformDbContext db,
            ClientSecretRotationService secrets, GeneralSettingsExchange exchange, CustomerDiscoveryCache discovery,
            InventoryRefresh refresh, IConfiguration config, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Results.Json(new { message = "Only partner administrators can check setup." }, statusCode: 403);

            // Keep independent checks readable when one source is unavailable. Never run two queries
            // concurrently on the request's DbContext or turn a cancelled request into a partial result.
            async Task<bool?> Check(Func<Task<bool>> read)
            {
                try { return await read(); }
                catch (Exception) when (!token.IsCancellationRequested) { return null; }
            }

            var customers = db.Customers.AsNoTracking().TagWith("Partner setup");
            var deviceReads = db.AuditEvents.Where(e => e.Action == "autopilot.partner_center_sync.completed" && e.Result == "success");
            var connected = discovery.HasSuccessfulRead ? true : await Check(() => customers.AnyAsync(c => c.PcLastVerifiedAt != null ||
                c.LicensesLastSyncSuccessAt != null || deviceReads.Any(e => e.CustomerId == c.Id), token));
            var customer = await Check(() => customers.AnyAsync(token));
            // One complete customer is enough, even after another tenant is added or restored.
            var synced = await Check(() => customers.AnyAsync(c =>
                (c.AllowedModules.Contains("autopilot") || c.AllowedModules.Contains("licenses") || c.AllowedModules.Contains("azure")) &&
                (!c.AllowedModules.Contains("autopilot") || deviceReads.Any(e => e.CustomerId == c.Id)) &&
                (!(c.AllowedModules.Contains("licenses") || c.AllowedModules.Contains("azure")) || c.LicensesLastSyncSuccessAt != null), token));
            var prices = await Check(() => db.PriceListUploads.TagWith("Partner setup").AnyAsync(p => p.Active && p.RowCount > 0, token));
            var configured = http.CustomerConfigured();
            var signIn = configured ? await Check(() => customers.AnyAsync(c => c.PortalSignInEnabled && c.Status == "active", token)) : false;
            var approved = await Check(() => db.CustomerIdentities.TagWith("Partner setup").AnyAsync(i => i.Status == IdentityState.Approved, token));
            // Setup asks whether backups work at all. An older last backup must not reopen the checklist.
            bool? backup;
            try
            {
                var now = DateTimeOffset.UtcNow;
                backup = exchange.ReadBackups()?.Backups.Any(b => b.Verified && b.At <= now);
            }
            catch (Exception) when (!token.IsCancellationRequested) { backup = null; }
            bool? missingExpiry;
            try { missingExpiry = MissingExpiry((await secrets.GetMetadataAsync(token)).Credentials); }
            catch (Exception) when (!token.IsCancellationRequested) { missingExpiry = null; }
            var first = await FirstCustomerAsync(db, config, refresh, exchange, synced, token);
            return Results.Ok(new { missingExpiry, connected, customer, synced, prices, backup, configured, signIn, approved, first });
        }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
    }
}

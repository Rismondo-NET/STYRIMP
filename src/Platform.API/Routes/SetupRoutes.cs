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

    /// <summary>
    /// Optional detail for the checklist. Each value is true or false for recorded evidence and null when it could not be read.
    /// The audit history has no index, so it is read only while setup is open or when the caller names the customer it just added.
    /// </summary>
    private static async Task<object> FirstCustomerAsync(PlatformDbContext db, IConfiguration config, InventoryRefresh refresh,
        GeneralSettingsExchange exchange, bool open, CancellationToken token)
    {
        async Task<T?> Read<T>(Func<Task<T>> read) where T : struct
        {
            try { return await read(); }
            catch (Exception) when (!token.IsCancellationRequested) { return null; }
        }

        var jobs = FirstCustomerSync.JobsEnabled(config);
        bool? modulesChosen = null;
        if (open)
        {
            // Adding a customer starts with devices only. A recorded choice is a changed module list or extra modules at creation.
            modulesChosen = await Read(() => db.Customers.AsNoTracking().TagWith("Partner setup")
                .AnyAsync(c => c.AllowedModules.Length > 1 || !c.AllowedModules.Contains("autopilot"), token));
            if (modulesChosen == false)
                modulesChosen = await Read(() => db.AuditEvents.TagWith("Partner setup").AnyAsync(e => e.Action == "customer.allowed_modules.updated", token));
        }
        var pending = await Read(() => db.CustomerIdentities.TagWith("Partner setup").CountAsync(i => i.Status == IdentityState.Pending &&
            db.Customers.Any(c => c.Id == i.CustomerId && c.Status == "active"), token));

        // Installation-wide, so a page that shows one customer never calls the others suspended.
        var activeCustomers = await Read(() => db.Customers.AsNoTracking().TagWith("Partner setup").CountAsync(c => c.Status == "active", token));

        object? sync = null;
        if (open) sync = await SyncStateAsync(db, refresh, jobs, token);

        bool? backupEnabled;
        try { backupEnabled = exchange.ReadBackups()?.Values.Enabled; }
        catch (Exception) when (!token.IsCancellationRequested) { backupEnabled = null; }
        return new { jobsEnabled = jobs, modulesChosen, pendingRequests = pending, activeCustomers, sync, backupEnabled };
    }

    /// <summary>How long a marker without an outcome event counts as still being queued.</summary>
    private static readonly TimeSpan OutcomeWait = TimeSpan.FromMinutes(1);

    /// <summary>Judges only the evidence of the customer the first read was queued for. Another customer's success proves nothing here.</summary>
    internal static async Task<object?> SyncStateAsync(PlatformDbContext db, InventoryRefresh refresh, bool jobsEnabled, CancellationToken token)
    {
        try
        {
            var marker = await db.AuditEvents.AsNoTracking().TagWith("Partner setup").Where(e => e.Action == FirstCustomerSync.Marker)
                .OrderBy(e => e.CreatedAt).Select(e => new { e.CustomerId, e.CreatedAt }).FirstOrDefaultAsync(token);
            var nothing = new { state = "none", reason = (string?)null, customerId = (Guid?)null, customerName = (string?)null, startedAt = (DateTimeOffset?)null, waitUntil = (DateTimeOffset?)null };
            if (marker?.CustomerId is not { } id) return nothing;

            var own = db.AuditEvents.TagWith("Partner setup").Where(e => e.CustomerId == id);
            var customer = await db.Customers.AsNoTracking().TagWith("Partner setup").Where(c => c.Id == id).Select(c => new
            {
                c.Name, c.Status, c.AllowedModules, c.AutopilotPartnerCenterSyncEnabled, c.LicensesSyncEnabled,
                c.LicensesLastSyncStatus, c.LicensesLastSyncAttemptAt, c.LicensesLastSyncSuccessAt
            }).SingleOrDefaultAsync(token);
            if (customer == null) return null;
            // The attempt records its outcome after the marker: queued or not queued. Without either it is still going or was cut off.
            var queuedAt = await own.Where(e => e.Action == FirstCustomerSync.Queued && e.CreatedAt >= marker.CreatedAt).MinAsync(e => (DateTimeOffset?)e.CreatedAt, token);
            var notQueued = await own.AnyAsync(e => e.Action == FirstCustomerSync.NotQueued && e.CreatedAt >= marker.CreatedAt, token);
            var failedAt = await own.Where(e => e.CreatedAt >= marker.CreatedAt && e.Action == "autopilot.partner_center_sync.failed").MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);
            var doneAt = await own.Where(e => e.Action == "autopilot.partner_center_sync.completed" && e.Result == "success").MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);

            var wantsDevices = customer.AllowedModules.Contains("autopilot");
            var wantsLicenses = customer.AllowedModules.Contains("licenses") || customer.AllowedModules.Contains("azure");
            var done = (wantsDevices || wantsLicenses) && (!wantsDevices || doneAt != null) && (!wantsLicenses || customer.LicensesLastSyncSuccessAt != null);
            // A suspended customer is not read, so nobody is sent there to sync. Setup continues with an active one.
            if (!done && customer.Status != "active") return nothing;
            var eligible = (wantsDevices && customer.AutopilotPartnerCenterSyncEnabled) || (customer.AllowedModules.Contains("licenses") && customer.LicensesSyncEnabled);
            var failed = (failedAt != null && (doneAt == null || failedAt > doneAt)) ||
                (customer is { LicensesLastSyncStatus: "failed" } && customer.LicensesLastSyncAttemptAt >= marker.CreatedAt);
            var now = DateTimeOffset.UtcNow;
            var wait = refresh.WaitingUntil;

            // Evidence of this customer comes first. Then what stops the read from ever happening, the wait, a failure,
            // a recorded refusal to queue it, and "queued" only for a short time, so it never stays on screen without a result.
            // The wait for an outcome counts from the marker. The late limit counts from the moment the jobs were queued.
            var (state, reason) = done ? ("done", null)
                : !jobsEnabled ? ("stalled", "jobs-off")
                : !eligible ? ("stalled", "nothing-on")
                : wait != null ? ("waiting", null)
                : failed ? ("failed", null)
                : notQueued ? ("failed", "not-queued")
                : queuedAt == null && now - marker.CreatedAt > OutcomeWait ? ("stalled", "unconfirmed")
                : queuedAt != null && now - queuedAt > TimeSpan.FromMinutes(30) ? ("stalled", "late")
                : ("queued", null);
            return new { state, reason, customerId = (Guid?)id, customerName = customer.Name, startedAt = (DateTimeOffset?)marker.CreatedAt, waitUntil = state == "waiting" ? wait : null };
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    /// <summary>The checklist is still open. Same rule as the one that closes it in the console.</summary>
    internal static bool IsOpen(bool? connected, bool? customer, bool? synced, bool? backup, bool? missingExpiry) =>
        missingExpiry == true || connected != true || customer != true || synced != true || backup != true;

    internal static void MapSetupRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/admin/setup", async (HttpContext http, PlatformDbContext db,
            ClientSecretRotationService secrets, GeneralSettingsExchange exchange, CustomerDiscoveryCache discovery,
            InventoryRefresh refresh, IConfiguration config, Guid? sync, CancellationToken token) =>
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
            // The audit history is scanned only while setup is open, or for the customer a page names after adding it.
            var open = IsOpen(connected, customer, synced, backup, missingExpiry) || sync != null;
            var first = await FirstCustomerAsync(db, config, refresh, exchange, open, token);
            return Results.Ok(new { missingExpiry, connected, customer, synced, prices, backup, configured, signIn, approved, first });
        }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
    }
}

using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Services;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.API.Routes;

internal static class SetupRoutes
{
    internal static bool? MissingExpiry(IReadOnlyList<ClientSecretMetadata> apps)
    {
        if (apps.Any(c => c.Configured && !c.Unreadable && c.ExpiresAt == null)) return true;
        return apps.Any(c => c.Unreadable) ? null : false;
    }

    internal static void MapSetupRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/admin/setup", async (HttpContext http, PlatformDbContext db,
            ClientSecretRotationService secrets, GeneralSettingsExchange exchange, CustomerDiscoveryCache discovery, CancellationToken token) =>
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
            return Results.Ok(new { missingExpiry, connected, customer, synced, prices, backup, configured, signIn, approved });
        }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
    }
}

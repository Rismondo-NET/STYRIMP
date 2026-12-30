using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.API.Routes;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;
using Platform.Devices.Modules.Autopilot;

namespace Platform.API.Services;

internal sealed class AppReplacementChecks(PlatformDbContext db, IHttpClientFactory clients,
    IConfiguration config, IServiceProvider services) : IAppReplacementChecks
{
    public async Task<AppImpact> ImpactAsync(string key, CancellationToken token)
    {
        if (key == ClientSecretKeys.AzureAd)
        {
            var tenant = config["AzureAd:TenantId"]?.ToLowerInvariant();
            // The staff table only records profile changes, not each sign-in.
            if (!Guid.TryParse(tenant, out var partner) || partner == Guid.Empty)
                throw new ClientSecretException("APP_CHECK_UNAVAILABLE", "Check the MSP directory before reviewing the replacement.");
            var home = partner.ToString();
            var eligible = IdentityAccessService.StaffProfiles(db, home);
            var profiles = await db.Users.Where(u => u.HomeTenantId == home)
                .OrderBy(u => u.DisplayName).ThenBy(u => u.Email)
                .Select(u => new { u.EntraOid, u.DisplayName, u.Email, Eligible = eligible.Any(p => p.Id == u.Id) })
                .ToListAsync(token);
            string[] LegacyNames(bool allowed) => profiles
                .Where(u => u.Eligible == allowed && !Guid.TryParse(u.EntraOid, out _))
                .Select(u => !string.IsNullOrWhiteSpace(u.DisplayName) ? u.DisplayName :
                    !string.IsNullOrWhiteSpace(u.Email) ? u.Email : "Unnamed staff account").ToArray();
            return new(0, Staff: profiles.Count(u => u.Eligible), LegacyStaff: LegacyNames(true),
                RestrictedLegacyStaff: LegacyNames(false));
        }
        if (key == ClientSecretKeys.Customer)
            return new(await db.Customers.CountAsync(c => c.PortalSignInEnabled, token),
                await (await SignInAccounts.ApprovedAsync(db, token)).CountAsync(token));
        var devices = await DeviceOperationReader.CountForSwitchAsync(db, token);
        return new(await db.Customers.CountAsync(token), DeviceOperations: devices.Running, UnknownDeviceOperations: devices.Unknown,
            Costs: await db.Set<AzureCostSync>().AnyAsync(s => s.Enabled, token),
            Invoices: await db.Set<PartnerInvoiceSync>().AnyAsync(s => s.Enabled, token));
    }

    public async Task CheckAsync(string key, Guid clientId, string value, AppImpact impact, CancellationToken token)
    {
        var validator = new ClientSecretValidator(clients, config);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var bearer = await validator.AcquireAsync(key, value, clientId, false, timeout.Token);
            if (key != ClientSecretKeys.PartnerCenter) return;
            await services.GetRequiredService<IPartnerCenterAdapter>().CheckAppAccessAsync(bearer, timeout.Token);
            if (impact.Costs == true || impact.Invoices == true)
                await validator.AcquireAsync(key, value, clientId, true, timeout.Token);
        }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_VALIDATION_FAILED")
        {
            throw new ClientSecretException(ex.Code,
                "Microsoft rejected the app credentials. Check the tenant, client ID and secret value, then try again.", ex.StatusCode);
        }
        catch (ClientSecretException) { throw; }
        catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new ClientSecretException("APP_CHECK_THROTTLED", "Partner Center is busy. Try again later.", 429)
                { RetryAfter = ex.RetryAfter };
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            throw new ClientSecretException("APP_CHECK_FAILED", "Could not verify access. Check the app permissions and try again.", 502);
        }
    }

    public async Task<IAsyncDisposable> GuardDevicesAsync(CancellationToken token)
    {
        var transaction = await db.Database.BeginTransactionAsync(token);
        try
        {
            // Hold new device checkpoints and removal requests only for the final count and rename.
            await db.Database.ExecuteSqlRawAsync(
                "LOCK TABLE autopilot_batches, autopilot_devices, audit_events IN SHARE MODE NOWAIT", token);
            if ((await DeviceOperationReader.CountForSwitchAsync(db, token)).Running != 0)
                throw new ClientSecretException("APP_DEVICES_BUSY",
                    "A device operation is running. Wait until it has finished, then switch again.", 409);
            return transaction;
        }
        catch (Exception ex)
        {
            await transaction.DisposeAsync();
            if (ex is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
                throw new ClientSecretException("APP_DEVICES_BUSY",
                    "Device activity is being updated. Nothing changed. Try again shortly.", 409);
            throw;
        }
    }
}

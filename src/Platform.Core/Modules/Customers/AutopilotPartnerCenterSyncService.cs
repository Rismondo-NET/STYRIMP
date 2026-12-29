using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

public interface IAutopilotPartnerCenterSyncService
{
    Task<CustomerAutopilotPartnerCenterSyncResult?> SyncCustomerAsync(Guid customerId, string trigger, Guid? actorUserId = null, CancellationToken cancellationToken = default);
    Task<int> SyncScheduledCustomersAsync(CancellationToken cancellationToken = default);
}

public sealed class AutopilotPartnerCenterSyncService(
    PlatformDbContext dbContext,
    IPartnerCenterAdapter partnerCenterAdapter,
    IAuditService auditService,
    InventoryRefresh refresh) : IAutopilotPartnerCenterSyncService
{
    public async Task<CustomerAutopilotPartnerCenterSyncResult?> SyncCustomerAsync(Guid customerId, string trigger, Guid? actorUserId = null, CancellationToken cancellationToken = default)
    {
        using var writer = trigger == "manual" ? await refresh.LockAsync(customerId, true, false, cancellationToken) : null;
        var customer = await dbContext.Customers
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer is null || !Eligible(customer, trigger))
        {
            return null;
        }

        try
        {
            var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
            var batches = await partnerCenterAdapter.GetDeviceBatchesAsync(partnerCenterCustomerId, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var discoveredDevices = new List<DiscoveredDeviceSnapshot>();

            foreach (var batch in batches)
            {
                var batchDevices = await partnerCenterAdapter.GetBatchDevicesAsync(partnerCenterCustomerId, batch.Id, cancellationToken);
                discoveredDevices.AddRange(batchDevices.Select(device => new DiscoveredDeviceSnapshot
                {
                    PartnerCenterDeviceId = device.Id,
                    DeviceGroupId = batch.Id,
                    DeviceGroupName = string.IsNullOrWhiteSpace(batch.Name) ? batch.Id : batch.Name!,
                    Serial = NormalizeOptional(device.SerialNumber),
                    Manufacturer = NormalizeOptional(device.OemManufacturerName),
                    Model = NormalizeOptional(device.ModelName),
                    WindowsProductId = NormalizeOptional(device.ProductKey),
                    HardwareHash = NormalizeOptional(device.HardwareHash),
                    UploadedBy = NormalizeOptional(device.UploadedBy),
                    UploadedDate = device.UploadedDate,
                    ProfileId = NormalizeOptional(device.ProfileId),
                    PolicyId = NormalizeOptional(device.PolicyId)
                }));
            }

            // Access can be withdrawn while the groups are read. The lock holds a later change back until this is stored.
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            await dbContext.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {customerId} FOR NO KEY UPDATE", cancellationToken);
            await dbContext.Entry(customer).ReloadAsync(cancellationToken);
            if (!Eligible(customer, trigger)) return null;

            var existingSnapshots = await dbContext.AutopilotPartnerCenterDevices
                .Where(device => device.CustomerId == customerId)
                .ToDictionaryAsync(device => device.PartnerCenterDeviceId, StringComparer.OrdinalIgnoreCase, cancellationToken);

            var changed = false;
            var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var device in discoveredDevices)
            {
                if (!seenDeviceIds.Add(device.PartnerCenterDeviceId))
                {
                    continue;
                }

                if (!existingSnapshots.TryGetValue(device.PartnerCenterDeviceId, out var snapshot))
                {
                    changed = true;
                    snapshot = new AutopilotPartnerCenterDevice
                    {
                        Id = Guid.NewGuid(),
                        CustomerId = customerId,
                        PartnerCenterDeviceId = device.PartnerCenterDeviceId,
                        CreatedAt = now
                    };

                    dbContext.AutopilotPartnerCenterDevices.Add(snapshot);
                    existingSnapshots[device.PartnerCenterDeviceId] = snapshot;
                }

                changed |= snapshot.DeviceGroupId != device.DeviceGroupId || snapshot.DeviceGroupName != device.DeviceGroupName ||
                    snapshot.ProfileId != device.ProfileId || snapshot.PolicyId != device.PolicyId || snapshot.Serial != device.Serial ||
                    snapshot.Manufacturer != device.Manufacturer || snapshot.Model != device.Model ||
                    snapshot.WindowsProductId != device.WindowsProductId || snapshot.HardwareHash != device.HardwareHash;
                snapshot.DeviceGroupId = device.DeviceGroupId;
                snapshot.DeviceGroupName = device.DeviceGroupName;
                snapshot.Serial = device.Serial;
                snapshot.Manufacturer = device.Manufacturer;
                snapshot.Model = device.Model;
                snapshot.WindowsProductId = device.WindowsProductId;
                snapshot.HardwareHash = device.HardwareHash;
                snapshot.UploadedBy = device.UploadedBy;
                snapshot.UploadedDate = device.UploadedDate;
                snapshot.ProfileId = device.ProfileId;
                snapshot.PolicyId = device.PolicyId;
                snapshot.SyncedAt = now;
                snapshot.UpdatedAt = now;
            }

            var staleSnapshots = existingSnapshots.Values
                .Where(device => !seenDeviceIds.Contains(device.PartnerCenterDeviceId))
                .ToArray();

            if (staleSnapshots.Length > 0)
            {
                dbContext.AutopilotPartnerCenterDevices.RemoveRange(staleSnapshots);
            }

            customer.UpdatedAt = now;

            var result = new CustomerAutopilotPartnerCenterSyncResult
            {
                CustomerId = customerId,
                Trigger = trigger,
                DeviceGroupCount = batches.Count,
                SyncedDeviceCount = seenDeviceIds.Count,
                RemovedDeviceCount = staleSnapshots.Length,
                SyncEligibleDeviceCount = discoveredDevices.Count(IsSyncEligible),
                CompletedAt = now
            };

            // Saves the device list together with its audit event.
            if (!await InventoryRefresh.ShouldAuditAsync(dbContext, customerId, "autopilot.partner_center_sync", true,
                    changed || staleSnapshots.Length > 0, trigger, cancellationToken))
                await dbContext.SaveChangesAsync(cancellationToken);
            else await auditService.WriteAsync(
                customerId,
                actorUserId,
                "autopilot.partner_center_sync.completed",
                "customer",
                customerId,
                "success",
                new
                {
                    trigger,
                    result.DeviceGroupCount,
                    result.SyncedDeviceCount,
                    result.RemovedDeviceCount,
                    result.SyncEligibleDeviceCount
                },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            refresh.Record(customerId, true, true);
            return result;
        }
        catch (Exception ex) when (PartnerCenterFailure.Is(ex, cancellationToken))
        {
            refresh.Record(customerId, true, false, ex);
            if (await InventoryRefresh.ShouldAuditAsync(dbContext, customerId, "autopilot.partner_center_sync", false, false, trigger, cancellationToken))
                await auditService.WriteAsync(
                    customerId,
                    actorUserId,
                    "autopilot.partner_center_sync.failed",
                    "customer",
                    customerId,
                    "failed",
                    new
                    {
                        trigger,
                        message = "Could not read the device inventory."
                    },
                    cancellationToken);

            throw;
        }
    }

    public async Task<int> SyncScheduledCustomersAsync(CancellationToken cancellationToken = default)
    {
        var eligible = dbContext.Customers
            .AsNoTracking()
            .Where(customer => customer.Status == "active"
                && customer.AutopilotPartnerCenterSyncEnabled
                && customer.AllowedModules.Contains("autopilot"));
        var customerIds = await eligible
            .OrderBy(customer => customer.Name)
            .Select(customer => customer.Id)
            .ToArrayAsync(cancellationToken);

        var budget = new WaitBudget(WaitBudget.Job);
        var synced = 0;
        var failed = false;
        foreach (var customerId in customerIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await refresh.RunAsync(customerId, true, RefreshReason.Scheduled, cancellationToken, budget);
            if (result.Outcome == "synced") synced++;
            if (result.Outcome == "failed") failed = true;
        }
        if (failed && synced == 0)
            throw new InvalidOperationException("The scheduled device sync could not refresh any customers.");

        return synced;
    }

    private static bool Eligible(Customer customer, string trigger) => trigger == "manual" ||
        (customer.Status == "active" && customer.AutopilotPartnerCenterSyncEnabled && customer.AllowedModules.Contains("autopilot"));

    private static string ResolvePartnerCenterCustomerId(Customer customer)
    {
        return !string.IsNullOrWhiteSpace(customer.PartnerCenterId)
            ? customer.PartnerCenterId
            : customer.TenantId;
    }

    private static bool IsSyncEligible(DiscoveredDeviceSnapshot device)
    {
        return !string.IsNullOrWhiteSpace(device.HardwareHash)
            || !string.IsNullOrWhiteSpace(device.WindowsProductId)
            || (!string.IsNullOrWhiteSpace(device.Serial)
                && !string.IsNullOrWhiteSpace(device.Manufacturer)
                && !string.IsNullOrWhiteSpace(device.Model));
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private sealed class DiscoveredDeviceSnapshot
    {
        public string PartnerCenterDeviceId { get; init; } = string.Empty;
        public string DeviceGroupId { get; init; } = string.Empty;
        public string DeviceGroupName { get; init; } = string.Empty;
        public string? Serial { get; init; }
        public string? Manufacturer { get; init; }
        public string? Model { get; init; }
        public string? WindowsProductId { get; init; }
        public string? HardwareHash { get; init; }
        public string? UploadedBy { get; init; }
        public DateTimeOffset? UploadedDate { get; init; }
        public string? ProfileId { get; init; }
        public string? PolicyId { get; init; }
    }
}

public sealed class SyncScheduledAutopilotPartnerCenterDevicesJob(IAutopilotPartnerCenterSyncService syncService)
{
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        return syncService.SyncScheduledCustomersAsync(cancellationToken);
    }
}

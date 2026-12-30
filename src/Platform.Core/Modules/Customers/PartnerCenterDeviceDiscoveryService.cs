using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.Customers;

public interface IPartnerCenterDeviceDiscoveryService
{
    Task<PartnerCenterDeviceBatchesResult?> GetDeviceBatchesAsync(Guid customerId, CancellationToken cancellationToken = default);
    Task<PartnerCenterDiscoveredDevicesResult?> GetDevicesAsync(Guid customerId, int limit = 50, string? cursor = null, CancellationToken cancellationToken = default);
}

public sealed class DeviceListExpiredException() : Exception("The device list expired. Refresh devices to load it again.");

public sealed class PartnerCenterDeviceDiscoveryService(
    PlatformDbContext dbContext,
    IPartnerCenterAdapter partnerCenterAdapter,
    IMemoryCache cache,
    ILogger<PartnerCenterDeviceDiscoveryService> logger) : IPartnerCenterDeviceDiscoveryService
{
    private const int MaxConcurrentBatchReads = 4;
    private static readonly TimeSpan ReadLifetime = TimeSpan.FromMinutes(2);

    // The customer is part of the key, so a cursor never opens the devices of another customer.
    private readonly record struct ReadKey(Guid CustomerId, Guid ReadId);

    public async Task<PartnerCenterDeviceBatchesResult?> GetDeviceBatchesAsync(Guid customerId, CancellationToken cancellationToken = default)
    {
        var customer = await dbContext.Customers
            .AsNoTracking()
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer is null)
        {
            return null;
        }

        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        var batches = await partnerCenterAdapter.GetDeviceBatchesAsync(partnerCenterCustomerId, cancellationToken);

        return new PartnerCenterDeviceBatchesResult
        {
            CustomerId = customer.Id,
            Items = batches,
            TotalCount = batches.Count
        };
    }

    public async Task<PartnerCenterDiscoveredDevicesResult?> GetDevicesAsync(Guid customerId, int limit = 50, string? cursor = null, CancellationToken cancellationToken = default)
    {
        var customer = await dbContext.Customers
            .AsNoTracking()
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer is null)
        {
            return null;
        }

        var sanitizedLimit = Math.Clamp(limit, 1, 200);
        var (offset, readId) = DecodeCursor(cursor);
        // Partner Center only returns whole groups. Later pages use the read of the first page while it is fresh.
        if (readId is { } id && cache.TryGetValue(new ReadKey(customer.Id, id), out PartnerCenterDiscoveredDevicesResult? held))
        {
            var next = PartnerCenterDeviceListBuilder.Page(held!, offset, sanitizedLimit, value => EncodeCursor(value, id));
            if (!next.HasMore)
            {
                cache.Remove(new ReadKey(customer.Id, id));
            }

            return next;
        }

        // A new read can have different rows at the same offset.
        if (offset > 0)
        {
            throw new DeviceListExpiredException();
        }

        var partnerCenterCustomerId = ResolvePartnerCenterCustomerId(customer);
        var batches = await partnerCenterAdapter.GetDeviceBatchesAsync(partnerCenterCustomerId, cancellationToken);

        if (batches.Count == 0)
        {
            return new PartnerCenterDiscoveredDevicesResult
            {
                BatchCount = 0,
                TotalCount = 0,
                Items = Array.Empty<PartnerCenterDiscoveredDeviceResult>(),
                HasMore = false,
                Message = PartnerCenterDeviceListBuilder.NoDevicesMessage
            };
        }

        var batchReads = await ReadBatchDevicesAsync(partnerCenterCustomerId, batches, cancellationToken);
        var unavailableBatchIds = batchReads
            .Where(read => read.Devices is null)
            .Select(read => read.Batch.Id)
            .ToArray();

        // A Device Group that Partner Center does not return is shown from the last sync instead of failing the whole list.
        var snapshots = unavailableBatchIds.Length == 0
            ? Array.Empty<AutopilotPartnerCenterDevice>()
            : await dbContext.AutopilotPartnerCenterDevices
                .AsNoTracking()
                .Where(device => device.CustomerId == customer.Id && unavailableBatchIds.Contains(device.DeviceGroupId))
                .ToArrayAsync(cancellationToken);

        var newId = Guid.NewGuid();
        // Hold the finished list. The provider answers also contain the hardware hashes, about 4 KB for each device.
        var list = PartnerCenterDeviceListBuilder.Build(batchReads, snapshots, 0, int.MaxValue, _ => string.Empty);
        var page = PartnerCenterDeviceListBuilder.Page(list, 0, sanitizedLimit, value => EncodeCursor(value, newId));
        if (page.HasMore)
        {
            cache.Set(new ReadKey(customer.Id, newId), list, ReadLifetime);
        }

        return page;
    }

    private async Task<PartnerCenterBatchDevicesRead[]> ReadBatchDevicesAsync(
        string partnerCenterCustomerId,
        IReadOnlyCollection<PartnerCenterDeviceBatchResult> batches,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(MaxConcurrentBatchReads);

        return await Task.WhenAll(batches.Select(async batch =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var devices = await partnerCenterAdapter.GetBatchDevicesAsync(partnerCenterCustomerId, batch.Id, cancellationToken);
                return new PartnerCenterBatchDevicesRead(batch, devices);
            }
            catch (Exception exception) when (IsUnavailableDeviceGroup(exception, cancellationToken))
            {
                logger.LogWarning("Partner Center did not return devices for Device Group {DeviceGroupId}.", batch.Id);
                return new PartnerCenterBatchDevicesRead(batch, null);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private static bool IsUnavailableDeviceGroup(Exception exception, CancellationToken cancellationToken)
    {
        return exception switch
        {
            PartnerCenterApiException providerException => IsUnavailableStatus(providerException.StatusCode),
            HttpRequestException networkException => IsUnavailableStatus(networkException.StatusCode),
            OperationCanceledException => !cancellationToken.IsCancellationRequested,
            _ => false
        };
    }

    private static bool IsUnavailableStatus(System.Net.HttpStatusCode? statusCode) =>
        statusCode is null
        || (int)statusCode >= 500
        || statusCode is System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests;

    private static string ResolvePartnerCenterCustomerId(Customer customer)
    {
        return !string.IsNullOrWhiteSpace(customer.PartnerCenterId)
            ? customer.PartnerCenterId
            : customer.TenantId;
    }

    private static (int Offset, Guid? ReadId) DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return (0, null);
        }

        try
        {
            var raw = Convert.FromBase64String(cursor);
            var parts = System.Text.Encoding.UTF8.GetString(raw).Split('.', 2);
            return int.TryParse(parts[0], out var value) && value >= 0
                ? (value, parts.Length == 2 && Guid.TryParseExact(parts[1], "N", out var readId) ? readId : null)
                : throw new ArgumentException("The supplied cursor is invalid.");
        }
        catch (FormatException)
        {
            throw new ArgumentException("The supplied cursor is invalid.");
        }
    }

    private static string EncodeCursor(int offset, Guid readId) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{offset}.{readId:N}")));
}

/// <summary>Partner Center devices of one Device Group; <c>Devices</c> is null when Partner Center did not return them.</summary>
public sealed record PartnerCenterBatchDevicesRead(
    PartnerCenterDeviceBatchResult Batch,
    IReadOnlyCollection<PartnerCenterBatchDeviceResult>? Devices);

public static class PartnerCenterDeviceListBuilder
{
    public const string NoDevicesMessage = "No Partner Center-visible Autopilot devices were returned. This proves either no devices were registered through Partner Center for this customer, or existing devices were registered through another portal and do not appear in Partner Center.";

    public static PartnerCenterDiscoveredDevicesResult Build(
        IReadOnlyCollection<PartnerCenterBatchDevicesRead> batchReads,
        IReadOnlyCollection<AutopilotPartnerCenterDevice> snapshots,
        int offset,
        int limit,
        Func<int, string> encodeCursor)
    {
        var devices = new List<PartnerCenterDiscoveredDeviceResult>();
        var unavailableGroups = new List<PartnerCenterUnavailableDeviceGroupResult>();
        var liveDeviceIds = batchReads
            .Where(read => read.Devices is not null)
            .SelectMany(read => read.Devices!)
            .Select(device => device.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var read in batchReads)
        {
            var batch = read.Batch;
            var batchName = string.IsNullOrWhiteSpace(batch.Name) ? batch.Id : batch.Name;

            if (read.Devices is not null)
            {
                devices.AddRange(read.Devices.Select(device => new PartnerCenterDiscoveredDeviceResult
                {
                    Id = device.Id,
                    SerialNumber = device.SerialNumber,
                    ProductKey = device.ProductKey,
                    ProductKeyPresent = device.ProductKeyPresent,
                    HardwareHashPresent = device.HardwareHashPresent,
                    ModelName = device.ModelName,
                    OemManufacturerName = device.OemManufacturerName,
                    UploadedBy = device.UploadedBy,
                    UploadedDate = device.UploadedDate,
                    ProfileId = device.ProfileId,
                    PolicyId = device.PolicyId,
                    BatchId = batch.Id,
                    BatchName = batchName,
                    BatchCreationDate = batch.CreationDate
                }));
                continue;
            }

            var batchSnapshots = snapshots
                .Where(snapshot => string.Equals(snapshot.DeviceGroupId, batch.Id, StringComparison.OrdinalIgnoreCase)
                    && !liveDeviceIds.Contains(snapshot.PartnerCenterDeviceId))
                .ToArray();

            devices.AddRange(batchSnapshots.Select(snapshot => new PartnerCenterDiscoveredDeviceResult
            {
                Id = snapshot.PartnerCenterDeviceId,
                SerialNumber = snapshot.Serial,
                ProductKey = snapshot.WindowsProductId,
                ProductKeyPresent = !string.IsNullOrWhiteSpace(snapshot.WindowsProductId),
                HardwareHashPresent = !string.IsNullOrWhiteSpace(snapshot.HardwareHash),
                ModelName = snapshot.Model,
                OemManufacturerName = snapshot.Manufacturer,
                UploadedBy = snapshot.UploadedBy,
                UploadedDate = snapshot.UploadedDate,
                ProfileId = snapshot.ProfileId,
                PolicyId = snapshot.PolicyId,
                BatchId = batch.Id,
                BatchName = batchName,
                BatchCreationDate = batch.CreationDate,
                SnapshotSyncedAt = snapshot.SyncedAt
            }));

            unavailableGroups.Add(new PartnerCenterUnavailableDeviceGroupResult
            {
                Id = batch.Id,
                Name = batchName,
                SnapshotDeviceCount = batchSnapshots.Length,
                SnapshotSyncedAt = batchSnapshots.Length == 0 ? null : batchSnapshots.Min(snapshot => snapshot.SyncedAt)
            });
        }

        var orderedDevices = devices
            .OrderByDescending(device => device.UploadedDate ?? DateTimeOffset.MinValue)
            .ThenBy(device => device.BatchId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Page(new PartnerCenterDiscoveredDevicesResult
        {
            BatchCount = batchReads.Count,
            TotalCount = orderedDevices.Length,
            Items = orderedDevices,
            UnavailableDeviceGroups = unavailableGroups,
            Message = unavailableGroups.Count > 0
                ? BuildUnavailableMessage(unavailableGroups)
                : orderedDevices.Length == 0 ? NoDevicesMessage : null
        }, offset, limit, encodeCursor);
    }

    /// <summary>One page of a complete list.</summary>
    public static PartnerCenterDiscoveredDevicesResult Page(PartnerCenterDiscoveredDevicesResult list, int offset, int limit, Func<int, string> encodeCursor)
    {
        var items = list.Items.Skip(offset).Take(limit).ToArray();
        var nextOffset = offset + items.Length;
        return new PartnerCenterDiscoveredDevicesResult
        {
            BatchCount = list.BatchCount,
            TotalCount = list.TotalCount,
            Items = items,
            HasMore = nextOffset < list.TotalCount,
            NextCursor = nextOffset < list.TotalCount ? encodeCursor(nextOffset) : null,
            UnavailableDeviceGroups = list.UnavailableDeviceGroups,
            Message = list.Message
        };
    }

    private static string BuildUnavailableMessage(IReadOnlyCollection<PartnerCenterUnavailableDeviceGroupResult> groups)
    {
        var label = groups.Count == 1 ? "Device Group" : "Device Groups";
        var names = string.Join(", ", groups.Select(group => group.Name));
        var withCopy = groups.Count(group => group.SnapshotDeviceCount > 0);
        var detail = withCopy == groups.Count
            ? "Their devices are shown from the last sync."
            : withCopy == 0
                ? "No synced copy exists for them yet."
                : "Devices are shown from the last sync where a synced copy exists.";

        return $"Partner Center did not return devices for {label} {names}. {detail} Refresh later to load current data.";
    }
}

public sealed class PartnerCenterDeviceBatchesResult
{
    public Guid CustomerId { get; init; }
    public int TotalCount { get; init; }
    public IReadOnlyCollection<PartnerCenterDeviceBatchResult> Items { get; init; } = Array.Empty<PartnerCenterDeviceBatchResult>();
}

public sealed class PartnerCenterDiscoveredDevicesResult
{
    public int BatchCount { get; init; }
    public int TotalCount { get; init; }
    public IReadOnlyCollection<PartnerCenterDiscoveredDeviceResult> Items { get; init; } = Array.Empty<PartnerCenterDiscoveredDeviceResult>();
    public string? NextCursor { get; init; }
    public bool HasMore { get; init; }
    public string? Message { get; init; }
    public IReadOnlyCollection<PartnerCenterUnavailableDeviceGroupResult> UnavailableDeviceGroups { get; init; } = Array.Empty<PartnerCenterUnavailableDeviceGroupResult>();
}

public sealed class PartnerCenterUnavailableDeviceGroupResult
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int SnapshotDeviceCount { get; init; }
    public DateTimeOffset? SnapshotSyncedAt { get; init; }
}

public sealed class PartnerCenterDiscoveredDeviceResult
{
    public string Id { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public string? ProductKey { get; init; }
    public bool ProductKeyPresent { get; init; }
    public bool HardwareHashPresent { get; init; }
    public string? ModelName { get; init; }
    public string? OemManufacturerName { get; init; }
    public string? UploadedBy { get; init; }
    public DateTimeOffset? UploadedDate { get; init; }
    public string? ProfileId { get; init; }
    public string? PolicyId { get; init; }
    public string BatchId { get; init; } = string.Empty;
    public string BatchName { get; init; } = string.Empty;
    public DateTimeOffset? BatchCreationDate { get; init; }
    public DateTimeOffset? SnapshotSyncedAt { get; init; }
}

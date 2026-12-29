using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class PartnerCenterDeviceListBuilderTests
{
    private static readonly DateTimeOffset SyncedAt = new(2026, 9, 29, 23, 2, 49, TimeSpan.Zero);

    [Fact]
    public void Build_UsesSyncedCopyForDeviceGroupThatPartnerCenterDidNotReturn()
    {
        var reads = new[]
        {
            Read("GRP1", Device("live-1", "SER-1")),
            new PartnerCenterBatchDevicesRead(Batch("GRP2"), null)
        };
        var snapshots = new[] { Snapshot("GRP2", "cached-1"), Snapshot("GRP2", "cached-2"), Snapshot("GRP3", "other") };

        var result = PartnerCenterDeviceListBuilder.Build(reads, snapshots, 0, 50, Encode);

        Assert.Equal(3, result.TotalCount);
        Assert.Null(result.Items.Single(device => device.Id == "live-1").SnapshotSyncedAt);
        Assert.All(result.Items.Where(device => device.BatchId == "GRP2"), device => Assert.Equal(SyncedAt, device.SnapshotSyncedAt));
        Assert.DoesNotContain(result.Items, device => device.Id == "other");

        var unavailable = Assert.Single(result.UnavailableDeviceGroups);
        Assert.Equal("GRP2", unavailable.Id);
        Assert.Equal(2, unavailable.SnapshotDeviceCount);
        Assert.Equal(SyncedAt, unavailable.SnapshotSyncedAt);
        Assert.Contains("Device Group GRP2", result.Message);
    }

    [Fact]
    public void Build_ReportsDeviceGroupWithoutSyncedCopy()
    {
        var reads = new[] { new PartnerCenterBatchDevicesRead(Batch("GRP1"), null) };

        var result = PartnerCenterDeviceListBuilder.Build(reads, Array.Empty<AutopilotPartnerCenterDevice>(), 0, 50, Encode);

        Assert.Empty(result.Items);
        var unavailable = Assert.Single(result.UnavailableDeviceGroups);
        Assert.Equal(0, unavailable.SnapshotDeviceCount);
        Assert.Null(unavailable.SnapshotSyncedAt);
        Assert.Contains("No synced copy exists", result.Message);
    }

    [Fact]
    public void Build_WithAllDeviceGroupsReturned_HasNoUnavailableGroups()
    {
        var reads = new[] { Read("GRP1", Device("live-1", "SER-1"), Device("live-2", "SER-2")) };

        var result = PartnerCenterDeviceListBuilder.Build(reads, Array.Empty<AutopilotPartnerCenterDevice>(), 0, 1, Encode);

        Assert.Empty(result.UnavailableDeviceGroups);
        Assert.Null(result.Message);
        Assert.Single(result.Items);
        Assert.True(result.HasMore);
        Assert.Equal(Encode(1), result.NextCursor);
    }

    [Fact]
    public void Build_PrefersLiveMembershipOverAnOlderSyncedGroup()
    {
        var reads = new[]
        {
            Read("CURRENT", Device("same-device", "SER-1")),
            new PartnerCenterBatchDevicesRead(Batch("OLDER"), null)
        };
        var snapshots = new[] { Snapshot("OLDER", "same-device"), Snapshot("OLDER", "cached-device") };

        var result = PartnerCenterDeviceListBuilder.Build(reads, snapshots, 0, 50, Encode);

        Assert.Equal(2, result.TotalCount);
        var current = Assert.Single(result.Items.Where(device => device.Id == "same-device"));
        Assert.Equal("CURRENT", current.BatchId);
        Assert.Null(current.SnapshotSyncedAt);
        Assert.Equal(1, Assert.Single(result.UnavailableDeviceGroups).SnapshotDeviceCount);
    }

    [Fact]
    public void Build_DoesNotRestoreRemovedDevicesFromAGroupReturnedEmpty()
    {
        var reads = new[] { Read("EMPTY") };

        var result = PartnerCenterDeviceListBuilder.Build(reads, new[] { Snapshot("EMPTY", "removed-device") }, 0, 50, Encode);

        Assert.Empty(result.Items);
        Assert.Empty(result.UnavailableDeviceGroups);
        Assert.Equal(0, result.TotalCount);
    }

    private static string Encode(int offset) => offset.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static PartnerCenterDeviceBatchResult Batch(string id) => new() { Id = id };

    private static PartnerCenterBatchDevicesRead Read(string batchId, params PartnerCenterBatchDeviceResult[] devices) =>
        new(Batch(batchId), devices);

    private static PartnerCenterBatchDeviceResult Device(string id, string serial) => new() { Id = id, SerialNumber = serial };

    private static AutopilotPartnerCenterDevice Snapshot(string deviceGroupId, string deviceId) => new()
    {
        Id = Guid.NewGuid(),
        CustomerId = Guid.NewGuid(),
        PartnerCenterDeviceId = deviceId,
        DeviceGroupId = deviceGroupId,
        DeviceGroupName = deviceGroupId,
        HardwareHash = "hash",
        SyncedAt = SyncedAt
    };
}

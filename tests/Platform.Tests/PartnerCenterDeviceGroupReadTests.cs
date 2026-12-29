using System.Net;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class PartnerCenterDeviceGroupReadTests
{
    [Fact]
    public async Task ReadBatchDevices_UsesUnavailableGroupForFinalProviderTimeout()
    {
        var result = await ReadWithFailure(new TaskCanceledException("Provider timeout"));

        Assert.Equal(2, result.Length);
        Assert.Null(result.Single(read => read.Batch.Id == "unavailable").Devices);
        Assert.Single(result.Single(read => read.Batch.Id == "live").Devices!);
    }

    [Fact]
    public async Task ReadBatchDevices_UsesUnavailableGroupForFinalNetworkFailure()
    {
        var result = await ReadWithFailure(new HttpRequestException("Provider unavailable"));

        Assert.Null(result.Single(read => read.Batch.Id == "unavailable").Devices);
        Assert.Single(result.Single(read => read.Batch.Id == "live").Devices!);
    }

    [Fact]
    public async Task ReadBatchDevices_UsesUnavailableGroupForProviderServerFailure()
    {
        var result = await ReadWithFailure(new PartnerCenterApiException("Provider unavailable", null, HttpStatusCode.BadGateway));

        Assert.Null(result.Single(read => read.Batch.Id == "unavailable").Devices);
    }

    [Fact]
    public async Task ReadBatchDevices_DoesNotHideAuthorizationFailure()
    {
        await Assert.ThrowsAsync<PartnerCenterAuthorizationException>(() =>
            ReadWithFailure(new PartnerCenterAuthorizationException("Authorization failed", null, HttpStatusCode.Forbidden)));
    }

    [Fact]
    public async Task ReadBatchDevices_DoesNotHideTokenEndpointAuthorizationFailure()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            ReadWithFailure(new HttpRequestException("Authorization failed", null, HttpStatusCode.Unauthorized)));
    }

    [Fact]
    public async Task ReadBatchDevices_DoesNotHideCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReadWithFailure(new OperationCanceledException(cancellation.Token), cancellation));
    }

    private static async Task<PartnerCenterBatchDevicesRead[]> ReadWithFailure(Exception failure, CancellationTokenSource? cancellation = null)
    {
        using var dbContext = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().Options);
        var adapter = DispatchProxy.Create<IPartnerCenterAdapter, DeviceReadAdapter>();
        var stub = (DeviceReadAdapter)adapter;
        stub.Failure = failure;
        stub.Cancellation = cancellation;
        var service = new PartnerCenterDeviceDiscoveryService(dbContext, adapter, new MemoryCache(new MemoryCacheOptions()), NullLogger<PartnerCenterDeviceDiscoveryService>.Instance);
        var readMethod = typeof(PartnerCenterDeviceDiscoveryService).GetMethod("ReadBatchDevicesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var batches = new[] { new PartnerCenterDeviceBatchResult { Id = "unavailable" }, new PartnerCenterDeviceBatchResult { Id = "live" } };
        var task = (Task<PartnerCenterBatchDevicesRead[]>)readMethod.Invoke(service, new object[] { "example-customer", batches, cancellation?.Token ?? CancellationToken.None })!;

        return await task;
    }

    public class DeviceReadAdapter : DispatchProxy
    {
        public Exception Failure { get; set; } = null!;
        public CancellationTokenSource? Cancellation { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IPartnerCenterAdapter.GetBatchDevicesAsync))
                throw new NotSupportedException();

            if ((string)args![1]! == "unavailable")
            {
                Cancellation?.Cancel();
                return Task.FromException<IReadOnlyCollection<PartnerCenterBatchDeviceResult>>(Failure);
            }

            return Task.FromResult<IReadOnlyCollection<PartnerCenterBatchDeviceResult>>(new[] { new PartnerCenterBatchDeviceResult { Id = "live-device" } });
        }
    }
}

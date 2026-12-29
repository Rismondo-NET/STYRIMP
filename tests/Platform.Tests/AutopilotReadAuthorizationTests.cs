using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class AutopilotReadAuthorizationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly Guid ExampleCustomerId = Guid.Parse("00000000-0000-0000-0000-000000000101");
    private static readonly string[] ReadRoutes = ["capabilities", "device-groups", "devices"];

    [Theory]
    [InlineData("Customer.Viewer")]
    [InlineData("Customer.DeviceOperator")]
    [InlineData("Customer.Admin")]
    public async Task AdminReadHandlers_RejectCustomerRolesBeforeDiscovery(string role)
    {
        var discovery = new RecordingDiscovery();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IPartnerCenterDeviceDiscoveryService>(discovery)));

        foreach (var route in ReadRoutes)
        {
            var context = await InvokeReadHandler(host.Services, route, role);
            Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        }
        Assert.Equal(0, discovery.Calls);
    }

    [Theory]
    [InlineData("Partner.Admin")]
    [InlineData("Partner.DeviceOperator")]
    public async Task AdminReadHandlers_AllowPartnerRoles(string role)
    {
        var discovery = new RecordingDiscovery();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IPartnerCenterDeviceDiscoveryService>(discovery)));

        foreach (var route in ReadRoutes)
        {
            var context = await InvokeReadHandler(host.Services, route, role);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        }
        Assert.Equal(2, discovery.Calls);
    }

    [Fact]
    public void CustomerReadRoutes_RequireCustomerScopeAndAutopilotModule()
    {
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(HttpMethods.Get) == true);
        foreach (var route in ReadRoutes)
        {
            var endpoint = endpoints.Single(endpoint => endpoint.RoutePattern.RawText ==
                "/api/v1/customers/{customerId:guid}/devices/autopilot/" + route);
            Assert.Equal("customerId", endpoint.Metadata.GetMetadata<RequireCustomerScopeMetadata>()?.RouteValueName);
            Assert.Equal("autopilot", endpoint.Metadata.GetMetadata<RequireModuleMetadata>()?.ModuleId);
        }
    }

    private static async Task<HttpContext> InvokeReadHandler(IServiceProvider services, string route, string role)
    {
        var endpoint = services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(HttpMethods.Get) == true)
            .Single(endpoint => endpoint.RoutePattern.RawText == "/api/v1/admin/customers/{customerId:guid}/devices/autopilot/" + route);
        using var scope = services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Get;
        context.Request.RouteValues["customerId"] = ExampleCustomerId.ToString();
        context.Response.Body = new MemoryStream();
        context.SetResolvedRequestContext(new ResolvedRequestContext
        {
            CustomerId = ExampleCustomerId,
            Roles = [role],
            IsPartnerUser = role.StartsWith("Partner.", StringComparison.Ordinal)
        });
        await endpoint.RequestDelegate!(context);
        return context;
    }
    private sealed class RecordingDiscovery : IPartnerCenterDeviceDiscoveryService
    {
        public int Calls { get; private set; }

        public Task<PartnerCenterDeviceBatchesResult?> GetDeviceBatchesAsync(Guid customerId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<PartnerCenterDeviceBatchesResult?>(new PartnerCenterDeviceBatchesResult { CustomerId = customerId });
        }

        public Task<PartnerCenterDiscoveredDevicesResult?> GetDevicesAsync(Guid customerId, int limit = 50, string? cursor = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<PartnerCenterDiscoveredDevicesResult?>(new PartnerCenterDiscoveredDevicesResult());
        }
    }
}

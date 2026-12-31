using Platform.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Platform.Tests;

/// <summary>
/// Customer isolation is enforced by the request-context middleware, but only for endpoints that carry
/// <see cref="RequireCustomerScopeMetadata"/>. These tests fail when a route is added without that metadata.
/// Partner console routes (/api/v1/admin/...) are exempt from customer scope by design; their handlers
/// reject non-partner roles, which this metadata test cannot observe.
/// </summary>
public sealed class RouteIsolationTests : IClassFixture<ApiFactory>
{
    [Theory]
    [InlineData("page")]
    [InlineData("lookup")]
    [InlineData("ownership")]
    [InlineData("seat-comparison")]
    public void Subscription_reads_are_never_shared_with_device_operators(string operation)
    {
        foreach (var prefix in new[] { "", "admin/" })
        {
            var route = Assert.Single(_endpoints, e => RoutePattern(e) == $"/api/v1/{prefix}customers/{{customerId:guid}}/licenses/subscriptions/{operation}");
            Assert.Null(route.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>());
        }
    }

    [Theory]
    [InlineData("GET /api/v1/admin/customer-sign-in/guests")]
    [InlineData("POST /api/v1/admin/customer-sign-in/{customerId:guid}/guests/{userId:guid}")]
    public void Guest_administration_requires_a_resolved_staff_session(string path)
    {
        var route = Assert.Single(_endpoints, e => Describe(e) == path);
        Assert.NotNull(route.Metadata.GetMetadata<IAuthorizeData>());
        Assert.Null(route.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>());
        Assert.Null(route.Metadata.GetMetadata<SkipResolvedRequestContextMetadata>());
    }

    [Fact]
    public void Staff_and_customer_routes_always_resolve_the_request_context()
    {
        foreach (var endpoint in _endpoints)
        {
            var path = RoutePattern(endpoint);
            if (path.StartsWith("/api/v1/admin/", StringComparison.Ordinal) ||
                path.StartsWith("/api/admin/", StringComparison.Ordinal) ||
                path.StartsWith(CustomerRoutePrefix, StringComparison.Ordinal))
                Assert.Null(endpoint.Metadata.GetMetadata<SkipResolvedRequestContextMetadata>());
        }
    }

    [Fact]
    public void Partner_invoice_endpoints_require_a_resolved_administrator_session()
    {
        var endpoints = _endpoints.Where(e => RoutePattern(e).StartsWith("/api/v1/admin/billing/partner-invoices", StringComparison.Ordinal)).ToArray();
        Assert.Equal(9, endpoints.Length);
        Assert.All(endpoints, e =>
        {
            Assert.NotNull(e.Metadata.GetMetadata<IAuthorizeData>());
            Assert.Null(e.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>());
            Assert.Null(e.Metadata.GetMetadata<SkipResolvedRequestContextMetadata>());
            Assert.Null(e.Metadata.GetMetadata<OpenToCustomersMetadata>());
        });
    }

    [Fact]
    public void Change_requests_require_the_dedicated_module_and_separate_staff_routes()
    {
        var routes = _endpoints.Where(e => RoutePattern(e).Contains("/change-requests")).ToArray();
        Assert.Equal(9, routes.Length);
        var preview = Assert.Single(routes, route => RoutePattern(route).EndsWith("/preview", StringComparison.Ordinal));
        Assert.Equal("GET /api/v1/admin/customers/{customerId:guid}/change-requests/{id:guid}/preview", Describe(preview));
        Assert.NotNull(preview.Metadata.GetMetadata<IAuthorizeData>());
        foreach (var route in routes)
        {
            Assert.Null(route.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>());
            if (RoutePattern(route).StartsWith(CustomerRoutePrefix, StringComparison.Ordinal))
                Assert.Equal("change-requests", route.Metadata.GetMetadata<RequireModuleMetadata>()?.ModuleId);
            else Assert.Null(route.Metadata.GetMetadata<OpenToCustomersMetadata>());
        }
    }

    private const string CustomerRoutePrefix = "/api/v1/customers/";

    // Endpoints that are intentionally reachable without a signed-in user.
    private static readonly HashSet<string> AnonymousRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        "/health",
        "/health/ready",
        "/api/v1/devices/autopilot/template",
    };

    private readonly IReadOnlyList<RouteEndpoint> _endpoints;

    public RouteIsolationTests(ApiFactory factory)
    {
        _endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .ToList();
    }

    [Fact]
    public void Api_has_customer_scoped_routes()
    {
        Assert.Contains(_endpoints, endpoint => RoutePattern(endpoint).StartsWith(CustomerRoutePrefix, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Every_customer_route_requires_customer_scope()
    {
        var unscoped = _endpoints
            .Where(endpoint => RoutePattern(endpoint).StartsWith(CustomerRoutePrefix, StringComparison.OrdinalIgnoreCase))
            .Where(endpoint => endpoint.Metadata.GetMetadata<RequireCustomerScopeMetadata>()?.RouteValueName != "customerId")
            .Select(Describe)
            .ToList();

        Assert.True(unscoped.Count == 0, "Customer routes without RequireCustomerScope():\n" + string.Join("\n", unscoped));
    }

    [Fact]
    public void Partner_device_operators_are_let_into_device_routes_and_the_shared_summaries_only()
    {
        string[] shared = ["/api/v1/admin/customers/{customerId:guid}/devices/refresh", "/api/me", "/api/v1/me", "/api/modules", "/api/v1/modules", "/api/admin/customers", "/api/v1/admin/attention",
            "/api/v1/admin/customers/selection", "/api/v1/admin/customers/picker",
            "/api/v1/admin/customers/{customerId:guid}/flytimp", "/api/v1/admin/customers/{customerId:guid}/flytimp/refresh",
            "/api/v1/attention/silenced", "/api/v1/admin/activity", "/api/admin/customers/{customerId:guid}/autopilot-partner-center-sync/run", .. RoutesForEveryRole];
        var open = _endpoints.Where(endpoint => endpoint.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>() is not null).ToList();
        Assert.Contains(open, endpoint => RoutePattern(endpoint).EndsWith("/devices/autopilot/devices", StringComparison.Ordinal));
        Assert.Empty(open.Where(endpoint => !RoutePattern(endpoint).Contains("/devices/autopilot/", StringComparison.Ordinal)
            && !shared.Contains(RoutePattern(endpoint), StringComparer.OrdinalIgnoreCase)).Select(Describe));
    }

    [Fact]
    public void Only_status_and_refresh_are_open_to_device_operators_for_flytimp()
    {
        const string customer = "/api/v1/admin/customers/{customerId:guid}/flytimp";
        var routes = _endpoints.Where(endpoint => RoutePattern(endpoint).Contains("/flytimp", StringComparison.Ordinal)).ToList();
        Assert.Contains(routes, endpoint => Describe(endpoint) == "GET /api/v1/admin/flytimp");
        Assert.Contains(routes, endpoint => Describe(endpoint) == $"POST {customer}/test");
        var open = routes.Where(endpoint => endpoint.Metadata.GetMetadata<OpenToDeviceOperatorsMetadata>() != null);
        Assert.Equal([$"GET {customer}", $"POST {customer}/refresh"], open.Select(Describe).Order().ToArray());
    }

    // These answer every customer role and limit their own content to the areas the role opens.
    private static readonly HashSet<string> RoutesForEveryRole = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/v1/customers/{customerId:guid}/activity",
        "/api/v1/customers/{customerId:guid}/attention",
        "/api/v1/customers/{customerId:guid}/software",
        "/api/v1/customers/{customerId:guid}/ping",
    };

    [Fact]
    public void Every_other_customer_route_names_the_module_that_roles_are_checked_against()
    {
        var open = _endpoints
            // Module preferences must remain reachable with every module off. Their filter requires Customer.Admin.
            .Where(endpoint => RoutePattern(endpoint) != "/api/v1/customers/{customerId:guid}/modules")
            .Where(endpoint => RoutePattern(endpoint).StartsWith(CustomerRoutePrefix, StringComparison.OrdinalIgnoreCase))
            .Where(endpoint => endpoint.Metadata.GetMetadata<RequireModuleMetadata>() is null && !RoutesForEveryRole.Contains(RoutePattern(endpoint)))
            .Select(Describe)
            .ToList();

        Assert.True(open.Count == 0, "Customer routes without RequireModule():\n" + string.Join("\n", open));
    }

    [Fact]
    public void Every_api_route_requires_authorization()
    {
        var anonymous = _endpoints
            .Where(endpoint => !AnonymousRoutes.Contains(RoutePattern(endpoint)))
            .Where(endpoint => endpoint.Metadata.GetMetadata<IAuthorizeData>() is null
                || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(Describe)
            .ToList();

        Assert.True(anonymous.Count == 0, "Routes reachable without authorization:\n" + string.Join("\n", anonymous));
    }

    private static string RoutePattern(RouteEndpoint endpoint) => "/" + (endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/');

    private static string Describe(RouteEndpoint endpoint)
    {
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
        return $"{string.Join(",", methods)} {RoutePattern(endpoint)}";
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder) =>
        builder.ConfigureServices(services =>
        {
            // DatabaseFactory migrates its disposable database after constructing the host.
            services.Remove(services.Single(x => x.ServiceType == typeof(Platform.API.Services.DatabaseVersionCheck)));
            var startup = services.SingleOrDefault(x => x.ImplementationType == typeof(Platform.API.Services.AccessStartup));
            if (startup != null) services.Remove(startup);
        });

    public ApiFactory()
    {
        // Program reads these before the host is built, so they are supplied as environment variables.
        // No database or identity provider is contacted: the job server is disabled and no request is sent.
        Environment.SetEnvironmentVariable("AZURE_AD_TENANT_ID", "00000000-0000-0000-0000-000000000001");
        Environment.SetEnvironmentVariable("AZURE_AD_CLIENT_ID", "00000000-0000-0000-0000-000000000002");
        Environment.SetEnvironmentVariable("AZURE_AD_CLIENT_SECRET", "test-only");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", "Host=127.0.0.1;Port=1;Database=test;Username=test;Password=test");
        Environment.SetEnvironmentVariable("Hangfire__ServerEnabled", "false");
        Environment.SetEnvironmentVariable("STORAGE_ROOT", Path.Combine(Path.GetTempPath(), "styrimp-tests-storage"));
    }
}

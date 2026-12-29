using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Platform.API.Services;
using Platform.API.Routes;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using static System.Net.HttpStatusCode;

namespace Platform.Tests;

public sealed class CustomerAuthenticationTests(DatabaseFactory db) : IClassFixture<DatabaseFactory>, IDisposable
{
    private const string Staff = "00000000-0000-0000-0000-000000000002";
    private const string Partner = "00000000-0000-0000-0000-000000000001";
    private const string SignIn = "/api/v1/customer-sign-in";
    private const string Me = "/api/v1/me";
    private readonly string portal = Guid.NewGuid().ToString();
    private readonly string oid = Guid.NewGuid().ToString();
    private readonly RSA rsa = RSA.Create(2048);
    private readonly Hold hold = new();
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Issuer(string tid) => $"https://login.microsoftonline.com/{tid}/v2.0";
    private RsaSecurityKey Key => new(rsa) { KeyId = "test" };
    public void Dispose() => rsa.Dispose();

    private sealed class Hold : ICustomerAccessHold
    {
        internal bool Held;
        public Task<bool> IsHeldAsync(CancellationToken token) => Task.FromResult(Held);
    }

    private WebApplicationFactory<Program> Create(ApiFactory factory, string? connection = null,
        string? keyTenant = "{tenantid}", bool realHold = false) => factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("CustomerPortal:ClientId", portal);
        builder.UseSetting("PartnerCenter:TenantId", Partner);
        builder.ConfigureTestServices(services =>
        {
            if (connection != null)
            {
                services.AddSingleton(new AccessRecordStore(db.AccessDirectory));
                services.RemoveAll<DbContextOptions<PlatformDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<PlatformDbContext>>();
                services.AddDbContext<PlatformDbContext>(o => o.UseNpgsql(connection));
            }
            services.RemoveAll<IPartnerCenterAdapter>();
            services.AddSingleton((IPartnerCenterAdapter)(object)db.PartnerCenter);
            if (!realHold)
            {
                services.RemoveAll<ICustomerAccessHold>();
                services.AddSingleton<ICustomerAccessHold>(hold);
            }
            foreach (var scheme in new[] { "Bearer", CustomerAuthentication.Scheme })
            {
                var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "test" });
                if (keyTenant != null) jwk.AdditionalData["issuer"] = Issuer(keyTenant);
                var metadata = new OpenIdConnectConfiguration
                {
                    Issuer = Issuer(scheme == "Bearer" ? Partner : "{tenantid}"),
                    JsonWebKeySet = new JsonWebKeySet { Keys = { jwk } },
                    SigningKeys = { jwk }
                };
                services.PostConfigure<JwtBearerOptions>(scheme, options =>
                {
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
                    // The staff issuer validator has its own discovery client, separate from the bearer handler.
                    if (scheme == "Bearer")
                        options.TokenValidationParameters.ValidIssuer = metadata.Issuer;
                });
            }
        });
    });

    private string Jwt(string tid, Action<Dictionary<string, object>>? edit = null, bool signed = true, bool expired = false)
    {
        var claims = new Dictionary<string, object>
        {
            ["tid"] = tid, ["oid"] = oid, ["sub"] = oid, ["iss"] = Issuer(tid), ["aud"] = portal,
            ["azp"] = portal, ["scp"] = CustomerToken.Scope, ["acct"] = "0", ["amr"] = new[] { "mfa" },
            ["roles"] = new[] { "Partner.Admin" }, ["ver"] = "2.0", ["idp"] = Issuer(Partner)
        };
        edit?.Invoke(claims);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims, NotBefore = DateTime.UtcNow.AddHours(-2), Expires = DateTime.UtcNow.AddHours(expired ? -1 : 1),
            SigningCredentials = signed ? new SigningCredentials(Key, SecurityAlgorithms.RsaSha256) : null
        });
    }

    private static HttpClient Client(WebApplicationFactory<Program> app, string jwt)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    [Fact]
    public async Task Without_configuration_only_the_existing_sign_in_is_registered()
    {
        using var factory = new ApiFactory();
        var schemes = factory.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Null(await schemes.GetSchemeAsync(CustomerAuthentication.Scheme));
        Assert.Equal("Bearer", (await schemes.GetDefaultAuthenticateSchemeAsync())?.Name);
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        Assert.DoesNotContain(routes, endpoint => endpoint.RoutePattern.RawText?.StartsWith(SignIn, StringComparison.Ordinal) == true ||
            endpoint.RoutePattern.RawText?.Contains("/identities", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Invalid_tokens_never_create_requests()
    {
        using var factory = new ApiFactory();
        using var app = Create(factory);
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        foreach (var token in new[]
        {
            Jwt(a, c => c.Remove("aud")), Jwt(a, c => c["aud"] = b), Jwt(a, c => c["aud"] = new[] { portal, Staff }),
            Jwt(a, c => c["azp"] = Staff), Jwt(a, c => c["ver"] = "1.0"), Jwt(a, c => c["oid"] = "invalid"),
            Jwt(a, c => c["iss"] = Issuer(b)), Jwt(b, c => c["iss"] = Issuer(a)), Jwt(a, c => c.Remove("tid")),
            Jwt(a, c => c["idtyp"] = "app"), Jwt(a, c => c.Remove("scp")), Jwt(Partner),
            Jwt("9188040d-6c67-4c5b-b112-36a304b66dad"), Jwt(a, c => c["acct"] = "1"), Jwt(a, c => c.Remove("acct")),
            Jwt(a, signed: false), Jwt(a, expired: true)
        })
        {
            using var invalid = Client(app, token);
            Assert.Equal(Unauthorized, (await invalid.PostAsync(SignIn, null, Token)).StatusCode);
        }
        using var noMfa = Client(app, Jwt(a, c => c.Remove("amr")));
        var response = await noMfa.PostAsync(SignIn, null, Token);
        Assert.Equal(Unauthorized, response.StatusCode);
        Assert.Contains("multifactor", await response.Content.ReadAsStringAsync(Token));
        Assert.Equal("mfa_required", (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Token)).GetProperty("code").GetString());

        using var other = Create(factory, keyTenant: b);
        using var wrongKey = Client(other, Jwt(a));
        Assert.Equal(Unauthorized, (await wrongKey.GetAsync(SignIn, Token)).StatusCode);
        using var unscoped = Create(factory, keyTenant: null);
        using var noIssuer = Client(unscoped, Jwt(a));
        Assert.Equal(Unauthorized, (await noIssuer.GetAsync(SignIn, Token)).StatusCode);
    }

    [Fact]
    public async Task The_pause_after_a_restore_applies_to_the_customer_sign_in()
    {
        var customer = (await db.AddCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var connection = await db.UseDatabaseAsync(async database =>
        {
            database.Users.Add(new User { Id = Guid.NewGuid(), EntraOid = oid, HomeTenantId = Partner });
            await database.SaveChangesAsync(Token);
            return database.Database.GetConnectionString();
        });
        using var factory = new ApiFactory();
        using var app = Create(factory, connection, realHold: true);
        using var client = Client(app, Jwt(customer.TenantId));
        using var staff = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        var admin = $"/api/v1/admin/customers/{customer.Id}/identities";
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        var id = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(admin, Token))!).GetProperty("id").GetGuid();
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{admin}/{id}/approve",
            new { expectedState = "Pending", role = "Customer.Viewer" }, Token)).StatusCode);
        Assert.Equal(OK, (await client.GetAsync(Me, Token)).StatusCode);

        Assert.True(await db.UseDatabaseAsync(database => database.Access.RunAsync("pause", token: Token)));
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Contains("refused", await client.GetStringAsync(SignIn, Token));
        Assert.Equal(OK, (await staff.GetAsync(Me, Token)).StatusCode);

        Assert.True(await db.UseDatabaseAsync(database => database.Access.RunAsync("startup", token: Token)));
        Assert.True(await db.UseDatabaseAsync(database => database.Access.RunAsync("open", token: Token)));
        Assert.Equal(OK, (await client.GetAsync(Me, Token)).StatusCode);
    }

    [Fact]
    public async Task Customer_access_is_rechecked_for_each_request()
    {
        var customer = (await db.AddCustomerAsync(configure: c => c.PortalSignInEnabled = true)).Customer;
        var connection = await db.UseDatabaseAsync(async database =>
        {
            database.Users.Add(new User { Id = Guid.NewGuid(), EntraOid = oid, HomeTenantId = Partner });
            await database.SaveChangesAsync(Token);
            return database.Database.GetConnectionString();
        });
        using var factory = new ApiFactory();
        using var app = Create(factory, connection);
        using var client = Client(app, Jwt(customer.TenantId));
        using var staff = Client(app, Jwt(Partner, c => c["azp"] = c["aud"] = Staff));
        var admin = $"/api/v1/admin/customers/{customer.Id}/identities";
        var own = $"/api/v1/customers/{customer.Id}";
        Assert.Equal(OK, (await staff.PostAsync("/api/auth/sync-login", null, Token)).StatusCode);
        Assert.Equal(Forbidden, (await staff.GetAsync(SignIn, Token)).StatusCode);
        Assert.Equal(Forbidden, (await staff.PostAsync(SignIn, null, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.PostAsync("/api/auth/sync-login", null, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        using var unknown = Client(app, Jwt(Guid.NewGuid().ToString()));
        Assert.Equal(await unknown.GetStringAsync(SignIn, Token), await client.GetStringAsync(SignIn, Token));
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Contains("pending", await (await client.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        var row = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(admin, Token))!);
        Assert.Equal("Pending", row.GetProperty("status").GetString());
        var id = row.GetProperty("id").GetGuid();
        async Task<HttpStatusCode> Change(string action, string expectedState, string? role = null) =>
            (await staff.PostAsJsonAsync($"{admin}/{id}/{action}", new { expectedState, role }, Token)).StatusCode;
        Assert.Equal(NoContent, await Change("approve", "Pending", "Customer.Viewer"));
        Assert.Equal(Conflict, await Change("reject", "Pending"));
        Assert.Contains("approved", await client.GetStringAsync(SignIn, Token));
        var me = await client.GetFromJsonAsync<JsonElement>(Me, Token);
        Assert.Equal("Customer.Viewer", Assert.Single(me.GetProperty("roles").EnumerateArray()).GetString());
        Assert.Equal(customer.Id, me.GetProperty("customerId").GetGuid());
        foreach (var path in new[] { admin, "/api/admin/customers", $"/api/v1/customers/{Guid.NewGuid()}/ping", own + "/modules" })
            Assert.Equal(Forbidden, (await client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(OK, (await client.GetAsync(own + "/devices/autopilot/capabilities", Token)).StatusCode);
        var user = me.GetProperty("userId").GetGuid();
        var rolePath = $"/api/admin/customers/{customer.Id}/users/{user}/role";
        var changed = await staff.PostAsJsonAsync(rolePath, new { role = "Customer.Admin" }, Token);
        Assert.Equal(OK, changed.StatusCode);
        Assert.Contains("Customer.Admin", await changed.Content.ReadAsStringAsync(Token));
        Assert.Equal(OK, (await client.GetAsync(own + "/modules", Token)).StatusCode);
        Assert.Equal(NoContent, await Change("change-role", "Approved", "Customer.Viewer"));
        Assert.Equal(Forbidden, (await client.GetAsync(own + "/modules", Token)).StatusCode);
        Assert.Equal(NoContent, await Change("suspend", "Approved"));
        Assert.Equal(Conflict, (await staff.PostAsJsonAsync(rolePath, new { role = "Customer.Admin" }, Token)).StatusCode);
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(NoContent, await Change("reactivate", "Suspended"));
        Assert.Equal(OK, (await client.GetAsync(Me, Token)).StatusCode);
        hold.Held = true;
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        hold.Held = false;
        async Task Update(Action<Customer> change) => await db.UseDatabaseAsync(async database =>
        {
            change(await database.Customers.SingleAsync(c => c.Id == customer.Id, Token));
            return await database.SaveChangesAsync(Token);
        });
        await Update(c => c.DisabledModules = ["autopilot"]);
        Assert.Equal(Forbidden, (await client.GetAsync(own + "/devices/autopilot/capabilities", Token)).StatusCode);
        await Update(c => c.Status = "suspended");
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        await Update(c => { c.Status = "active"; c.PortalSignInEnabled = false; });
        Assert.Equal(Forbidden, (await client.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(NoContent, await Change("revoke", "Approved"));
        Assert.Equal(NoContent, await Change("allow-request", "Revoked"));
        Assert.Equal(NoContent, await Change("reject", "Pending"));

        // An explicitly linked guest keeps their user history and goes back to the guest role workflow on return.
        await Update(c => c.PortalSignInEnabled = true);
        var guest = await db.UseDatabaseAsync(database => database.Users.SingleAsync(u => u.CustomerId == customer.Id && u.Id != user, Token));
        var guestRole = $"/api/admin/customers/{customer.Id}/users/{guest.Id}/role";
        Assert.Equal(OK, (await staff.PostAsJsonAsync(guestRole, new { role = "Customer.Viewer" }, Token)).StatusCode);
        using var linked = Client(app, Jwt(customer.TenantId, c => c["oid"] = Guid.NewGuid().ToString()));
        Assert.Contains("pending", await (await linked.PostAsync(SignIn, null, Token)).Content.ReadAsStringAsync(Token));
        id = Assert.Single((await staff.GetFromJsonAsync<JsonElement[]>(admin, Token))!,
            item => item.GetProperty("status").GetString() == "Pending").GetProperty("id").GetGuid();
        Assert.Equal(NoContent, (await staff.PostAsJsonAsync($"{admin}/{id}/approve",
            new { expectedState = "Pending", guestId = guest.Id, role = "Customer.Admin" }, Token)).StatusCode);
        Assert.Equal(guest.Id, (await linked.GetFromJsonAsync<JsonElement>(Me, Token)).GetProperty("userId").GetGuid());
        Assert.Equal(NoContent, await Change("return-to-guest", "Approved"));
        Assert.Equal(Forbidden, (await linked.GetAsync(Me, Token)).StatusCode);
        Assert.Equal(OK, (await staff.PostAsJsonAsync(guestRole, new { role = "Customer.Admin" }, Token)).StatusCode);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    [Fact]
    public void One_person_or_tenant_cannot_use_up_the_request_limit_of_another()
    {
        var limit = new CustomerRequestLimit(new Clock());
        var person = new CustomerPerson(Guid.NewGuid(), Guid.NewGuid(), null, null);
        for (var i = 0; i < 10; i++) Assert.True(limit.Allow(person));
        Assert.False(limit.Allow(person));
        for (var i = 10; i < 300; i++) Assert.True(limit.Allow(person with { ObjectId = Guid.NewGuid() }));
        Assert.False(limit.Allow(person with { ObjectId = Guid.NewGuid() }));
        Assert.True(limit.Allow(person with { TenantId = Guid.NewGuid() }));
    }

    [Fact]
    public void Only_explicit_routes_accept_customer_tokens()
    {
        using var factory = new ApiFactory();
        using var app = Create(factory);
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        var paths = endpoints.Where(e => e.Metadata.GetMetadata<OpenToCustomersMetadata>() != null)
            .Select(e => string.Join(",", e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods) + " " + e.RoutePattern.RawText)
            .Order(StringComparer.Ordinal).ToArray();
        string[] expected =
        [
            "DELETE /api/v1/attention/silenced",
            "DELETE /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices",
            "GET /api/me",
            "GET /api/modules",
            "GET /api/v1/attention/silenced",
            "GET /api/v1/customer-sign-in/",
            "GET /api/v1/customers/{customerId:guid}/activity",
            "GET /api/v1/customers/{customerId:guid}/attention",
            "GET /api/v1/customers/{customerId:guid}/azure/actions",
            "GET /api/v1/customers/{customerId:guid}/azure/costs",
            "GET /api/v1/customers/{customerId:guid}/azure/subscriptions",
            "GET /api/v1/customers/{customerId:guid}/billing/estimate",
            "GET /api/v1/customers/{customerId:guid}/billing/price",
            "GET /api/v1/customers/{customerId:guid}/billing/prices",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/batches/{batchId:guid}",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/capabilities",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename-preflight",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/devices",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/operations",
            "GET /api/v1/customers/{customerId:guid}/devices/autopilot/operations/{operationId:guid}",
            "GET /api/v1/customers/{customerId:guid}/devices/overview",
            "GET /api/v1/customers/{customerId:guid}/licenses/actions",
            "GET /api/v1/customers/{customerId:guid}/licenses/capabilities",
            "GET /api/v1/customers/{customerId:guid}/licenses/catalog",
            "GET /api/v1/customers/{customerId:guid}/licenses/catalog/products/{productId}/skus",
            "GET /api/v1/customers/{customerId:guid}/licenses/catalog/products/{productId}/skus/{skuId}/availabilities",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions",
            "GET /api/v1/customers/{customerId:guid}/licenses/subscriptions/{subscriptionId:guid}/reducible-seats",
            "GET /api/v1/customers/{customerId:guid}/modules",
            "GET /api/v1/customers/{customerId:guid}/ping",
            "GET /api/v1/customers/{customerId:guid}/software",
            "GET /api/v1/devices/autopilot/template",
            "GET /api/v1/me",
            "GET /api/v1/modules",
            "POST /api/v1/customer-sign-in/",
            "POST /api/v1/customers/{customerId:guid}/azure/actions",
            "POST /api/v1/customers/{customerId:guid}/azure/actions/{actionId:guid}/cancel",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/batches",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{deviceGroupId}/devices/upload",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/device-groups/{sourceDeviceGroupId}/rename",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/devices/move",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/moves",
            "POST /api/v1/customers/{customerId:guid}/devices/autopilot/moves/preflight",
            "POST /api/v1/customers/{customerId:guid}/devices/refresh",
            "POST /api/v1/customers/{customerId:guid}/licenses/actions",
            "POST /api/v1/customers/{customerId:guid}/licenses/actions/{actionId:guid}/cancel",
            "POST /api/v1/customers/{customerId:guid}/licenses/refresh",
            "PUT /api/v1/attention/silenced",
            "PUT /api/v1/customers/{customerId:guid}/modules",
        ];
        Assert.Equal(expected, paths);
        var marked = endpoints.First(e => e.Metadata.GetMetadata<OpenToCustomersMetadata>() != null);
        Assert.False(CustomerAuthentication.Allows("/API/admin/example", marked));
        Assert.False(CustomerAuthentication.Allows("/API/v1/admin/example", marked));
        Assert.False(CustomerAuthentication.Allows("/api/v1/new", new Endpoint(null, EndpointMetadataCollection.Empty, "new")));
        Assert.True(CustomerAuthentication.Allows(Me, marked));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class ClientSecretRoutesTests
{
    [Theory]
    [InlineData("Customer.Admin")]
    [InlineData("Customer.Viewer")]
    [InlineData("Customer.DeviceOperator")]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("partner.admin")]
    public async Task Non_partner_admin_cannot_read_or_replace_credentials(string role)
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", role);
        var get = await client.GetAsync("/api/v1/admin/client-secrets", TestContext.Current.CancellationToken);
        var put = await client.PutAsJsonAsync("/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET", new
        {
            value = "synthetic-secret", expiresAt = DateTimeOffset.UtcNow.AddDays(60), expectedRevision = Guid.Empty
        }, cancellationToken: TestContext.Current.CancellationToken);
        foreach (var action in new[] { "expiry", "installation", "check" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/" + action,
                new { }, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/v1/admin/client-secrets/" + ClientSecretKeys.Customer,
            new { }, TestContext.Current.CancellationToken)).StatusCode);
        foreach (var step in new[] { "prepare", "review", "switch", "discard", "back", "finish" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(
                "/api/v1/admin/client-secrets/PARTNER_CENTER_CLIENT_SECRET/app/" + step, new { }, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.Equal(0, factory.Validator.Calls);
        Assert.Empty(factory.Audit.Phases);
    }

    [Fact]
    public async Task Check_validates_only_the_current_revision_and_limits_repeat_calls_without_changing_it()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var token = TestContext.Current.CancellationToken;
        Task<HttpResponseMessage> Check(Guid expectedRevision) => client.PostAsJsonAsync(
            "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/check", new { expectedRevision }, token);
        Assert.Equal(HttpStatusCode.Conflict, (await Check(Guid.NewGuid())).StatusCode);
        var initial = await Revision(client);
        var response = await Check(initial);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(initial, result.GetProperty("revision").GetGuid());
        Assert.NotNull(result.GetProperty("credentials")[0].GetProperty("checkedAt").GetString());
        Assert.Null(result.GetProperty("credentials")[1].GetProperty("checkedAt").GetString());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Check(initial)).StatusCode);
        Assert.Equal(1, factory.Validator.Calls);
        Assert.Equal(["checked"], factory.Audit.Phases);
    }

    [Fact]
    public async Task Anonymous_requests_require_authentication()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/client-secrets", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Partner_admin_metadata_identifies_each_configured_application_without_secret_values()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var response = await client.GetAsync("/api/v1/admin/client-secrets", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        var credentials = document.RootElement.GetProperty("credentials");
        Assert.Equal(3, credentials.GetArrayLength());
        Assert.Equal(ClientSecretKeys.AzureAd, credentials[0].GetProperty("key").GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000001", credentials[0].GetProperty("tenantId").GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000002", credentials[0].GetProperty("clientId").GetString());
        Assert.Equal(ClientSecretKeys.PartnerCenter, credentials[1].GetProperty("key").GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000003", credentials[1].GetProperty("tenantId").GetString());
        Assert.Equal("00000000-0000-0000-0000-000000000004", credentials[1].GetProperty("clientId").GetString());
        Assert.DoesNotContain("bootstrap-sign-in", body);
        Assert.DoesNotContain("bootstrap-partner", body);
        Assert.Empty(factory.Audit.Phases);
        Assert.Equal(0, factory.Validator.Calls);
    }

    [Fact]
    public async Task Partner_admin_can_replace_and_receives_only_metadata()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var response = await client.PutAsJsonAsync("/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET", new
        {
            value = "synthetic-secret-never-returned", expiresAt = DateTimeOffset.UtcNow.AddDays(10), expectedRevision = await Revision(client)
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("synthetic-secret-never-returned", body);
        Assert.Contains("\"expiresSoon\":true", body);
        Assert.Contains("\"source\":\"override\"", body);
        Assert.Contains("\"tenantId\":\"00000000-0000-0000-0000-000000000001\"", body);
        Assert.Contains("\"clientId\":\"00000000-0000-0000-0000-000000000002\"", body);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(["prepare", "success"], factory.Audit.Phases);
    }

    [Fact]
    public async Task Stale_revision_is_rejected_without_provider_validation()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var request = new { value = "synthetic-first", expiresAt = DateTimeOffset.UtcNow.AddDays(60), expectedRevision = await Revision(client) };
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET", request, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync("/api/v1/admin/client-secrets/PARTNER_CENTER_CLIENT_SECRET", request, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(1, factory.Validator.Calls);
    }

    [Theory]
    [InlineData("application/jsonp", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("application/json; charset=utf-8", HttpStatusCode.OK)]
    [InlineData("APPLICATION/JSON", HttpStatusCode.OK)]
    public async Task Only_the_json_media_type_is_accepted(string contentType, HttpStatusCode expected)
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var body = System.Text.Json.JsonSerializer.Serialize(new
        {
            value = "synthetic-content-type", expiresAt = DateTimeOffset.UtcNow.AddDays(60), expectedRevision = await Revision(client)
        });
        using var content = new StringContent(body);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        var response = await client.PutAsync("/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET",
            content, TestContext.Current.CancellationToken);
        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, factory.Validator.Calls);
    }

    [Fact]
    public async Task Oversize_or_invalid_requests_are_rejected_without_echoing_secret_material()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var oversize = new StringContent(new string('s', 32769), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await client.PutAsync("/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET", oversize, TestContext.Current.CancellationToken)).StatusCode);
        var invalid = new StringContent("{\"value\":\"synthetic-sensitive\",\"expiresAt\":\"invalid-date\"}", Encoding.UTF8, "application/json");
        var response = await client.PutAsync("/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET", invalid, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("synthetic-sensitive", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, factory.Validator.Calls);
    }

    [Fact]
    public async Task Correct_expiry_and_return_to_installation_use_the_revision_and_never_respond_with_secret_values()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        const string path = "/api/v1/admin/client-secrets/PARTNER_CENTER_CLIENT_SECRET";
        var token = TestContext.Current.CancellationToken;
        var expiresAt = DateTimeOffset.UtcNow.AddDays(90);
        var replacement = await client.PutAsJsonAsync(path, new { value = "synthetic-override", expiresAt, expectedRevision = await Revision(client) }, token);
        var before = await replacement.Content.ReadFromJsonAsync<JsonElement>(token);
        var expectedRevision = before.GetProperty("revision").GetGuid();
        var expiry = path + "/expiry";
        var installation = path + "/installation";
        foreach (var invalid in new object[] { new { expectedRevision }, new { expectedRevision, expiresAt = DateTimeOffset.UtcNow.AddDays(-1) },
            new { expectedRevision, expiresAt, value = "extra" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(expiry, invalid, token)).StatusCode);
        var corrected = await client.PostAsJsonAsync(expiry, new { expectedRevision, expiresAt = expiresAt.AddDays(1) }, token);
        corrected.EnsureSuccessStatusCode();
        var after = await corrected.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(before.GetProperty("credentials")[1].GetProperty("changedAt").GetString(), after.GetProperty("credentials")[1].GetProperty("changedAt").GetString());
        Assert.Equal(expiresAt.AddDays(1), after.GetProperty("credentials")[1].GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(installation, new { expectedRevision }, token)).StatusCode);
        Assert.Equal(1, factory.Validator.Calls);
        expectedRevision = after.GetProperty("revision").GetGuid();
        factory.Validator.Reject = true;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(installation, new { expectedRevision }, token)).StatusCode);
        factory.Validator.Reject = false;
        var switched = await client.PostAsJsonAsync(installation, new { expectedRevision }, token);
        switched.EnsureSuccessStatusCode();
        var final = await switched.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("environment", final.GetProperty("credentials")[1].GetProperty("source").GetString());
        Assert.Equal(3, factory.Validator.Calls);
        Assert.Equal(["prepare", "success", "prepare", "success", "validation_failed", "prepare", "success"], factory.Audit.Phases);
        Assert.All(factory.Audit.Operations, op => Assert.NotNull(op.UserId));
        var output = after.ToString() + final + JsonSerializer.Serialize(factory.Audit.Operations);
        Assert.DoesNotContain("synthetic-override", output);
        Assert.DoesNotContain("bootstrap-partner", output);
    }

    [Fact]
    public async Task Customer_pair_requires_distinct_id_and_own_revision_and_is_write_only()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        const string path = "/api/v1/admin/client-secrets/" + ClientSecretKeys.Customer;
        var token = TestContext.Current.CancellationToken;
        var expiresAt = DateTimeOffset.UtcNow.AddDays(40);
        var staff = await Revision(client);
        var customer = await Revision(client, 2);
        Task<HttpResponseMessage> Save(Guid? clientId) => client.PutAsJsonAsync(path,
            new { clientId, value = "synthetic-private", expiresAt, expectedRevision = customer }, token);
        foreach (var id in new Guid?[] { null, Guid.Empty, Guid.Parse("00000000-0000-0000-0000-000000000002"),
            Guid.Parse("00000000-0000-0000-0000-000000000004") })
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(id)).StatusCode);
        Assert.Equal(0, factory.Validator.Calls);
        var app = Guid.NewGuid();
        factory.Validator.Reject = true;
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(app)).StatusCode);
        factory.Validator.Reject = false;
        var result = await Save(app);
        result.EnsureSuccessStatusCode();
        var saved = await result.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(staff, saved.GetProperty("revision").GetGuid());
        var row = saved.GetProperty("credentials")[2];
        Assert.Equal(app, row.GetProperty("clientId").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await Save(app)).StatusCode);
        var expectedRevision = row.GetProperty("revision").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path,
            new { clientId = Guid.NewGuid(), value = "synthetic-other", expiresAt, expectedRevision }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(
            "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/app/prepare", new { }, token)).StatusCode);
        var removed = await client.PostAsJsonAsync(path + "/installation", new { expectedRevision }, token);
        removed.EnsureSuccessStatusCode();
        var after = await removed.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.False(after.GetProperty("credentials")[2].GetProperty("configured").GetBoolean());
        Assert.Equal(2, factory.Validator.Calls);
        Assert.All(factory.Audit.Operations, op => Assert.Equal(app, op.ClientId));
        Assert.DoesNotContain("synthetic-private", saved.ToString() + after + JsonSerializer.Serialize(factory.Audit.Operations));
    }

    private static async Task<Guid> Revision(HttpClient client, int index = 0) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/client-secrets", TestContext.Current.CancellationToken))
            .GetProperty("credentials")[index].GetProperty("revision").GetGuid();

    [Fact]
    public async Task Restart_with_a_new_installation_secret_rejects_all_stale_actions_before_validation()
    {
        using var factory = new CredentialApiFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var token = TestContext.Current.CancellationToken;
        const string path = "/api/v1/admin/client-secrets/" + ClientSecretKeys.PartnerCenter;
        var expectedRevision = await Revision(client);
        using var restart = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["PartnerCenter:ClientSecret"] = Guid.NewGuid().ToString() })));
        using var other = restart.CreateClient();
        other.DefaultRequestHeaders.Add("X-Test-Role", "Partner.Admin");
        var expiresAt = DateTimeOffset.UtcNow.AddDays(40);
        var revision = await Revision(other);
        Assert.NotEqual(expectedRevision, revision);
        Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsJsonAsync(path + "/expiry", new { expectedRevision, expiresAt }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await other.PutAsJsonAsync(path, new { expectedRevision, expiresAt, value = Guid.NewGuid().ToString() }, token)).StatusCode);
        foreach (var action in new[] { "check", "installation" })
        {
            var response = await other.PostAsJsonAsync(path + "/" + action, new { expectedRevision }, token);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("CREDENTIAL_REVISION_CONFLICT", (await response.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("code").GetString());
        }
        Assert.Equal(0, factory.Validator.Calls);
        Assert.Empty(factory.Audit.Phases);
        Assert.Equal(revision, await Revision(other));
        Assert.False(File.Exists(Path.Combine(factory.Root, EncryptedClientSecretStore.FileName)));
    }

    private sealed class CredentialApiFactory : WebApplicationFactory<Program>
    {
        private readonly RotationFixture _storage = new();
        public string Root => _storage.Root;
        public FakeSecretValidator Validator => _storage.Validator;
        public FakeRotationAudit Audit => _storage.Audit;

        public CredentialApiFactory()
        {
            Environment.SetEnvironmentVariable("AZURE_AD_TENANT_ID", "00000000-0000-0000-0000-000000000001");
            Environment.SetEnvironmentVariable("AZURE_AD_CLIENT_ID", "00000000-0000-0000-0000-000000000002");
            Environment.SetEnvironmentVariable("AZURE_AD_CLIENT_SECRET", "test-only");
            Environment.SetEnvironmentVariable("ConnectionStrings__Default", "Host=127.0.0.1;Port=1;Database=test;Username=test;Password=test");
            Environment.SetEnvironmentVariable("Hangfire__ServerEnabled", "false");
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(_storage.Configuration.AsEnumerable());
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000001",
                    ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000002",
                    ["PartnerCenter:TenantId"] = "00000000-0000-0000-0000-000000000003",
                    ["PartnerCenter:ClientId"] = "00000000-0000-0000-0000-000000000004"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.Remove(services.Single(x => x.ServiceType == typeof(Platform.API.Services.DatabaseVersionCheck)));
                services.Remove(services.Single(x => x.ImplementationType == typeof(Platform.API.Services.AccessStartup)));
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "Test";
                    options.DefaultChallengeScheme = "Test";
                }).AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("Test", _ => { });
                services.RemoveAll<IIdentityAccessService>();
                services.AddSingleton<IIdentityAccessService, TestIdentityAccessService>();
                services.RemoveAll<IClientSecretValidator>();
                services.AddSingleton<IClientSecretValidator>(Validator);
                services.RemoveAll<IClientSecretRotationAudit>();
                services.AddSingleton<IClientSecretRotationAudit>(Audit);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) { _storage.Dispose(); }
        }
    }

    private sealed class TestAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-Role", out var role))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }
            var claims = new[]
            {
                new Claim("oid", "00000000-0000-0000-0000-000000000004"),
                new Claim("tid", "00000000-0000-0000-0000-000000000001"),
                new Claim("roles", role.ToString())
            };
            var user = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }

    private sealed class TestIdentityAccessService : IIdentityAccessService
    {
        public Task<ResolvedRequestContext> ResolveRequestContextAsync(AuthenticatedUserInput input, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResolvedRequestContext
            {
                UserId = Guid.Parse(input.EntraOid), Roles = input.TokenRoles,
                IsPartnerUser = input.TokenRoles.Any(role => role.StartsWith("Partner.", StringComparison.Ordinal))
            });
        public Task<AuthenticatedUserContext> GetCurrentUserAsync(AuthenticatedUserInput input, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

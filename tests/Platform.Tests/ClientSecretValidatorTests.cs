using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Platform.API.Services;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class ClientSecretValidatorTests
{
    private const string AzureTenant = "00000000-0000-0000-0000-000000000001";
    private const string AzureClient = "00000000-0000-0000-0000-000000000002";
    private const string PartnerTenant = "00000000-0000-0000-0000-000000000003";
    private const string PartnerClient = "00000000-0000-0000-0000-000000000004";
    private const string GenericMessage = "Microsoft rejected this client secret. Check that it belongs to the configured application and has not expired.";

    public static IEnumerable<object[]> ErrorMappings()
    {
        foreach (var (key, tenant, client) in new[]
        {
            (ClientSecretKeys.AzureAd, AzureTenant, AzureClient),
            (ClientSecretKeys.Customer, AzureTenant, "00000000-0000-0000-0000-000000000005"),
            (ClientSecretKeys.PartnerCenter, PartnerTenant, PartnerClient)
        })
        {
            yield return [key, 7000215, $"Microsoft says this is not a valid secret for application {client}. Copy the secret Value from Entra (Certificates & secrets), not the Secret ID."];
            yield return [key, 7000222, "This client secret has expired in Entra. Create a new secret and paste its Value."];
            yield return [key, 700016, $"Application {client} was not found in tenant {tenant}. Check the configured application."];
            yield return [key, 90002, $"Tenant {tenant} was not found. Check the configured tenant."];
            yield return [key, 900023, $"Tenant {tenant} was not found. Check the configured tenant."];
            yield return [key, 123456, GenericMessage];
        }
    }

    [Theory]
    [MemberData(nameof(ErrorMappings))]
    public async Task Aadsts_codes_use_safe_messages_for_the_configured_application(string key, int code, string expected)
    {
        var body = JsonSerializer.Serialize(new
        {
            error_codes = new[] { code },
            error_description = "AADSTS7000215: synthetic-provider-body synthetic-submitted-secret",
            access_token = "synthetic-provider-token",
            tenantId = "untrusted-provider-tenant",
            clientId = "untrusted-provider-client"
        });
        var rejected = await RejectAsync(key, body);

        Assert.Equal(expected, rejected.Message);
        Assert.Equal("CREDENTIAL_VALIDATION_FAILED", rejected.Code);
        Assert.Equal(400, rejected.StatusCode);
        Assert.Null(rejected.InnerException);
        Assert.Empty(rejected.Data);
        foreach (var sensitive in new[] { body, "synthetic-provider-body", "synthetic-submitted-secret", "synthetic-provider-token", "untrusted-provider-tenant", "untrusted-provider-client" })
        {
            Assert.DoesNotContain(sensitive, rejected.ToString());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json synthetic-provider-body")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"error_description\":\"AADSTS7000215: synthetic-provider-body\"}")]
    [InlineData("{\"error_codes\":[]}")]
    [InlineData("{\"error_codes\":null}")]
    [InlineData("{\"error_codes\":7000215}")]
    [InlineData("{\"error_codes\":[\"7000215\"]}")]
    [InlineData("{\"error_codes\":[{}]}")]
    [InlineData("{\"error_codes\":[7000215.5]}")]
    [InlineData("{\"error_codes\":[99999999999999999999]}")]
    public async Task Missing_or_malformed_codes_keep_the_generic_message_without_surfacing_the_body(string body)
    {
        var rejected = await RejectAsync(ClientSecretKeys.AzureAd, body);
        Assert.Equal(GenericMessage, rejected.Message);
        Assert.Equal(400, rejected.StatusCode);
        Assert.Null(rejected.InnerException);
        Assert.DoesNotContain("synthetic-provider-body", rejected.ToString());
    }

    private static async Task<ClientSecretException> RejectAsync(string key, string body)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:TenantId"] = AzureTenant,
            ["AzureAd:ClientId"] = AzureClient,
            ["PartnerCenter:TenantId"] = PartnerTenant,
            ["PartnerCenter:ClientId"] = PartnerClient
        }).Build();
        using var handler = new RejectionHandler(body);
        var validator = new ClientSecretValidator(new FakeHttpClientFactory(handler), configuration);
        return await Assert.ThrowsAsync<ClientSecretException>(() =>
            validator.ValidateAsync(key, "synthetic-submitted-secret", TestContext.Current.CancellationToken,
                key == ClientSecretKeys.Customer ? Guid.Parse("00000000-0000-0000-0000-000000000005") : null));
    }

    [Fact]
    public async Task Customer_app_uses_partner_home_tenant_and_graph_and_preserves_retry_after()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:TenantId"] = AzureTenant, ["PartnerCenter:TenantId"] = PartnerTenant
        }).Build();
        var id = Guid.NewGuid();
        using var handler = new ThrottledHandler();
        var validator = new ClientSecretValidator(new FakeHttpClientFactory(handler), config);
        var error = await Assert.ThrowsAsync<ClientSecretException>(() =>
            validator.ValidateAsync(ClientSecretKeys.Customer, "synthetic-private", TestContext.Current.CancellationToken, id));
        Assert.Equal($"https://login.microsoftonline.com/{AzureTenant}/oauth2/v2.0/token", handler.Url);
        Assert.Contains("client_id=" + id, handler.Form);
        Assert.Contains("scope=https://graph.microsoft.com/.default", handler.Form);
        Assert.Contains("grant_type=client_credentials", handler.Form);
        Assert.Equal(429, error.StatusCode);
        Assert.Equal("42", error.RetryAfter);
        Assert.DoesNotContain("synthetic-private", error.ToString());
    }

    private sealed class ThrottledHandler : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Form { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Url = request.RequestUri?.ToString();
            Form = Uri.UnescapeDataString(await request.Content!.ReadAsStringAsync(token));
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(42));
            return response;
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RejectionHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body) });
    }
}

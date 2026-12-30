using System.Net;
using System.Text;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class ClientSecretConsumersTests
{
    [Fact]
    public async Task Graph_rebuilds_cached_credential_after_replace_and_clear()
    {
        using var fixture = new RotationFixture();
        var values = new List<string>();
        var credential = new CurrentClientSecretCredential("00000000-0000-0000-0000-000000000001",
            "00000000-0000-0000-0000-000000000002", fixture.Store, value =>
            {
                values.Add(value);
                return new SyntheticTokenCredential();
            });
        var request = new TokenRequestContext(["https://graph.microsoft.com/.default"]);
        await credential.GetTokenAsync(request, TestContext.Current.CancellationToken);
        await credential.GetTokenAsync(request, TestContext.Current.CancellationToken);
        Assert.Single(values);
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-current-graph");
        await credential.GetTokenAsync(request, TestContext.Current.CancellationToken);
        await fixture.Service.ClearAsync(ClientSecretKeys.AzureAd, "Synthetic recovery", TestContext.Current.CancellationToken);
        await credential.GetTokenAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(["bootstrap-sign-in", "synthetic-current-graph", "bootstrap-sign-in"], values);
    }

    [Fact]
    public async Task Partner_center_cache_observes_replacement_in_the_same_adapter_instance()
    {
        using var fixture = new RotationFixture();
        var config = FixedConfiguration();
        fixture.Configuration["PartnerCenter:ClientId"] = config["PartnerCenter:ClientId"];
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"access_token\":\"synthetic-token\",\"expires_in\":3600}")
            }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[]}") });
        using var adapter = new PartnerCenterAdapter(new SyntheticHttpClientFactory(handler), config,
            NullLogger<PartnerCenterAdapter>.Instance, fixture.Store, new PartnerCenterTokenCache());
        await adapter.GetDeviceBatchesAsync("synthetic-customer", TestContext.Current.CancellationToken);
        await adapter.GetDeviceBatchesAsync("synthetic-customer", TestContext.Current.CancellationToken);
        Assert.Single(handler.TokenForms);
        await fixture.ReplaceAsync(ClientSecretKeys.PartnerCenter, "synthetic-current-partner");
        await adapter.GetDeviceBatchesAsync("synthetic-customer", TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.TokenForms.Count);
        Assert.Contains("client_secret=bootstrap-partner", handler.TokenForms[0]);
        Assert.Contains("client_secret=synthetic-current-partner", handler.TokenForms[1]);
    }

    [Theory]
    [InlineData(ClientSecretKeys.AzureAd, "https%3A%2F%2Fgraph.microsoft.com%2F.default")]
    [InlineData(ClientSecretKeys.PartnerCenter, "https%3A%2F%2Fapi.partnercenter.microsoft.com%2F.default")]
    public async Task Validation_uses_only_fixed_app_token_acquisition(string key, string expectedScope)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"access_token\":\"synthetic-token\"}")
        });
        var validator = new ClientSecretValidator(new SyntheticHttpClientFactory(handler), FixedConfiguration());
        await validator.ValidateAsync(key, "synthetic-validation", TestContext.Current.CancellationToken);
        Assert.Single(handler.TokenForms);
        Assert.Contains("client_secret=synthetic-validation", handler.TokenForms[0]);
        Assert.Contains("scope=" + expectedScope, handler.TokenForms[0]);
        Assert.Equal("https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/oauth2/v2.0/token",
            handler.LastUri?.AbsoluteUri);
    }

    [Fact]
    public async Task Validation_failure_redacts_provider_body_and_throttling_preserves_retry_after()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error_description\":\"synthetic-provider-secret\"}")
        });
        var validator = new ClientSecretValidator(new SyntheticHttpClientFactory(handler), FixedConfiguration());
        var rejected = await Assert.ThrowsAsync<ClientSecretException>(() =>
            validator.ValidateAsync(ClientSecretKeys.AzureAd, "synthetic-value", TestContext.Current.CancellationToken));
        Assert.DoesNotContain("synthetic-provider-secret", rejected.Message);
        Assert.Equal(400, rejected.StatusCode);
        handler.Response = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return response;
        };
        var throttled = await Assert.ThrowsAsync<ClientSecretException>(() =>
            validator.ValidateAsync(ClientSecretKeys.PartnerCenter, "synthetic-value", TestContext.Current.CancellationToken));
        Assert.Equal(429, throttled.StatusCode);
        Assert.Equal("120", throttled.RetryAfter);
    }

    [Fact]
    public void Node_gcm_fixture_decrypts_with_the_dotnet_store()
    {
        // These are synthetic test bytes generated by Node crypto, not deployment credentials.
        using var fixture = new RotationFixture();
        Directory.CreateDirectory(fixture.Root);
        File.WriteAllText(Path.Combine(fixture.Root, EncryptedClientSecretStore.FileName),
            """{"version":1,"nonce":"UN17BjfKU5YdQcKV","ciphertext":"xCxjMBuo1ynu8GHWxAiQecV+fjvCSNb+XJKSDCkyiZfXakNtlhEYLJqQxOzasRG0nMX6fjl7J+rok4TC2pQqcLUp3mq4D5Yvocm63NeMqAMjly5+n8UZjvYJWO4LJ33ZUDKGE1QjJK6o/gDbc5d1KYZsLUKClhPG6+gv6KHF8AO7FTYYX0TpWXfNiMuFfg1aoynZ2soUALDngmQ3RH2kfeuUxVHPvhvG4lST+fbapLDScFJKRt98ZeQaTvzGoyQzlHRuFKId0ZhaB9ajyehIItvADy1OJtjNMUFkGoUdf6tM24yiCLCA","tag":"hLlhMC17bSV+HWEuogdh9A=="}""");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLIENT_SECRETS_ROOT"] = fixture.Root,
            ["CLIENT_SECRETS_ENCRYPTION_KEY"] = "UeJJ4QJQKTmA9udfykOu/be/x2bI4TsKSXAZvf+cXXM="
        }).Build();
        var current = new EncryptedClientSecretStore(configuration).GetCurrent(ClientSecretKeys.AzureAd);
        Assert.Equal("node-synthetic-secret", current.Value);
        Assert.Equal(Guid.Parse("72d84f03-0c5b-4c9e-8cdf-5ccdd5a29c85"), current.Revision);
    }

    private static IConfiguration FixedConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000001",
            ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000002",
            ["PartnerCenter:TenantId"] = "00000000-0000-0000-0000-000000000001",
            ["PartnerCenter:ClientId"] = "00000000-0000-0000-0000-000000000002"
        }).Build();

    private sealed class SyntheticTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("synthetic-graph-token", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class SyntheticHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Response { get; set; } = response;
        public List<string> TokenForms { get; } = [];
        public Uri? LastUri { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal) && request.Content is not null)
            {
                TokenForms.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return Response(request);
        }
    }
}

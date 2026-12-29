using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Platform.API.Services;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services.Certificates;

namespace Platform.Tests;

public sealed class CertificateTests
{
    internal const string Name = "console.example.test";
    internal static readonly CertificateHost Host = new(Guid.NewGuid(), Name, "access.example.test", 443, null);

    [Fact]
    public void Missing_customer_name_is_identified_before_installation()
    {
        var host = Host with { CustomerHostname = "portal.example.test" };
        var error = Assert.Throws<CertificateRefusal>(() => CertificateMaterial.Open(Material(), host));
        Assert.Equal("HOSTNAME_MISMATCH", error.Code);
        Assert.Contains(host.CustomerHostname, error.Message);
    }

    internal static DeploymentInput Material(string variant = "")
    {
        using AsymmetricAlgorithm key = variant switch
        {
            "rsa" => RSA.Create(2048), "weak" => RSA.Create(1024),
            "p521" => ECDsa.Create(ECCurve.NamedCurves.nistP521),
            "p384" => ECDsa.Create(ECCurve.NamedCurves.nistP384),
            _ => ECDsa.Create(ECCurve.NamedCurves.nistP256)
        };
        var req = key is RSA rsa
            ? new CertificateRequest("CN=" + Name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : new CertificateRequest("CN=" + Name, (ECDsa)key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(variant == "name" ? "other.example.test" : Name);
        if (variant != "external") names.AddDnsName(Host.ExternalHostname);
        req.CertificateExtensions.Add(names.Build());
        req.CertificateExtensions.Add(new X509KeyUsageExtension(variant == "usage"
            ? X509KeyUsageFlags.KeyEncipherment : X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new(variant == "client" ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var rootKey = ECDsa.Create();
        var ca = new CertificateRequest("CN=Test CA", rootKey, HashAlgorithmName.SHA256);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var root = ca.CreateSelfSigned(now.AddDays(-2), now.AddDays(90));
        using var issued = variant is "chain" or "missing"
            ? req.Create(root, now.AddDays(-1), now.AddDays(30), RandomNumberGenerator.GetBytes(16)) : null;
        using var leaf = issued?.CopyWithPrivateKey((ECDsa)key) ?? req.CreateSelfSigned(
            now.AddDays(variant == "future" ? 1 : -2), now.AddDays(variant == "soon" ? 1 : variant == "expired" ? -1 : 30));
        using var publicLeaf = X509CertificateLoader.LoadCertificate(leaf.RawData);
        using var publicRoot = X509CertificateLoader.LoadCertificate(root.RawData);
        X509Certificate2Collection collection = [variant == "no-key" ? publicLeaf : leaf];
        if (variant is "chain" or "unrelated") collection.Add(publicRoot);
        var password = Guid.NewGuid().ToString();
        return new(Guid.NewGuid().ToString(), new string('a', 64), CertificateMaterial.Fingerprint(leaf),
            Convert.ToBase64String(collection.Export(X509ContentType.Pfx, password)!), password);
    }

    [Theory]
    [InlineData("")]
    [InlineData("rsa")]
    [InlineData("p384")]
    [InlineData("chain")]
    public void Exports_a_matching_leaf_first_pair(string variant)
    {
        var input = Material(variant);
        var (chain, key) = CertificateMaterial.Open(input, Host);
        using var leaf = X509Certificate2.CreateFromPem(chain, key);
        Assert.Equal(input.Fingerprint, CertificateMaterial.Fingerprint(leaf));
        Assert.Equal(variant == "chain" ? 2 : 1, chain.Split("BEGIN CERTIFICATE").Length - 1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("chain")]
    [InlineData("p384")]
    [InlineData("rsa")]
    public async Task Host_accepts_the_actual_API_handover(string variant)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The host installer is Linux-only.");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Platform.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var input = Material(variant);
        var (chain, key) = CertificateMaterial.Open(input, Host);
        var start = new ProcessStartInfo("python3")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
            ArgumentList =
            {
                "-I", "-B", "-c",
                """
                import runpy, sys
                c = runpy.run_path(sys.argv[1])
                item = c["parse"](sys.stdin.buffer.read())
                c["validate"](item["chain"].encode(), item["key"].encode(), sys.argv[2:], item["fingerprint"])
                """,
                Path.Combine(root.FullName, "deploy", "certificate.py"), Name, Host.ExternalHostname
            }
        };
        using var process = Process.Start(start)!;
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new
        {
            requestId = Guid.NewGuid(), input.DeploymentId, input.ExpectedFingerprint, input.Fingerprint, chain, key
        }, JsonSerializerOptions.Web));
        process.StandardInput.Close();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
    }

    [Theory]
    [InlineData("weak")]
    [InlineData("p521")]
    [InlineData("client")]
    [InlineData("usage")]
    [InlineData("soon")]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("no-key")]
    [InlineData("missing")]
    [InlineData("unrelated")]
    [InlineData("name")]
    [InlineData("external")]
    [InlineData("password")]
    [InlineData("oversize")]
    [InlineData("base64")]
    [InlineData("fingerprint")]
    public void Refuses_unusable_material_without_echoing_it(string variant)
    {
        var input = Material(variant);
        input = variant switch
        {
            "password" => input with { Password = "incorrect" },
            "oversize" => input with { Pfx = Convert.ToBase64String(new byte[(1 << 20) + 1]) },
            "base64" => input with { Pfx = input.Pfx + " " },
            "fingerprint" => input with { Fingerprint = new string('f', 64) },
            _ => input
        };
        var e = Assert.Throws<CertificateRefusal>(() => CertificateMaterial.Open(input, Host));
        Assert.Equal(variant is "name" or "external" ? "HOSTNAME_MISMATCH" :
            variant == "fingerprint" ? "FINGERPRINT_MISMATCH" : "CERTIFICATE_INVALID", e.Code);
        Assert.DoesNotContain(input.Pfx, e.Message);
        Assert.DoesNotContain(input.Password, e.Message);
    }

    [Fact]
    public void Failure_buckets_are_per_address_and_bounded_globally()
    {
        var attempts = new CertificateFailures();
        for (var i = 0; i < 120; i++) Assert.False(attempts.Limited("local", true));
        Assert.True(attempts.Limited("local"));
        Assert.False(attempts.Limited("other"));
        for (var i = 0; i < 180; i++) attempts.Limited(i.ToString(), true);
        Assert.True(attempts.Limited("other"));
    }
}

public sealed class CertificateRouteTests(DatabaseFactory factory) : IClassFixture<DatabaseFactory>, IDisposable
{
    private const string Base = "/api/v1/platform-certificate";
    private const string Deploy = Base + "/deployments";
    private const string Admin = "/api/v1/admin/certificate";
    private const string Credentials = Admin + "/credentials";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("certificate-tests-");
    public void Dispose() => _root.Delete(true);
    private string FileName(string name) => Path.Combine(_root.FullName, name);
    private void Save(string name, object value) => File.WriteAllText(FileName(name), JsonSerializer.Serialize(value));

    private sealed class FakeExchange(string root) : CertificateExchange(root, "1.2.3")
    {
        internal string? Digest { get; set; } = new string('a', 64);

        internal override Task<ServedCertificate> ServedAsync(CertificateHost host, CancellationToken token) =>
            host.Hostname == "broken.example.test" ? throw CertificateRefusal.Listener() :
            Task.FromResult(new ServedCertificate(Digest ?? throw CertificateRefusal.Listener(),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), [host.Hostname], "public", "Test issuer"));
    }

    private HttpClient Machine(FakeExchange exchange, bool configured = false)
    {
        _root.CreateSubdirectory("inbox");
        Save("maintenance.lock", "");
        Save("certificate-host.json", CertificateTests.Host);
        return factory.Factory.WithWebHostBuilder(b =>
        {
            if (configured)
            {
                b.UseSetting("CustomerPortal:ClientId", Guid.NewGuid().ToString());
                b.UseSetting("CustomerPortal:ClientSecret", "synthetic");
            }
            b.ConfigureTestServices(s => s.AddSingleton<CertificateExchange>(exchange));
        }).CreateClient();
    }

    private static async Task<JsonElement> Issue(HttpClient admin, HttpClient machine, bool read = true, bool write = true, string[]? actions = null)
    {
        var result = await admin.PostAsJsonAsync(Credentials, new
        {
            name = "Test manager", canRead = read, canWrite = write, actions, expiresAt = DateTimeOffset.UtcNow.AddDays(20)
        }, Token);
        result.EnsureSuccessStatusCode();
        Assert.Equal("no-store", result.Headers.CacheControl?.ToString());
        var data = await result.Content.ReadFromJsonAsync<JsonElement>(Token);
        machine.DefaultRequestHeaders.Authorization = new("Bearer", data.GetProperty("token").GetString());
        return data.GetProperty("credential");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_certificate_and_integration_routes_accept_machine_credentials_without_session_fallback(bool configured)
    {
        using var admin = await factory.AddPartnerAsync();
        using var client = Machine(new FakeExchange(_root.FullName), configured);
        const string api = "/api/v1/integration";
        const string customer = api + "/customers/{customerId:guid}/";
        using var integration = Machine(new FakeExchange(_root.FullName), configured);
        await Issue(admin, integration, false, false, ["platform:read"]);
        var metadata = factory.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>();
        var paths = new List<string>();
        foreach (var endpoint in metadata)
        {
            var route = endpoint.RoutePattern.RawText!.TrimEnd('/');
            var access = endpoint.Metadata.GetMetadata<CertificateAccess>();
            var scheme = endpoint.Metadata.GetMetadata<IAuthorizeData>()?.AuthenticationSchemes;
            if (access is null)
            {
                Assert.NotEqual(CertificateAuthentication.Method, scheme);
                continue;
            }
            Assert.Equal(CertificateAuthentication.Method, scheme);
            Assert.NotNull(endpoint.Metadata.GetMetadata<SkipResolvedRequestContextMetadata>());
            var method = Assert.Single(endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
            Assert.Equal(method == "POST", access.Write);
            Assert.Equal(route.StartsWith(api), access.AnyOf != null);
            paths.Add(method + " " + route);
            var url = System.Text.RegularExpressions.Regex.Replace(route, @"\{[^}]+\}", _ => Guid.NewGuid().ToString());
            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            request.Headers.Add("Cookie", "session=ignored");
            Assert.Equal(HttpStatusCode.Unauthorized, (await admin.SendAsync(request, Token)).StatusCode);
        }
        Assert.Equal(new[]
        {
            "GET " + Base, "GET " + Deploy + "/{id}", "POST " + Deploy,
            "GET " + api, "GET " + api + "/platform", "GET " + api + "/customers",
            "GET " + customer + "devices", "GET " + customer + "subscriptions", "GET " + customer + "requests",
            "GET " + customer + "billing-estimate", "GET " + customer + "activity"
        }.Order(), paths.Order());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Base, Token)).StatusCode);
        var row = await Issue(admin, client);
        var secret = client.DefaultRequestHeaders.Authorization!.Parameter!;
        Assert.StartsWith("stycert_", secret);
        var id = row.GetProperty("id").GetGuid();
        var stored = await factory.UseDatabaseAsync(db => db.CertificateCredentials.SingleAsync(c => c.Id == id, Token));
        Assert.Equal(32, stored.TokenHash.Length);
        Assert.Equal(CertificateAuthentication.Hash(secret), stored.TokenHash);
        Assert.Null(stored.LastUsedAt);
        var status = await client.GetFromJsonAsync<JsonElement>(Base, Token);
        Assert.Equal(CertificateTests.Host.InstanceId, status.GetProperty("instanceId").GetGuid());
        Assert.Equal(CertificateTests.Host.Hostname, status.GetProperty("hostname").GetString());
        Assert.Equal(CertificateTests.Host.ExternalHostname, status.GetProperty("externalHostname").GetString());
        Assert.Equal(2, status.GetProperty("credential").GetProperty("actions").GetArrayLength());
        Assert.False(status.GetProperty("certificate").TryGetProperty("issuer", out _));
        Assert.NotNull(await factory.UseDatabaseAsync(db => db.CertificateCredentials.Where(c => c.Id == id).Select(c => c.LastUsedAt).SingleAsync(Token)));
        foreach (var endpoint in metadata.Where(e => e.Metadata.GetMetadata<IAuthorizeData>() != null &&
            e.Metadata.GetMetadata<CertificateAccess>() == null))
        {
            var url = System.Text.RegularExpressions.Regex.Replace(endpoint.RoutePattern.RawText!, @"\{[^}]+\}",
                _ => Guid.NewGuid().ToString());
            foreach (var method in endpoint.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods)
            {
                foreach (var bearer in new[] { client, integration })
                {
                    using var request = new HttpRequestMessage(new HttpMethod(method), url);
                    using var response = await bearer.SendAsync(request, Token);
                    var expected = !configured && endpoint.Metadata.GetMetadata<CustomerAppRequired>() != null
                        ? HttpStatusCode.NotFound : HttpStatusCode.Unauthorized;
                    Assert.True(response.StatusCode == expected, $"{method} {url} returned {response.StatusCode}");
                }
            }
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(api, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await integration.GetAsync(Base, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await integration.PostAsJsonAsync(Deploy, new { }, Token)).StatusCode);
        Assert.DoesNotContain(secret, await admin.GetStringAsync(Admin, Token));
        client.DefaultRequestHeaders.Authorization = new("Bearer", secret[..^2] + "!!");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Base, Token)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        (await admin.DeleteAsync(Credentials + "/" + id, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Base, Token)).StatusCode);
        Assert.Equal(2, await factory.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a => a.TargetId == id, Token)));
        Assert.DoesNotContain(factory.Logs, line => line.Contains(secret));
    }

    [Fact]
    public async Task Mixed_credential_keeps_the_certificate_prefix_and_independent_grants()
    {
        using var admin = await factory.AddPartnerAsync();
        using var machine = Machine(new FakeExchange(_root.FullName));
        await Issue(admin, machine, true, false, ["platform:read"]);
        Assert.StartsWith("stycert_", machine.DefaultRequestHeaders.Authorization!.Parameter);
        var status = await machine.GetFromJsonAsync<JsonElement>(Base, Token);
        Assert.Equal("platform-certificate:read", Assert.Single(status.GetProperty("credential")
            .GetProperty("actions").EnumerateArray()).GetString());
        Assert.Equal(HttpStatusCode.OK, (await machine.GetAsync("/api/v1/integration/platform", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync("/api/v1/integration/customers", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.PostAsJsonAsync(Deploy, new { }, Token)).StatusCode);
    }

    [Fact]
    public async Task A_broken_customer_listener_does_not_hide_the_console_certificate()
    {
        using var admin = await factory.AddPartnerAsync();
        using var machine = Machine(new FakeExchange(_root.FullName));
        await Issue(admin, machine);
        var status = await machine.GetFromJsonAsync<JsonElement>(Base, Token);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("customerCertificateCode").ValueKind);

        Save("certificate-host.json", CertificateTests.Host with { CustomerHostname = "broken.example.test" });
        status = await machine.GetFromJsonAsync<JsonElement>(Base, Token);
        Assert.Equal(new string('a', 64), status.GetProperty("certificate").GetProperty("fingerprint").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("customerCertificate").ValueKind);
        Assert.Equal("LISTENER_CHECK_FAILED", status.GetProperty("customerCertificateCode").GetString());

        using var client = factory.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<CertificateExchange>(new FakeExchange(_root.FullName)))).CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var settings = await client.GetFromJsonAsync<JsonElement>(Admin, Token);
        Assert.True(settings.GetProperty("automatic").GetBoolean());
        Assert.Equal(new string('a', 64), settings.GetProperty("certificate").GetProperty("fingerprint").GetString());
        Assert.Contains("listener", settings.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Exact_admin_expiry_and_independent_permissions()
    {
        using var admin = await factory.AddPartnerAsync();
        using var machine = Machine(new FakeExchange(_root.FullName));
        foreach (var role in new[] { "Partner.DeviceOperator", "partner.admin", "Customer.Admin" })
        {
            using var other = role.StartsWith("Customer") ? (await factory.AddCustomerAsync(role)).Client : await factory.AddPartnerAsync(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Admin, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Credentials, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(Credentials, new { }, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(Admin + "/internal", new { }, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(Admin + "/preview", new { }, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(Admin + "/deployments", new { }, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync(Credentials + "/" + Guid.NewGuid(), Token)).StatusCode);
        }
        using (var other = await factory.AddPartnerAsync("Partner.DeviceOperator"))
            Assert.Equal(HttpStatusCode.Forbidden, (await other.DeleteAsync(Credentials + "/" + Guid.NewGuid() + "/record", Token)).StatusCode);
        foreach (var days in new[] { -1, 0 })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Credentials, new
                { name = "manager", canRead = true, expiresAt = DateTimeOffset.UtcNow.AddDays(days) }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Credentials,
            new { name = "manager", expiresAt = DateTimeOffset.UtcNow.AddDays(1) }, Token)).StatusCode);
        await Issue(admin, machine, write: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.PostAsJsonAsync(Deploy, new { }, Token)).StatusCode);
        var id = (await Issue(admin, machine, read: false)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync(Base, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync(Deploy + "/" + id, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await machine.PostAsJsonAsync(Deploy, new { }, Token)).StatusCode);
        await factory.UseDatabaseAsync(db => db.CertificateCredentials.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow.AddDays(-1)), Token));
        Assert.Equal(HttpStatusCode.Unauthorized, (await machine.PostAsJsonAsync(Deploy, new { }, Token)).StatusCode);
    }

    [Fact]
    public async Task A_credential_without_expiry_works_until_revoked_and_only_then_can_be_deleted()
    {
        using var admin = await factory.AddPartnerAsync();
        using var machine = Machine(new FakeExchange(_root.FullName));
        var created = await admin.PostAsJsonAsync(Credentials, new { name = "No end", canRead = true, canWrite = true }, Token);
        var data = await created.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("credential").GetProperty("expiresAt").ValueKind);
        var id = data.GetProperty("credential").GetProperty("id").GetGuid();
        machine.DefaultRequestHeaders.Authorization = new("Bearer", data.GetProperty("token").GetString());
        var status = await machine.GetFromJsonAsync<JsonElement>(Base, Token);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("credential").GetProperty("expiresAt").ValueKind);

        var record = Credentials + "/" + id + "/record";
        Assert.Equal("CREDENTIAL_ACTIVE", await Code(await admin.DeleteAsync(record, Token)));
        // A finished deployment keeps its own record when the credential is deleted.
        var deployment = new Platform.Core.Entities.CertificateDeployment
        {
            Id = Guid.NewGuid(), CredentialId = id, ExpectedFingerprint = "a", Fingerprint = "b", PreviousFingerprint = "a",
            State = "installing", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        await factory.UseDatabaseAsync(async db => { db.Add(deployment); return await db.SaveChangesAsync(Token); });
        (await admin.DeleteAsync(Credentials + "/" + id, Token)).EnsureSuccessStatusCode();
        Assert.Equal("DEPLOYMENT_RUNNING", await Code(await admin.DeleteAsync(record, Token)));
        await factory.UseDatabaseAsync(db => db.CertificateDeployments.Where(d => d.Id == deployment.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.State, "installed"), Token));
        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync(record, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync(record, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await machine.GetAsync(Base, Token)).StatusCode);
        Assert.DoesNotContain(id.ToString(), await admin.GetStringAsync(Admin, Token));
        Assert.Null(await factory.UseDatabaseAsync(db => db.CertificateDeployments.Where(d => d.Id == deployment.Id)
            .Select(d => d.CredentialId).SingleAsync(Token)));
        Assert.Contains("No end", await factory.UseDatabaseAsync(db => db.AuditEvents
            .Where(a => a.TargetId == id && a.Action == "certificate.credential.deleted").Select(a => a.Detail).SingleAsync(Token)));
        await factory.UseDatabaseAsync(db => db.CertificateDeployments.Where(d => d.Id == deployment.Id).ExecuteDeleteAsync(Token));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", false)]
    [InlineData("a", false)]
    public async Task Only_the_internal_certificate_renews_itself(string? saved, bool automatic)
    {
        using var client = Machine(new FakeExchange(_root.FullName));
        Save("certificate-host.json", CertificateTests.Host with { SavedFingerprint = saved });
        using var admin = await factory.AddPartnerAsync();
        var exchange = new FakeExchange(_root.FullName);
        using var app = factory.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<CertificateExchange>(exchange)));
        using var console = app.CreateClient();
        foreach (var header in admin.DefaultRequestHeaders) console.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        Assert.Equal(automatic, (await console.GetFromJsonAsync<JsonElement>(Admin, Token)).GetProperty("automatic").GetBoolean());
    }

    [Fact]
    public async Task Internal_switch_requires_user_confirmation_and_records_the_issued_leaf_even_after_renewal()
    {
        var host = new FakeExchange(_root.FullName);
        using var machine = Machine(host);
        using var admin = await factory.AddPartnerAsync();
        await Issue(admin, machine);
        const string path = Admin + "/internal";
        var id = Guid.NewGuid();
        var body = new { deploymentId = id, expectedFingerprint = host.Digest, confirm = true };
        Assert.Equal(HttpStatusCode.BadRequest, (await machine.PostAsJsonAsync(Deploy, body, Token)).StatusCode);
        Assert.False((await machine.PostAsJsonAsync(path, body, Token)).IsSuccessStatusCode);
        machine.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        Save("certificate-host.json", CertificateTests.Host with { SavedFingerprint = host.Digest });
        Assert.Equal(HttpStatusCode.BadRequest, (await machine.PostAsJsonAsync(path, body with { confirm = false }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await machine.PostAsJsonAsync(path, body with { expectedFingerprint = new string('b', 64) }, Token)).StatusCode);
        Save("inbox/backup.json", "");
        Assert.Equal(HttpStatusCode.Conflict, (await machine.PostAsJsonAsync(path, body, Token)).StatusCode);
        File.Delete(FileName("inbox/backup.json"));
        var result = await machine.PostAsJsonAsync(path, body, Token);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        var file = Assert.Single(Directory.GetFiles(FileName("inbox")));
        var request = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file));
        Assert.Equal(["requestId", "deploymentId", "expectedFingerprint", "mode"], request.EnumerateObject().Select(p => p.Name));
        Assert.Equal("internal", request.GetProperty("mode").GetString());
        File.Delete(file);
        Save("certificate-host.json", CertificateTests.Host);
        var issued = new string('c', 64);
        host.Digest = new string('d', 64);
        Save("certificate-result.json", new { requestId = request.GetProperty("requestId"), state = "installed", code = "", fingerprint = issued });
        var status = await machine.GetFromJsonAsync<JsonElement>(Admin, Token);
        Assert.True(status.GetProperty("automatic").GetBoolean());
        Assert.True(status.GetProperty("internalDeployment").GetBoolean());
        Assert.Equal(issued, status.GetProperty("deployment").GetProperty("fingerprint").GetString());
        Assert.Equal(HttpStatusCode.OK, (await machine.PostAsJsonAsync(path, body, Token)).StatusCode);
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
        var events = await factory.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == id).ToListAsync(Token));
        var actor = Assert.Single(events, e => e.Action == "certificate.requested").UserId;
        Assert.NotNull(actor);
        Assert.All(events, e => Assert.Equal(actor, e.UserId));
        Assert.Single(events, e => e.Action == "certificate.outcome" && e.Result == "success");
    }

    private static async Task<string> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("code").GetString()!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_is_read_only_then_console_uses_the_same_deployment_and_audits_the_user(bool pem)
    {
        var host = new FakeExchange(_root.FullName);
        using var client = Machine(host);
        using var admin = await factory.AddPartnerAsync();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var input = CertificateTests.Material("chain");
        var (chain, key) = CertificateMaterial.Open(input, CertificateTests.Host);
        Dictionary<string, string> files = pem ? new() { ["chain"] = chain, ["key"] = key }
            : new() { ["pfx"] = input.Pfx, ["password"] = input.Password };
        var before = await factory.UseDatabaseAsync(db => db.CertificateDeployments.CountAsync(Token));
        var preview = await client.PostAsJsonAsync(Admin + "/preview", files, Token);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("no-store", preview.Headers.CacheControl?.ToString());
        var data = await preview.Content.ReadFromJsonAsync<JsonElement>(Token);
        var certificate = data.GetProperty("certificate");
        Assert.Equal(input.Fingerprint, certificate.GetProperty("fingerprint").GetString());
        Assert.Contains("Test CA", certificate.GetProperty("issuer").GetString());
        Assert.Equal(2, certificate.GetProperty("dnsNames").GetArrayLength());
        Assert.True(certificate.GetProperty("notAfter").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
        Assert.Equal(before, await factory.UseDatabaseAsync(db => db.CertificateDeployments.CountAsync(Token)));

        var id = data.GetProperty("deploymentId").GetGuid();
        files["deploymentId"] = id.ToString();
        files["fingerprint"] = input.Fingerprint;
        files["expectedFingerprint"] = data.GetProperty("expectedFingerprint").GetString()!;
        Task<HttpResponseMessage> Post() => client.PostAsJsonAsync(Admin + "/deployments", files, Token);
        host.Digest = new string('b', 64);
        Assert.Equal("CERTIFICATE_CHANGED", await Code(await Post()));
        host.Digest = input.ExpectedFingerprint;
        Save("inbox/settings.json", "");
        Assert.Equal("PLATFORM_BUSY", await Code(await Post()));
        File.Delete(FileName("inbox/settings.json"));
        var result = await Post();
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        Assert.Equal("no-store", result.Headers.CacheControl?.ToString());
        Assert.Null(await factory.UseDatabaseAsync(db => db.CertificateDeployments.Where(d => d.Id == id)
            .Select(d => d.CredentialId).SingleAsync(Token)));
        var request = Assert.Single(Directory.GetFiles(FileName("inbox")));
        var handover = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(request));
        Assert.Equal(chain, handover.GetProperty("chain").GetString());
        Assert.Equal(key, handover.GetProperty("key").GetString());
        Assert.DoesNotContain(input.Password, handover.ToString());
        File.Delete(request);
        host.Digest = input.Fingerprint;
        Save("certificate-result.json", new { requestId = handover.GetProperty("requestId"), state = "installed", code = "" });
        var status = await client.GetStringAsync(Admin, Token);
        Assert.Contains("installed", status);
        var events = await factory.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == id).ToListAsync(Token));
        var actor = Assert.Single(events, e => e.Action == "certificate.requested").UserId;
        Assert.NotNull(actor);
        Assert.Equal(actor, Assert.Single(events, e => e.Action == "certificate.outcome").UserId);
        Assert.All(events, e => Assert.Equal(actor, e.UserId));
        foreach (var secret in new[] { input.Password, input.Pfx, "BEGIN PRIVATE KEY", key.Split('\n')[1] })
        {
            Assert.DoesNotContain(secret, data.ToString() + await result.Content.ReadAsStringAsync(Token) + status);
            Assert.DoesNotContain(events, row => row.Detail!.Contains(secret));
            Assert.DoesNotContain(factory.Logs, line => line.Contains(secret));
        }
    }

    [Fact]
    public async Task Invalid_uploads_never_reach_the_inbox()
    {
        using var admin = await factory.AddPartnerAsync();
        using var client = Machine(new FakeExchange(_root.FullName));
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var input = CertificateTests.Material();
        var (chain, key) = CertificateMaterial.Open(input, CertificateTests.Host);
        var (_, otherKey) = CertificateMaterial.Open(CertificateTests.Material(), CertificateTests.Host);
        foreach (var invalid in new object[] { new { chain, key = otherKey }, new { chain, key = key + key },
            new { chain = chain + key, key }, new { chain, key = key.Replace("PRIVATE KEY", "ENCRYPTED PRIVATE KEY") },
            new { chain, key = new string('a', 32769) }, new { chain, key, input.Pfx, input.Password },
            new { input.Pfx, password = "wrong" }, new { input.Pfx, input.Password, extra = 1 } })
        {
            var response = await client.PostAsJsonAsync(Admin + "/preview", invalid, Token);
            Assert.True(response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest);
            Assert.DoesNotContain("PRIVATE KEY", await response.Content.ReadAsStringAsync(Token));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Admin + "/deployments", new { chain, key }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsJsonAsync(Admin + "/preview", new string('x', 1450001), Token)).StatusCode);
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
    }

    [Fact]
    public async Task Refusals_do_not_publish_material()
    {
        using var admin = await factory.AddPartnerAsync();
        var host = new FakeExchange(_root.FullName);
        using var machine = Machine(host);
        await Issue(admin, machine);
        var input = CertificateTests.Material();
        async Task<string> Post(DeploymentInput value) => await Code(await machine.PostAsJsonAsync(Deploy, value, Token));
        Assert.Equal("DEPLOYMENT_NOT_FOUND", await Code(await machine.GetAsync(Deploy + "/" + Guid.NewGuid(), Token)));
        Assert.Equal("VALIDATION_ERROR", await Post(input with { DeploymentId = "bad-id" }));
        Assert.Equal("VALIDATION_ERROR", await Post(input with { ExpectedFingerprint = new string('A', 64) }));
        Assert.Equal("CERTIFICATE_CHANGED", await Post(input with { ExpectedFingerprint = new string('0', 64) }));
        Assert.Equal("FINGERPRINT_MISMATCH", await Post(input with { Fingerprint = input.ExpectedFingerprint }));
        Assert.Equal("CERTIFICATE_INVALID", await Post(input with { Password = "bad" }));
        Assert.Equal("HOSTNAME_MISMATCH", await Post(CertificateTests.Material("external")));
        using (File.Open(FileName("maintenance.lock"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal("PLATFORM_BUSY", await Post(input));
        host.Digest = null;
        Assert.Equal("LISTENER_CHECK_FAILED", await Post(input));
        Save("certificate-host.json", CertificateTests.Host with { Hostname = "" });
        Assert.Equal("HOSTNAME_NOT_SET", await Post(input));
        File.Delete(FileName("certificate-host.json"));
        Assert.Equal("HTTPS_NOT_MANAGED", await Post(input));
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
    }

    [Fact]
    public async Task Concurrent_replays_publish_once_and_observe_one_result_then_trim_history()
    {
        using var admin = await factory.AddPartnerAsync();
        var host = new FakeExchange(_root.FullName);
        using var machine = Machine(host);
        await Issue(admin, machine);
        var input = CertificateTests.Material();
        var id = Guid.Parse(input.DeploymentId);
        Task<HttpResponseMessage> Post(DeploymentInput value) => machine.PostAsJsonAsync(Deploy, value, Token);
        var attempts = await Task.WhenAll(Post(input), Post(input));
        Assert.All(attempts, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        Assert.Equal(await attempts[0].Content.ReadAsStringAsync(Token), await attempts[1].Content.ReadAsStringAsync(Token));
        var request = Assert.Single(Directory.GetFiles(FileName("inbox")));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(request));
        var handover = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(request));
        Assert.DoesNotContain(input.Password, handover.ToString());
        Assert.Contains("BEGIN PRIVATE KEY", handover.GetProperty("key").GetString());
        Assert.Equal("DEPLOYMENT_RUNNING", await Code(await Post(input with { DeploymentId = Guid.NewGuid().ToString() })));
        Assert.Equal("DEPLOYMENT_CONFLICT", await Code(await Post(input with { ExpectedFingerprint = input.Fingerprint })));
        Assert.Equal("DEPLOYMENT_CONFLICT", await Code(await Post(input with { Fingerprint = input.ExpectedFingerprint })));
        File.Delete(request);
        host.Digest = input.Fingerprint;
        Save("certificate-result.json", new { requestId = handover.GetProperty("requestId"), state = "installed", code = "" });
        var reads = await Task.WhenAll(machine.GetStringAsync(Deploy + "/" + id, Token), machine.GetStringAsync(Deploy + "/" + id, Token));
        Assert.Equal(reads[0], reads[1]);
        Assert.Contains("installed", reads[0]);
        Assert.Equal(reads[0], await (await Post(input with { Pfx = "invalid", Password = "" })).Content.ReadAsStringAsync(Token));
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
        var audit = await factory.UseDatabaseAsync(db => db.AuditEvents.Where(a => a.TargetId == id).ToListAsync(Token));
        Assert.Single(audit, a => a.Action == "certificate.requested");
        Assert.Single(audit, a => a.Action == "certificate.outcome");
        foreach (var secret in new[] { input.Password, input.Pfx, "BEGIN PRIVATE KEY" })
        {
            Assert.DoesNotContain(audit, a => a.Detail!.Contains(secret));
            Assert.DoesNotContain(factory.Logs, line => line.Contains(secret));
            Assert.DoesNotContain(secret, reads[0]);
        }
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.OK, (await Post(input with { DeploymentId = Guid.NewGuid().ToString() })).StatusCode);
        Assert.Equal(20, await factory.UseDatabaseAsync(db => db.CertificateDeployments.CountAsync(Token)));
        Assert.Equal("DEPLOYMENT_NOT_FOUND", await Code(await machine.GetAsync(Deploy + "/" + id, Token)));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Platform.API.Routes;
using Platform.API.Services;
using Platform.API.Services.Billing;
using Platform.API.Services.Certificates;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class MachineBearerTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Entra_skips_both_prefixes_and_every_machine_route()
    {
        var services = factory.Services;
        var scheme = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync(JwtBearerDefaults.AuthenticationScheme);
        Assert.NotNull(scheme);
        var options = services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(scheme.Name);
        var endpoints = services.GetRequiredService<EndpointDataSource>().Endpoints;
        async Task Skipped(Endpoint endpoint, string value)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.SetEndpoint(endpoint);
            http.Request.Headers.Authorization = "Bearer " + value;
            var context = new MessageReceivedContext(http, scheme, options);
            await options.Events.MessageReceived(context);
            Assert.True(context.Result?.None);
            Assert.Null(context.Token);
        }
        var normal = endpoints.OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == "/api/v1/me");
        foreach (var certificate in new[] { false, true })
            await Skipped(normal, CertificateAuthentication.Issue(Guid.NewGuid(), certificate));
        foreach (var endpoint in endpoints.Where(e => e.Metadata.GetMetadata<CertificateAccess>() != null))
            await Skipped(endpoint, "header.payload.signature");
    }
}

public sealed class IntegrationTests(DatabaseFactory factory) : IClassFixture<DatabaseFactory>
{
    private const string Root = "/api/v1/integration";
    private const string Customers = Root + "/customers";
    private const string Credentials = "/api/v1/admin/certificate/credentials";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly Dictionary<string, string> Data = new()
    {
        ["devices"] = "devices:read", ["subscriptions"] = "subscriptions:read", ["requests"] = "requests:read",
        ["billing-estimate"] = "billing:read", ["activity"] = "activity:read"
    };

    private static async Task<Guid> Issue(HttpClient admin, HttpClient client, string[] actions, Guid[]? customerIds = null, bool canRead = false)
    {
        var response = await admin.PostAsJsonAsync(Credentials, new { name = "Reader", actions, customerIds, canRead }, Token);
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var secret = data.GetProperty("token").GetString()!;
        Assert.StartsWith(canRead ? "stycert_" : "styapi_", secret);
        client.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        var row = data.GetProperty("credential");
        Assert.Equal(actions, row.GetProperty("actions").Deserialize<string[]>());
        Assert.Equal(customerIds, row.GetProperty("customerIds").Deserialize<Guid[]>());
        return row.GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> Get(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    [Theory]
    [InlineData("customers:read")]
    [InlineData("devices:read")]
    [InlineData("subscriptions:read")]
    [InlineData("requests:read")]
    [InlineData("billing:read")]
    [InlineData("activity:read")]
    [InlineData("platform:read")]
    public async Task Each_grant_allows_only_its_resource_and_permitted_customer_discovery(string action)
    {
        using var admin = await factory.AddPartnerAsync();
        var customer = (await factory.AddCustomerAsync(configure: c => c.AllowedModules = [])).Customer;
        using var client = factory.Factory.CreateClient();
        var platform = action == "platform:read";
        await Issue(admin, client, [action], platform ? null : [customer.Id]);
        var profile = await Get(client, Root);
        Assert.Equal("Reader", profile.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("expiresAt").ValueKind);
        Assert.Equal(action, profile.GetProperty("actions")[0].GetString());
        Assert.Equal(platform ? [] : new[] { customer.Id }, profile.GetProperty("customerIds").Deserialize<Guid[]>());
        Assert.Equal(platform ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await client.GetAsync(Root + "/platform", Token)).StatusCode);
        Assert.Equal(platform ? HttpStatusCode.Forbidden : HttpStatusCode.OK, (await client.GetAsync(Customers, Token)).StatusCode);
        foreach (var (path, permission) in Data)
        {
            var url = $"{Customers}/{customer.Id}/{path}";
            Assert.Equal(action == permission ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await client.GetAsync(url, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await client.PostAsJsonAsync(url, new { }, Token)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/platform-certificate", Token)).StatusCode);
        Assert.Empty(factory.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Scope_and_customer_status_are_read_again_for_every_page_and_resource()
    {
        using var admin = await factory.AddPartnerAsync();
        using var client = factory.Factory.CreateClient();
        using var all = factory.Factory.CreateClient();
        await Issue(admin, all, ["customers:read"]);
        var first = (await factory.AddCustomerAsync()).Customer.Id;
        var second = (await factory.AddCustomerAsync(configure: c => c.Status = "suspended")).Customer.Id;
        var other = (await factory.AddCustomerAsync()).Customer.Id;
        var deleted = new Customer { Id = Guid.NewGuid(), TenantId = Guid.NewGuid().ToString(), Name = "Removed" };
        await factory.UseDatabaseAsync(async db => { db.Add(deleted); return await db.SaveChangesAsync(Token); });
        var id = await Issue(admin, client, IntegrationActions.All, [first, second, deleted.Id]);
        var audit = await factory.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.TargetId == id, Token));
        Assert.Contains(first.ToString(), audit.Detail);
        Assert.Contains("devices:read", audit.Detail);
        await factory.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == deleted.Id).ExecuteDeleteAsync(Token));
        var metadata = await Get(admin, Credentials);
        var entry = metadata.EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        Assert.Equal(3, entry.GetProperty("customerIds").GetArrayLength());
        Assert.DoesNotContain("token", metadata.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var before = await factory.UseDatabaseAsync(db => db.AuditEvents.CountAsync(Token));
        var unrestricted = await Get(all, Customers);
        Assert.Contains(other.ToString(), unrestricted.GetRawText());
        Assert.Equal(JsonValueKind.Null, (await Get(all, Root)).GetProperty("customerIds").ValueKind);
        var page = await Get(client, Customers + "?limit=1");
        var cursor = page.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        var last = await Get(client, Customers + "?limit=1&cursor=" + cursor);
        Assert.Equal(JsonValueKind.Null, last.GetProperty("nextCursor").ValueKind);
        var items = new[] { page.GetProperty("items")[0], last.GetProperty("items")[0] };
        Assert.Equal(new[] { first, second }.Order(), items.Select(x => x.GetProperty("id").GetGuid()));
        Assert.Equal("suspended", items.Single(x => x.GetProperty("id").GetGuid() == second).GetProperty("status").GetString());
        Assert.DoesNotContain("tenantId", page.GetRawText());
        Assert.True(items.All(x => x.TryGetProperty("modules", out _)));
        foreach (var path in Data.Keys)
        {
            async Task<string> Missing(Guid missing)
            {
                var response = await client.GetAsync($"{Customers}/{missing}/{path}", Token);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                return await response.Content.ReadAsStringAsync(Token);
            }
            Assert.Equal(await Missing(other), await Missing(Guid.NewGuid()));
            Assert.Equal(await Missing(other), await Missing(deleted.Id));
            Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"{Customers}/{second}/{path}", Token)).StatusCode);
        }
        await factory.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == first)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"{Customers}/{first}/devices", Token)).StatusCode);
        Assert.Equal(before, await factory.UseDatabaseAsync(db => db.AuditEvents.CountAsync(Token)));
        Assert.NotNull(await factory.UseDatabaseAsync(db => db.CertificateCredentials.Where(c => c.Id == id)
            .Select(c => c.LastUsedAt).SingleAsync(Token)));
    }

    [Fact]
    public async Task Requests_and_activity_list_only_changes_since_a_time()
    {
        using var admin = await factory.AddPartnerAsync();
        using var client = factory.Factory.CreateClient();
        var customer = (await factory.AddCustomerAsync()).Customer.Id;
        var other = (await factory.AddCustomerAsync()).Customer.Id;
        await Issue(admin, client, IntegrationActions.All, [customer]);
        var since = new DateTimeOffset(2027, 1, 31, 8, 0, 0, TimeSpan.Zero);
        Guid[] recent = [Guid.NewGuid(), Guid.NewGuid()];
        await factory.UseDatabaseAsync(async db =>
        {
            foreach (var (id, owner, time) in new[] { (recent[0], customer, since), (recent[1], customer, since.AddHours(1)),
                (Guid.NewGuid(), customer, since.AddTicks(-10)), (Guid.NewGuid(), other, since.AddHours(1)) })
            {
                db.Add(new LicenseCommerceAction { Id = id, CustomerId = owner, Status = "approved", CreatedAt = since.AddDays(-9), UpdatedAt = time });
                db.Add(new AuditEvent { Id = id, CustomerId = owner, Action = "licenses.commerce_action.created", CreatedAt = time });
            }
            return await db.SaveChangesAsync(Token);
        });
        foreach (var path in new[] { "requests", "activity" })
        {
            var url = $"{Customers}/{customer}/{path}?limit=1&since=2027-01-31T08:00:00Z";
            var first = await Get(client, url);
            var last = await Get(client, url + "&cursor=" + first.GetProperty("nextCursor").GetString());
            Assert.Equal(JsonValueKind.Null, last.GetProperty("nextCursor").ValueKind);
            Assert.Equal(recent.Order(), new[] { first, last }.Select(page => page.GetProperty("items")[0].GetProperty("id").GetGuid()));
            Assert.Single((await Get(client, $"{Customers}/{customer}/{path}?since=2027-01-31T08:00:00.000001Z")).GetProperty("items").EnumerateArray());
            foreach (var bad in new[] { "", "yesterday", "2027-01-31", "2027-01-31T08:00:00", "2027-01-31T08:00:00%2B01:00", "2027-01-31T08:00:00Z&since=2027-01-31T08:00:00Z" })
                Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Customers}/{customer}/{path}?since={bad}", Token)).StatusCode);
        }
        foreach (var path in new[] { "", $"/{customer}/devices", $"/{customer}/subscriptions", $"/{customer}/billing-estimate" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Customers}{path}?since=2027-01-31T08:00:00Z", Token)).StatusCode);
    }

    [Fact]
    public async Task Lists_return_only_scoped_public_fields_and_selling_prices_across_pages()
    {
        using var admin = await factory.AddPartnerAsync();
        using var client = factory.Factory.CreateClient();
        var customer = (await factory.AddCustomerAsync(configure: c => { c.AllowedModules = []; c.BillingMarkupPercent = 25; })).Customer.Id;
        var other = (await factory.AddCustomerAsync()).Customer.Id;
        await Issue(admin, client, IntegrationActions.All, [customer]);
        var now = DateTimeOffset.UtcNow;
        await factory.UseDatabaseAsync(async db =>
        {
            var list = new PriceListUpload { Market = "AT", Month = Regions.Month, FileName = "synthetic.csv", Sha256 = "", Active = true, Status = "completed" };
            db.Add(list);
            db.Add(new PriceListItem { UploadId = list.Id, RowNumber = 1, Market = "AT", ProductId = "TEST", SkuId = "1",
                TermDuration = "P1M", BillingPlan = "MONTHLY", Segment = "COMMERCIAL", Currency = "EUR",
                EffectiveStart = Regions.Month, UnitPrice = 8, ErpPrice = 99 });
            foreach (var id in new[] { other, customer, customer })
            {
                var label = id == other ? "outside" : Guid.NewGuid().ToString();
                db.Add(new AutopilotPartnerCenterDevice { Id = Guid.NewGuid(), CustomerId = id, PartnerCenterDeviceId = label,
                    Serial = label, HardwareHash = "private", WindowsProductId = "private", SyncedAt = now });
                db.Add(new LicenseSubscription { Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = label,
                    FriendlyName = label, RawPayload = """{"private":true}""", Status = "active", Quantity = 3,
                    TermDuration = "P1M", BillingCycle = "monthly", OfferId = "TEST:1", LastSeenAt = now,
                    CommitmentEndAt = new DateTimeOffset(2027, 6, 30, 23, 59, 59, TimeSpan.Zero) });
                db.Add(new LicenseCommerceAction { Id = Guid.NewGuid(), CustomerId = id, TargetSkuId = label, Status = "approved",
                    Metadata = """{"private":true,"offerChecked":true}""", ProviderResponseRaw = "private", ConfirmationNote = "private",
                    FailureReason = "private", CreatedAt = now, UpdatedAt = now });
                db.Add(new AuditEvent { Id = Guid.NewGuid(), CustomerId = id, Action = "licenses.commerce_action.created",
                    Detail = """{"private":true}""", TargetType = "private", Result = "private", CreatedAt = now });
            }
            return await db.SaveChangesAsync(Token);
        });
        foreach (var path in Data.Keys)
        {
            var url = $"{Customers}/{customer}/{path}?limit=1";
            var page = await Get(client, url);
            var cursor = page.GetProperty("nextCursor").GetString();
            Assert.NotNull(cursor);
            var last = await Get(client, url + "&cursor=" + cursor);
            Assert.Equal(JsonValueKind.Null, last.GetProperty("nextCursor").ValueKind);
            var firstItem = Assert.Single(page.GetProperty("items").EnumerateArray());
            var lastItem = Assert.Single(last.GetProperty("items").EnumerateArray());
            Assert.NotEqual(firstItem.GetProperty("id").GetString(), lastItem.GetProperty("id").GetString());
            foreach (var item in new[] { firstItem, lastItem })
            {
                Assert.DoesNotContain("outside", item.GetRawText());
                Assert.DoesNotContain("private", item.GetRawText());
                if (path == "requests") Assert.False(item.TryGetProperty("offerChecked", out _));
                if (path == "subscriptions") Assert.Equal("2027-06-30T23:59:59+00:00", item.GetProperty("commitmentEndAt").GetString());
                if (path == "devices") Assert.True(item.GetProperty("hardwareHashPresent").GetBoolean());
                if (path == "activity") Assert.Equal("Recorded a request.", item.GetProperty("message").GetString());
                if (path == "billing-estimate")
                {
                    Assert.Equal(new[] { "billingCycle", "currency", "id", "total", "unitPrice" }, item.EnumerateObject().Select(p => p.Name).Order());
                    Assert.Equal(10, item.GetProperty("unitPrice").GetDecimal());
                    Assert.Equal(30, item.GetProperty("total").GetDecimal());
                }
            }
        }
        Assert.Empty(factory.PartnerCenter.Calls);
    }

    [Fact]
    public void Activity_never_reports_a_skipped_sync_as_successful()
    {
        static string Result(string action) => JsonSerializer.SerializeToElement(
            IntegrationRoutes.Activity(Guid.NewGuid(), DateTimeOffset.UtcNow, action, "success")).GetProperty("result").GetString()!;
        Assert.Equal("skipped", Result("licenses.sync.skipped"));
        Assert.Equal("success", Result("licenses.sync.completed"));
    }

    [Fact]
    public async Task Invalid_grants_queries_and_inactive_bearers_fail_closed()
    {
        using var admin = await factory.AddPartnerAsync();
        using var client = factory.Factory.CreateClient();
        foreach (var input in new object[]
        {
            new { name = "Invalid", actions = new[] { "devices:write" }, canRead = true },
            new { name = "Invalid", actions = new[] { "customers:read" }, customerIds = Array.Empty<Guid>() },
            new { name = "Invalid", actions = new[] { "requests:read" }, customerIds = new[] { Guid.NewGuid() } },
            new { name = "Invalid", actions = new[] { "platform:read" }, customerIds = new[] { Guid.NewGuid() } }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Credentials, input, Token)).StatusCode);

        var id = await Issue(admin, client, ["customers:read"]);
        const string guests = "/api/v1/admin/customer-sign-in";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(guests + "/guests", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"{guests}/{Guid.NewGuid()}/guests/{Guid.NewGuid()}",
            new { expectedSuspendedAt = (string?)null, suspended = true }, Token)).StatusCode);
        foreach (var query in new[] { "limit=0", "limit=201", "limit=-1", "limit=1&limit=2", "cursor=x", "action=other" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Customers + "?" + query, Token)).StatusCode);
        await Get(client, Customers + "?limit=200");
        var secret = client.DefaultRequestHeaders.Authorization!.Parameter!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", secret.Replace("styapi_", "stycert_"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Root, Token)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        (await admin.DeleteAsync(Credentials + "/" + id, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Root, Token)).StatusCode);
        var next = await Issue(admin, client, ["platform:read"], canRead: true);
        await Get(client, Root + "/platform");
        await factory.UseDatabaseAsync(db => db.CertificateCredentials.Where(c => c.Id == next)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow.AddDays(-1)), Token));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Root, Token)).StatusCode);
        Assert.DoesNotContain(factory.Logs, line => line.Contains(secret));
    }

    [Fact]
    public async Task Platform_exposes_only_versions_and_never_queues_an_update()
    {
        using var admin = await factory.AddPartnerAsync();
        var directory = Directory.CreateTempSubdirectory("integration-platform-");
        try
        {
            var exchange = new UpdateExchange(directory.FullName, "1.0.0");
            using var host = factory.Factory.WithWebHostBuilder(b => b.UseSetting("STYRIMP_VERSION", "1.0.0")
                .ConfigureTestServices(s => s.AddSingleton(exchange)));
            using var client = host.CreateClient();
            await Issue(admin, client, ["platform:read"]);
            var before = await Get(client, Root + "/platform");
            Assert.Equal(JsonValueKind.Null, before.GetProperty("availableVersion").ValueKind);
            var status = new UpdateStatus("available", "1.0.0", new UpdateRelease("1.1.0", 1, "private"), Repository: "private");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "status.json"), JsonSerializer.Serialize(status), Token);
            var after = await Get(client, Root + "/platform");
            Assert.Equal(2, after.EnumerateObject().Count());
            Assert.Equal("1.0.0", after.GetProperty("installedVersion").GetString());
            Assert.Equal("1.1.0", after.GetProperty("availableVersion").GetString());
            Assert.False(exchange.Queued);
        }
        finally { directory.Delete(true); }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Successful_reads_share_a_per_credential_minute_limit()
    {
        using var admin = await factory.AddPartnerAsync();
        var clock = new Clock();
        using var host = factory.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(new CredentialRateLimit(clock))));
        using var client = host.CreateClient();
        using var other = host.CreateClient();
        await Issue(admin, client, ["devices:read", "platform:read"]);
        await Issue(admin, other, ["customers:read"]);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Customers}/{Guid.NewGuid()}/devices", Token)).StatusCode);
        for (var i = 0; i < 120; i++) await Get(client, i % 2 == 0 ? Root : Root + "/platform");
        var limited = await client.GetAsync(Customers, Token);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        await Get(other, Root);
        clock.Now = clock.Now.AddMinutes(1);
        await Get(client, Root);
    }
}

public sealed class ApiCredentialMigrationTests(DatabaseFactory factory) : IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task Old_rows_and_old_inserts_keep_only_their_certificate_rights()
    {
        var token = TestContext.Current.CancellationToken;
        static string OriginalToken(Guid id) =>
            $"stycert_{id:D}.{WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))}";
        var readId = Guid.NewGuid();
        var writeId = Guid.NewGuid();
        var read = OriginalToken(readId);
        var write = OriginalToken(writeId);
        await factory.UseDatabaseAsync(async db =>
        {
            Task<int> OldInsert(Guid id, string value, bool canRead) => db.Database.ExecuteSqlAsync($"""
                INSERT INTO certificate_credentials (id, name, token_hash, can_read, can_write, created_at, expires_at)
                VALUES ({id}, 'Legacy', {SHA256.HashData(Encoding.ASCII.GetBytes(value))}, {canRead}, {!canRead}, now(), 'infinity')
                """, token);
            // This fixture owns an empty disposable database.
            await db.Database.MigrateAsync("20261227095358_AllowConsoleCertificateDeployments", token);
            await OldInsert(readId, read, true);
            await db.Database.MigrateAsync(token);
            await OldInsert(writeId, write, false);
            var rows = await db.CertificateCredentials.ToListAsync(token);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => { Assert.Empty(row.Actions); Assert.Null(row.CustomerIds); });
            return true;
        });

        using var machine = factory.Factory.CreateClient();
        const string certificate = "/api/v1/platform-certificate";
        machine.DefaultRequestHeaders.Authorization = new("Bearer", read);
        // No HTTPS service is configured here. Only a permitted read can reach that check.
        Assert.Equal(HttpStatusCode.Conflict, (await machine.GetAsync(certificate, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.PostAsJsonAsync(certificate + "/deployments", new { }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync("/api/v1/integration", token)).StatusCode);
        machine.DefaultRequestHeaders.Authorization = new("Bearer", write);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync(certificate, token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await machine.PostAsJsonAsync(certificate + "/deployments", new { }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await machine.GetAsync("/api/v1/integration/customers", token)).StatusCode);
    }
}

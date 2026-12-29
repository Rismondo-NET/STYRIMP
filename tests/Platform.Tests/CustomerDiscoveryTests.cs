using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Routes;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class CustomerDiscoveryTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Path = "/api/v1/admin/customers/partner-center";
    private const string Tenant = "00000000-0000-0000-0000-000000000042";

    [Fact]
    public async Task Only_partner_admin_can_read_the_list()
    {
        var before = host.PartnerCenter.Calls.Count;
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        Assert.Equal(HttpStatusCode.Forbidden, (await device.GetAsync(Path, Token)).StatusCode);
        foreach (var role in new[] { "Customer.Admin", "Customer.Viewer", "Customer.DeviceOperator", "Customer.BillingReader", "Customer.LicenseManager" })
        {
            var customer = await host.AddCustomerAsync(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(Path, Token)).StatusCode);
        }
        Assert.Equal(before, host.PartnerCenter.Calls.Count);
    }

    [Fact]
    public async Task Only_complete_reads_are_shared_and_local_matches_are_always_current()
    {
        var admin = await host.AddPartnerAsync();
        var suspended = (await host.AddCustomerAsync(configure: c => c.Status = "suspended")).Customer;
        var active = (await host.AddCustomerAsync()).Customer;
        var before = host.PartnerCenter.Calls.Count;
        Task<(int, int, int)> Counts() => host.UseDatabaseAsync(async db =>
            (await db.Customers.CountAsync(Token), await db.Users.CountAsync(Token), await db.AuditEvents.CountAsync(Token)));
        var counts = await Counts();
        foreach (var code in new[] { 429, 401, 500 })
        {
            host.PartnerCenter.Customers = _ => throw new PartnerCenterApiException("private text", "private text", (HttpStatusCode)code, "12");
            var error = await admin.GetAsync(Path, Token);
            Assert.Equal(code == 429 ? 429 : 502, (int)error.StatusCode);
            if (code == 429) Assert.Equal("12", error.Headers.RetryAfter?.ToString());
            Assert.DoesNotContain("private text", await error.Content.ReadAsStringAsync(Token));
        }

        var pending = new TaskCompletionSource<IReadOnlyCollection<PartnerCenterCustomer>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.Customers = _ => { started.TrySetResult(); return pending.Task; };
        var first = admin.GetAsync(Path, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var second = admin.GetAsync(Path, Token);
        var other = new PartnerCenterCustomer(Guid.Parse(Tenant), "snow   BANK", "shared.example", "advisor");
        pending.SetResult([
            new(Guid.Parse(active.TenantId), "Snow Bank", "snow.example", "reseller"),
            new(Guid.Parse(suspended.TenantId), "Ice", "shared.example", null),
            other, other,
            new(Guid.Parse("00000000-0000-0000-0000-000000000043"), "Cloud", "shared.example", null)
        ]);
        var response = (await first).EnsureSuccessStatusCode();
        (await second).EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var rows = body.GetProperty("items");
        Assert.Equal(4, rows.GetArrayLength());
        Assert.Equal(active.Id, rows[0].GetProperty("customerId").GetGuid());
        Assert.True(rows[0].GetProperty("possibleDuplicate").GetBoolean());
        Assert.Equal("suspended", rows[1].GetProperty("status").GetString());
        Assert.Null(rows[2].GetProperty("customerId").GetString());
        Assert.Contains("more than once", rows[2].GetProperty("duplicateReason").GetString());
        Assert.False(rows[3].GetProperty("possibleDuplicate").GetBoolean());
        Assert.Null(rows[3].GetProperty("customerId").GetString());
        Assert.Equal(counts, await Counts());

        var added = await host.AddCustomerAsync(configure: c => c.TenantId = Tenant);
        var again = await admin.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.Equal(body.GetProperty("readAt").GetString(), again.GetProperty("readAt").GetString());
        Assert.Equal(added.Customer.Id, again.GetProperty("items")[2].GetProperty("customerId").GetGuid());
        Assert.Equal(before + 4, host.PartnerCenter.Calls.Count);
        Assert.All(host.PartnerCenter.Calls.Skip(before), call => Assert.Equal(nameof(IPartnerCenterAdapter.GetCustomersAsync), call.Method));
    }
}

public sealed class CustomerDiscoveryEdgeTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Path = "/api/v1/admin/customers/partner-center";

    [Fact]
    public async Task One_tenant_with_several_records_or_notations_is_one_complete_row()
    {
        var admin = await host.AddPartnerAsync();
        var tenant = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
        await host.AddCustomerAsync(configure: c => { c.TenantId = tenant.ToString().ToUpperInvariant(); c.Status = "suspended"; });
        var active = (await host.AddCustomerAsync(configure: c => c.TenantId = tenant.ToString())).Customer;
        host.PartnerCenter.Customers = _ => Task.FromResult<IReadOnlyCollection<PartnerCenterCustomer>>([
            new(tenant, null, null, "reseller"), new(tenant, "Alpine", "alpine.example", "advisor"),
            new(Guid.Parse("00000000-0000-0000-0000-0000000000ab"), "alpine", null, null)]);
        var rows = (await admin.GetFromJsonAsync<JsonElement>(Path, Token)).GetProperty("items");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal(active.Id, rows[0].GetProperty("customerId").GetGuid());
        Assert.Equal("Alpine", rows[0].GetProperty("name").GetString());
        Assert.Equal("alpine.example", rows[0].GetProperty("domain").GetString());
        Assert.Equal("reseller, advisor", rows[0].GetProperty("relationship").GetString());
        Assert.All(rows.EnumerateArray(), row => Assert.Contains("same name", row.GetProperty("duplicateReason").GetString()));
        var refused = await (await host.AddPartnerAsync("Partner.DeviceOperator")).GetAsync(Path, Token);
        Assert.True(refused.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Waiting_requests_share_a_read_that_survives_the_first_request()
    {
        var pending = new TaskCompletionSource<IReadOnlyCollection<PartnerCenterCustomer>>();
        host.PartnerCenter.Customers = token => pending.Task.WaitAsync(token);
        using var scope = host.Factory.Services.CreateScope();
        var adapter = scope.ServiceProvider.GetRequiredService<IPartnerCenterAdapter>();
        var cache = ActivatorUtilities.CreateInstance<CustomerDiscoveryCache>(host.Factory.Services);
        var before = host.PartnerCenter.Calls.Count;
        using var closed = new CancellationTokenSource();
        var first = cache.ReadAsync(adapter, closed.Token);
        var second = cache.ReadAsync(adapter, Token);
        Assert.Equal(before + 1, host.PartnerCenter.Calls.Count);
        closed.Cancel();
        pending.SetResult([]);
        Assert.Same(await first, await second);
        Assert.Equal(before + 1, host.PartnerCenter.Calls.Count);
    }
}

public sealed class CustomerPageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    private static object Item(int id) => new
    {
        companyProfile = new { tenantId = $"00000000-0000-0000-0000-{id:D12}", companyName = "Snow", domain = "snow.example" },
        relationshipToPartner = "reseller"
    };
    private static PartnerCenterAdapter Create(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
                return Json(new { access_token = "synthetic-token", expires_in = 3600 });
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/v1/customers", request.RequestUri.AbsolutePath);
            return answer(request);
        });

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Reads_every_page(int pages)
    {
        var page = 0;
        using var adapter = Create(request =>
        {
            Assert.Contains("size=", request.RequestUri!.Query);
            if (page > 0)
            {
                Assert.Contains("seekOperation=Next", request.RequestUri.Query);
                Assert.Equal($"page{page}", request.Headers.GetValues("MS-ContinuationToken").Single());
            }
            var items = new[] { Item(++page) };
            if (page == pages) return Json(new { totalCount = pages, items });
            if (page == 1) return Json(new { totalCount = pages, items, links = new { next = new {
                uri = "/v1/customers?seekOperation=Next", headers = new[] { new { key = "MS-ContinuationToken", value = "page1" } }
            } } });
            var response = Json(new { totalCount = 1, items });
            response.Headers.Add("MS-ContinuationToken", $"page{page}");
            return response;
        });
        var result = await adapter.GetCustomersAsync(Token);
        Assert.Equal(pages, result.Count);
        Assert.Equal("Snow", result.First().Name);
        Assert.Equal("snow.example", result.First().Domain);
        Assert.Equal("reseller", result.First().Relationship);
    }

    [Fact]
    public async Task An_empty_last_page_ends_the_list()
    {
        var page = 0;
        using var adapter = Create(_ => page++ == 0
            ? Json(new { totalCount = 1, items = new[] { Item(1) }, continuationToken = "next" })
            : Json(new { totalCount = 0, items = Array.Empty<object>() }));
        Assert.Single(await adapter.GetCustomersAsync(Token));
        Assert.Equal(2, page);
    }

    [Fact]
    public async Task An_empty_page_may_follow_the_advertised_total()
    {
        var page = 0;
        using var adapter = Create(_ => ++page < 3
            ? Json(new { totalCount = 2, items = new[] { Item(page) }, continuationToken = $"page{page}" })
            : Json(new { totalCount = 0, items = Array.Empty<object>(), continuationToken = "" }));
        Assert.Equal(2, (await adapter.GetCustomersAsync(Token)).Count);
        Assert.Equal(3, page);
    }

    [Fact]
    public async Task A_link_with_its_seek_in_the_address_and_no_total_is_followed()
    {
        using var adapter = Create(request => request.RequestUri!.Query.Contains("seek=two")
            ? Json(new { items = new[] { Item(2) } })
            : Json(new { totalCount = (int?)null, items = new[] { Item(1) },
                links = new { next = new { uri = "/v1/customers?seek=two", method = "get", headers = (object?)null } } }));
        Assert.Equal(2, (await adapter.GetCustomersAsync(Token)).Count);
    }

    [Theory]
    [InlineData("again")]
    [InlineData("surplus")]
    [InlineData("repeat")]
    [InlineData("endless")]
    [InlineData("missing")]
    [InlineData("link")]
    [InlineData("broken")]
    [InlineData("tenant")]
    public async Task Never_returns_a_partial_list(string fault)
    {
        var page = 0;
        using var adapter = Create(_ =>
        {
            var items = new[] { Item(++page) };
            Assert.InRange(page, 1, 100);
            return fault switch
            {
                "again" => Json(new { totalCount = 2, items = new[] { Item(1) }, continuationToken = page == 1 ? "next" : null }),
                "surplus" => Json(new { totalCount = 2, items, continuationToken = page < 3 ? $"page{page}" : null }),
                "broken" => new(HttpStatusCode.OK) { Content = new StringContent("{") },
                "tenant" => Json(new { totalCount = 1, items = new[] { new { id = "unrelated", companyProfile = new { } } } }),
                "missing" => Json(new { totalCount = 2, items }),
                "link" => page > 1 ? Json(new { totalCount = 0, items = Array.Empty<object>() })
                    : Json(new { totalCount = 1, items, links = new { next = new { uri = "/v1/customers?seekOperation=Next" } } }),
                _ => Json(new { totalCount = 1, items, continuationToken = fault == "repeat" ? "same" : $"page{page}" })
            };
        });
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetCustomersAsync(Token));
        if (fault == "repeat") Assert.Equal(2, page);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task Provider_failure_aborts_the_read(int code)
    {
        using var adapter = Create(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)code);
            response.Headers.Add("Retry-After", "1");
            return response;
        });
        if (code == 401) await Assert.ThrowsAsync<PartnerCenterAuthorizationException>(() => adapter.GetCustomersAsync(Token));
        else
        {
            var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetCustomersAsync(Token));
            Assert.Equal((HttpStatusCode)code, error.StatusCode);
            Assert.Equal("1", error.RetryAfter);
        }
    }
}

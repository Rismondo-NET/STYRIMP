using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Modules.Customers;
using Platform.API.Routes;

namespace Platform.Tests;

public sealed class CustomerDiscoveryPagingTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Path = "/api/v1/admin/customers/partner-center";
    private const string Page = Path + "/page?";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Administrators_share_one_read_and_keep_their_snapshot_until_expiry()
    {
        var clock = new Clock();
        using var factory = host.Factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        async Task<HttpClient> Admin()
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
            return client;
        }
        var admin = await Admin();
        var other = await Admin();
        var customers = Enumerable.Range(0, 105).Select(i => new PartnerCenterCustomer(Guid.NewGuid(),
            i == 104 ? "Last %_" : $"Group {i % 3}", i % 2 == 0 ? null : "shared.example", i == 104 ? "advisor" : "reseller")).ToArray();
        var pending = new TaskCompletionSource<IReadOnlyCollection<PartnerCenterCustomer>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.Customers = _ => { started.TrySetResult(); return pending.Task; };
        var first = admin.GetAsync(Page, Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var parallel = other.GetAsync(Page, Token);
        pending.SetResult(customers);
        var response = (await first).EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var stamp = body.GetProperty("readAt").GetString();
        Assert.Equal(stamp, (await (await parallel).Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("readAt").GetString());
        var pinned = Page + "readAt=" + Uri.EscapeDataString(stamp!) + "&";
        var cursor = body.GetProperty("nextCursor").GetString();
        Assert.Equal(50, body.GetProperty("items").GetArrayLength());
        Assert.Contains("advisor", body.GetProperty("relationships").EnumerateArray().Select(v => v.GetString()));
        Assert.Single(host.PartnerCenter.Calls);
        clock.Now = clock.Now.AddMinutes(2);
        var active = await host.AddCustomerAsync(configure: c => c.TenantId = customers[104].TenantId.ToString());
        await host.AddCustomerAsync(configure: c => { c.TenantId = customers[0].TenantId.ToString(); c.Status = "suspended"; });
        Task<JsonElement> Get(string query) => admin.GetFromJsonAsync<JsonElement>(pinned + query, Token);
        var second = await Get("cursor=" + cursor);
        Assert.Equal(103, second.GetProperty("counts").GetProperty("other").GetInt32());
        foreach (var (query, expected) in new[] { ("status=active", 1), ("status=suspended", 1), ("relationship=advisor", 1),
            ("view=other", 103), ("view=local", 2), ("view=duplicates", 104), ("search=%25_", 1), ("search=SHARED.example", 52) })
        {
            var result = await Get(query);
            Assert.Equal(expected, result.GetProperty("total").GetInt32());
            Assert.Equal(query.StartsWith("view=") ? 105 : expected, result.GetProperty("counts").GetProperty("").GetInt32());
        }
        Assert.Equal(active.Customer.Id, (await Get("search=" + customers[104].TenantId)).GetProperty("items")[0].GetProperty("customerId").GetGuid());
        foreach (var sort in new[] { "customer", "tenant", "domain", "relationship", "status", "duplicate" })
        foreach (var direction in new[] { "asc", "desc" })
        {
            var query = $"sort={sort}&direction={direction}";
            var ids = new HashSet<Guid>();
            string? next = null;
            string? previous = "";
            do
            {
                var page = await Get(query + (next == null ? "" : "&cursor=" + next));
                foreach (var row in page.GetProperty("items").EnumerateArray())
                {
                    Assert.True(ids.Add(row.GetProperty("id").GetGuid()));
                    var field = sort switch { "customer" => "name", "tenant" => "tenantId", "duplicate" => "duplicateReason", _ => sort };
                    var value = row.GetProperty(field).GetString() ?? (sort == "status" ? "Not in STYRIMP" : null);
                    if (ids.Count > 1 && value != null)
                    {
                        Assert.NotNull(previous);
                        Assert.True(PageCursor.Order(direction == "desc").Compare(previous, value) <= 0);
                    }
                    previous = value;
                }
                next = page.GetProperty("nextCursor").GetString();
            } while (next != null);
            Assert.Equal(105, ids.Count);
        }
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == active.Customer.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(0, (await Get("status=active")).GetProperty("total").GetInt32());
        foreach (var invalid in new[] { "view=x", "sort=open", "direction=up", "search=%0A", "search=" + new string('a', 257),
            "status=x", "relationship=x", "q=x", "view=&view=", "cursor=bad", "view=local&cursor=" + cursor })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(pinned + invalid, Token)).StatusCode);
        Assert.Equal(nameof(IPartnerCenterAdapter.GetCustomersAsync), Assert.Single(host.PartnerCenter.Calls).Method);
        host.PartnerCenter.Customers = _ => Task.FromResult<IReadOnlyCollection<PartnerCenterCustomer>>([]);
        Assert.Equal(0, (await other.GetFromJsonAsync<JsonElement>(Page, Token)).GetProperty("total").GetInt32());
        Assert.Equal(105, (await Get("cursor=" + cursor)).GetProperty("total").GetInt32());
        // Each use keeps the list for another 15 minutes, with the time or only the page mark.
        clock.Now = clock.Now.AddMinutes(14);
        Assert.Equal(105, (await Get("")).GetProperty("total").GetInt32());
        clock.Now = clock.Now.AddMinutes(14);
        Assert.Equal(50, (await admin.GetFromJsonAsync<JsonElement>(Page + "cursor=" + cursor, Token)).GetProperty("items").GetArrayLength());
        clock.Now = clock.Now.AddMinutes(15);
        Assert.Equal(HttpStatusCode.Gone, (await admin.GetAsync(Page + "cursor=" + cursor, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await admin.GetAsync(pinned, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(Page + "readAt=yesterday", Token)).StatusCode);
        Assert.Equal(2, host.PartnerCenter.Calls.Count);
        // An open list does not wait for a read that someone else started.
        var recent = (await other.GetFromJsonAsync<JsonElement>(Page, Token)).GetProperty("readAt").GetString();
        clock.Now = clock.Now.AddMinutes(2);
        var slow = new TaskCompletionSource<IReadOnlyCollection<PartnerCenterCustomer>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.Customers = _ => { waiting.TrySetResult(); return slow.Task; };
        var reload = other.GetAsync(Page, Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        (await admin.GetAsync(Page + "readAt=" + Uri.EscapeDataString(recent!), Token).WaitAsync(TimeSpan.FromSeconds(10), Token)).EnsureSuccessStatusCode();
        slow.SetResult([]);
        (await reload).EnsureSuccessStatusCode();
        clock.Now = clock.Now.AddMinutes(2);
        foreach (var code in new[] { 429, 500 })
        {
            host.PartnerCenter.Customers = _ => throw new PartnerCenterApiException("private", "private", (HttpStatusCode)code, "12");
            var failure = await admin.GetAsync(Page, Token);
            Assert.Equal(code == 429 ? 429 : 502, (int)failure.StatusCode);
            if (code == 429) Assert.Equal("12", failure.Headers.RetryAfter?.ToString());
            Assert.DoesNotContain("private", await failure.Content.ReadAsStringAsync(Token));
        }
    }

    [Fact]
    public async Task Paged_list_is_admin_only()
    {
        foreach (var client in new[] { await host.AddPartnerAsync("Partner.DeviceOperator"), (await host.AddCustomerAsync()).Client })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Page, Token)).StatusCode);
    }
}

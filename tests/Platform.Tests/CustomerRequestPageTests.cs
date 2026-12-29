using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;

namespace Platform.Tests;

public sealed class CustomerRequestPageTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string PathFor(Customer customer, bool partner = false, string module = "licenses") =>
        $"/api/v1/{(partner ? "admin/" : "")}customers/{customer.Id}/{module}/actions";
    private static async Task<JsonElement> Get(HttpClient client, string path) =>
        await client.GetFromJsonAsync<JsonElement>(path, Token);
    private static int Total(JsonElement page) => page.GetProperty("total").GetInt32();
    private static string Cursor(JsonElement page) => page.GetProperty("nextCursor").GetString()!;
    private static IEnumerable<Guid> Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("id").GetGuid());

    [Fact]
    public async Task Customer_pages_keep_the_action_projection_and_isolate_search_counts_links_marks_and_exports()
    {
        var a = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["licenses", "azure"]);
        var b = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var now = DateTimeOffset.UtcNow;
        var creator = await host.UseDatabaseAsync(db => db.Users.Where(u => u.CustomerId == null).Select(u => u.Id).FirstAsync(Token));
        LicenseCommerceAction Row(Customer c, string type = "buy", string status = "draft") => new()
        {
            Id = Guid.NewGuid(), CustomerId = c.Id, ActionType = type, Status = status, CreatedAt = now, UpdatedAt = now,
            CreatedByUserId = creator, ConfirmationNote = "100%_test",
            Metadata = """{"offerChecked":false,"decisions":[{"partner":true,"displayName":"Private name","note":"Reason"}]}"""
        };
        var rows = Enumerable.Range(0, 101).Select(_ => Row(a.Customer)).OrderBy(x => x.Id).ToArray();
        var foreign = Enumerable.Range(0, 53).Select(_ => Row(b.Customer)).ToArray();
        var azure = Row(a.Customer, "azure_plan_create", "approved");
        var done = Row(a.Customer, "buy", "executed");
        done.UpdatedAt = now.AddDays(-1);
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.AddRange(rows.Concat(foreign).Append(azure).Append(done));
            return db.SaveChangesAsync(Token);
        });
        var path = PathFor(a.Customer);
        var page = path + "/page";
        var partner = PathFor(a.Customer, true);
        var first = await Get(a.Client, page + "?requestId=" + foreign[0].Id);
        Assert.Equal(102, Total(first));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("linked").ValueKind);
        Assert.Equal(103, first.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.True(first.GetProperty("hasActions").GetBoolean());
        Assert.Equal(["azure_plan_create", "buy"], first.GetProperty("types").EnumerateArray().Select(v => v.GetString()));
        foreach (var (status, count) in new Dictionary<string, int>
                 { ["open"] = 102, ["pending_approval"] = 101, ["approved"] = 1, ["executed"] = 1, ["all"] = 103,
                   ["cancelled"] = 0, ["failed"] = 0, ["rejected"] = 0 })
        {
            var filtered = await Get(a.Client, page + "?status=" + status);
            Assert.Equal(count, Total(filtered));
            Assert.Equal(first.GetProperty("counts").GetRawText(), filtered.GetProperty("counts").GetRawText());
        }
        foreach (var invalid in new[] { "sort=customer", "search=a%0Ab", "status=open&status=all", "type=other", "x=1",
                     "search=" + new string('a', 257), "requestId=" + done.Id + "%09" })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.Client.GetAsync(page + "?" + invalid, Token)).StatusCode);
        var old = await Get(a.Client, path);
        Assert.Equal(old[0].GetRawText(), first.GetProperty("items")[0].GetRawText());
        Assert.DoesNotContain("customerName", first.GetRawText());
        Assert.DoesNotContain("Private name", first.GetRawText());
        Assert.DoesNotContain("user@example.test", first.GetRawText());
        Assert.Equal(102, Total(await Get(a.Client, page + "?search=Your%20partner")));
        Assert.Equal(0, Total(await Get(a.Client, page + "?search=Test%20user")));
        Assert.Equal(0, Total(await Get(a.Client, page + "?search=100%25Xtest")));
        Assert.Equal(101, Total(await Get(a.Client, page + "?search=100%25_test&type=buy")));
        Assert.Equal(1, Total(await Get(a.Client, PathFor(a.Customer, module: "azure") + "/page")));
        Assert.Equal(done.Id, (await Get(a.Client, page + "?search=nothing&requestId=" + done.Id)).GetProperty("linked").GetProperty("id").GetGuid());
        var partnerPage = await Get(admin, partner + "/page");
        Assert.Equal((await Get(admin, partner))[0].GetRawText(), partnerPage.GetProperty("items")[0].GetRawText());
        foreach (var mark in new[] { Cursor(partnerPage), Cursor(await Get(b.Client, PathFor(b.Customer) + "/page")), Cursor(await Get(admin, "/api/v1/admin/requests/page")) })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.Client.GetAsync(page + "?cursor=" + mark, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.Client.GetAsync(PathFor(b.Customer) + "/page", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.Client.GetAsync(partner + "/export?columns=request", Token)).StatusCode);
        var csv = await admin.GetStringAsync(partner + "/export?columns=request&type=buy", Token);
        Assert.Equal(102, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.CustomerId == a.Customer.Id
            && e.Action == "licenses.requests.exported", Token)));
        foreach (var (query, expected) in new Dictionary<string, bool> { ["status=open"] = true, ["status=all"] = true, ["status=approved"] = true,
            ["status=rejected"] = false, ["status=executed"] = false, ["status=all&search=nothing"] = false })
            Assert.Equal(expected, (await Get(admin, partner + "/page?" + query)).GetProperty("hasActions").GetBoolean());
        foreach (var filter in new[] { "", "?search=nothing", "?type=azure_plan_create" })
        {
            var standing = (await Get(a.Client, page + filter)).GetProperty("standing");
            Assert.Equal((101, 1), (standing.GetProperty("waiting").GetInt32(), standing.GetProperty("approved").GetInt32()));
        }
        var total = (await Get(admin, "/api/v1/admin/requests/page?search=nothing")).GetProperty("standing");
        Assert.True(total.GetProperty("waiting").GetInt32() >= 154);
        foreach (var sort in new[] { "creator", "quantity", "request", "status", "created", "updated" })
        foreach (var direction in new[] { "asc", "desc" })
        {
            var url = $"{page}?type=buy&sort={sort}&direction={direction}";
            var start = await Get(a.Client, url);
            var next = await Get(a.Client, url + "&cursor=" + Cursor(start));
            var end = await Get(a.Client, url + "&cursor=" + Cursor(next));
            Assert.Equal(rows.Select(r => r.Id), Ids(start).Concat(Ids(next)).Concat(Ids(end)));
        }
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == a.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.DisabledModules, new[] { "azure" }), Token));
        Assert.Equal(HttpStatusCode.BadRequest, (await a.Client.GetAsync(page + "?cursor=" + Cursor(first), Token)).StatusCode);
        var restricted = await Get(a.Client, page + "?requestId=" + azure.Id);
        Assert.Equal(101, Total(restricted));
        Assert.Equal(["buy"], restricted.GetProperty("types").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(JsonValueKind.Null, restricted.GetProperty("linked").ValueKind);
        Assert.Equal(0, Total(await Get(a.Client, page + "?search=Azure")));
        Assert.Equal(0, (await Get(a.Client, page + "?search=Azure")).GetProperty("standing").GetProperty("approved").GetInt32());
        Assert.Empty(host.PartnerCenter.Calls);
    }

    [Fact]
    public async Task Both_directions_use_the_visible_values_for_every_column()
    {
        var owner = await host.AddCustomerAsync("Customer.LicenseManager");
        var customer = owner.Customer;
        var ownId = await host.UseDatabaseAsync(db => db.Users.Where(u => u.CustomerId == customer.Id).Select(u => u.Id).SingleAsync(Token));
        var now = DateTimeOffset.UtcNow;
        var first = new LicenseCommerceAction
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, Status = "approved", TargetSkuId = "Alpha",
            RequestedSeatDelta = -2, CreatedAt = now, UpdatedAt = now
        };
        var second = new LicenseCommerceAction
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, Status = "draft", TargetSkuId = "Zulu", CreatedByUserId = ownId,
            RequestedQuantity = 2, CreatedAt = now.AddMinutes(1), UpdatedAt = now.AddMinutes(2)
        };
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.AddRange(second, first);
            return db.SaveChangesAsync(Token);
        });
        var path = PathFor(customer);
        foreach (var sort in new[] { "creator", "quantity", "request", "status", "created", "updated" })
        {
            var url = $"{path}/page?sort={sort}&direction=";
            var page = await Get(owner.Client, url + "asc");
            Assert.True(page.GetProperty("hasActions").GetBoolean());
            Assert.Equal([first.Id, second.Id], Ids(page));
            Assert.Equal([second.Id, first.Id], Ids(await Get(owner.Client, url + "desc")));
        }
        var result = await owner.Client.PostAsync($"{path}/{second.Id}/cancel", null, Token);
        result.EnsureSuccessStatusCode();
        var refreshed = await Get(owner.Client, path + "/page?requestId=" + second.Id);
        Assert.Equal(1, Total(refreshed));
        Assert.False(refreshed.GetProperty("hasActions").GetBoolean());
        Assert.Equal("cancelled", refreshed.GetProperty("linked").GetProperty("status").GetString());
        // A request of someone else is not theirs to withdraw.
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = customer.Id, Status = "draft", CreatedAt = now, UpdatedAt = now });
            return db.SaveChangesAsync(Token);
        });
        var others = await Get(owner.Client, path + "/page");
        Assert.Equal(1, others.GetProperty("counts").GetProperty("pending_approval").GetInt32());
        Assert.False(others.GetProperty("hasActions").GetBoolean());
    }

    [Fact]
    public async Task Permissions_and_module_settings_are_checked_on_every_page()
    {
        foreach (var role in CustomerRoles.All.Append("Customer.Unknown"))
        {
            var owner = await host.AddCustomerAsync(role, c => c.AllowedModules = ["licenses", "azure"]);
            foreach (var module in new[] { "licenses", "azure" })
            {
                var response = await owner.Client.GetAsync(PathFor(owner.Customer, module: module) + "/page", Token);
                Assert.Equal(CustomerRoles.CanView([role], module) ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
            }
        }
        var a = await host.AddCustomerAsync(configure: c => c.DisabledModules = ["licenses"]);
        var suspended = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var admin = await host.AddPartnerAsync();
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        foreach (var module in new[] { "licenses", "azure" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await a.Client.GetAsync(PathFor(a.Customer, module: module) + "/page", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await suspended.Client.GetAsync(PathFor(suspended.Customer, module: module) + "/page", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(PathFor(suspended.Customer, true, module) + "/page", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await device.GetAsync(PathFor(a.Customer, true, module) + "/page", Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Changed_boundary_keeps_the_next_page_and_read_cost_bounded()
    {
        var owner = await host.AddCustomerAsync();
        var path = PathFor(owner.Customer);
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO license_commerce_actions (id, customer_id, action_type, status, requested_quantity,
                provider_write_attempted, created_at, updated_at, confirmation_note)
            SELECT gen_random_uuid(), {owner.Customer.Id}, 'buy', 'pending_approval', n, false,
                   now(), now(), 'Inventory ' || n FROM generate_series(1, 2000) AS n
            """, Token));
        async Task<JsonElement> Measure(string name, string suffix)
        {
            var clock = Stopwatch.StartNew();
            var bytes = await owner.Client.GetByteArrayAsync(path + suffix, Token);
            TestContext.Current.TestOutputHelper!.WriteLine($"{name}: {clock.ElapsedMilliseconds} ms, {bytes.Length} bytes");
            return JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        const string query = "/page?sort=quantity&direction=asc";
        await Get(owner.Client, path + query);
        var first = await Measure("first", query);
        var next = await Measure("later", query + "&cursor=" + Cursor(first));
        var search = await Measure("search", query + "&search=Inventory%20199");
        var full = await Measure("full", "");
        Assert.Equal(2000, full.GetArrayLength());
        Assert.Equal(11, Total(search));
        var last = Ids(first).Last();
        await host.UseDatabaseAsync(async db =>
        {
            await db.LicenseCommerceActions.Where(r => r.Id == last).ExecuteDeleteAsync(Token);
            db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, Status = "draft",
                RequestedQuantity = 0, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync(Token);
        });
        Assert.Equal(Ids(next), Ids(await Get(owner.Client, path + query + "&cursor=" + Cursor(first))));
    }
}

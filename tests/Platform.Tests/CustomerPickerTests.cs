using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;

namespace Platform.Tests;

public sealed class CustomerPickerTests(DatabaseFactory host, ITestOutputHelper output) : IClassFixture<DatabaseFactory>
{
    private const string Root = "/api/v1/admin/customers";
    private const string Picker = Root + "/picker";
    private const string Selection = Root + "/selection";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Partner_reads_preserve_role_limits_and_reject_extra_parameters()
    {
        var customer = (await host.AddCustomerAsync(configure: c => { c.LicensesLastSyncStatus = "error"; c.LicensesLastSyncError = "private"; })).Customer;
        var admin = await host.AddPartnerAsync();
        var devices = await host.AddPartnerAsync("Partner.DeviceOperator");
        var denied = new List<HttpClient> { await host.AddPartnerAsync("partner.admin"), await host.AddPartnerAsync("") };
        foreach (var role in CustomerRoles.All) denied.Add((await host.AddCustomerAsync(role)).Client);
        var selected = Selection + "?customerId=" + customer.Id;
        var paths = new[] { Picker, Selection, Root + "/directory", Root + "/overview",
            Root + "/" + customer.Id + "/pending-access", "/api/v1/admin/billing/customers/" + customer.Id, Root + "/page" };
        foreach (var path in paths)
        {
            foreach (var client in denied)
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Token)).StatusCode);
            var allowed = path == Picker || path == Selection;
            Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, (await devices.GetAsync(path, Token)).StatusCode);
            var response = await admin.GetAsync(path, Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(path + "?extra=1", Token)).StatusCode);
        }
        var result = (await devices.GetFromJsonAsync<JsonElement>(selected, Token)).GetProperty("customer");
        Assert.Equal(customer.Id, result.GetProperty("id").GetGuid());
        Assert.Equal(0, result.GetProperty("userCount").GetInt32());
        Assert.Equal("view_only", result.GetProperty("licensesCommerceMode").GetString());
        Assert.Equal("autopilot", Assert.Single(result.GetProperty("allowedModules").EnumerateArray()).GetString());
        Assert.DoesNotContain("private", result.ToString());
        Assert.Equal("private", (await admin.GetFromJsonAsync<JsonElement>(selected, Token)).GetProperty("customer").GetProperty("licensesLastSyncError").GetString());
        foreach (var path in new[] { Picker + "?mode=all", Picker + "?search=a&search=b", Picker + "?search=%0A", Picker + "?cursor=bad",
            Picker + "?search=" + new string('a', 257), Selection + "?customerId=bad", selected + "&customerId=none" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(path, Token)).StatusCode);
    }

    [Fact]
    public async Task Default_selection_and_picker_have_the_same_stable_order_and_never_substitute_an_unknown_id()
    {
        var admin = await host.AddPartnerAsync();
        var devices = await host.AddPartnerAsync("Partner.DeviceOperator");
        var rows = Enumerable.Range(1, 2000).Select(n => new Customer
        {
            Id = Guid.NewGuid(), Name = n == 1 ? "A%_ First" : "Company " + (n / 100), TenantId = Guid.NewGuid().ToString(),
            PartnerCenterId = Guid.NewGuid().ToString(), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        }).ToArray();
        await host.UseDatabaseAsync(db => { db.Customers.AddRange(rows); return db.SaveChangesAsync(Token); });
        async Task<JsonElement> Measure(string url)
        {
            var watch = Stopwatch.StartNew();
            var bytes = await admin.GetByteArrayAsync(url, Token);
            output.WriteLine($"{url.Split('?')[0]} {watch.ElapsedMilliseconds} ms {bytes.Length} bytes");
            return JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        await admin.GetAsync(Picker, Token);
        var first = await Measure(Picker);
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await Measure(Picker + "?cursor=" + cursor);
        var search = await Measure(Picker + "?search=%25_");
        var selection = await Measure(Selection);
        await Measure(Root + "/directory");
        await Measure(Root + "/overview");
        var choices = first.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(50, choices.Length);
        Assert.Equal(rows[0].Id, choices[0].GetProperty("id").GetGuid());
        Assert.Equal(rows[0].Id, selection.GetProperty("customer").GetProperty("id").GetGuid());
        Assert.Equal(4, choices[0].EnumerateObject().Count());
        Assert.Equal(1, search.GetProperty("total").GetInt32());
        Assert.Equal(rows[0].Id, (await devices.GetFromJsonAsync<JsonElement>(Picker + "?search=" + rows[0].TenantId.ToUpperInvariant(), Token)).GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(1, (await admin.GetFromJsonAsync<JsonElement>(Picker + "?mode=commands&search=first%20a", Token)).GetProperty("total").GetInt32());
        var next = second.GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.Equal(rows.Where(c => c.Name == "Company 0").OrderBy(c => c.Id).ElementAt(49).Id, next);
        foreach (var key in new[] { Guid.NewGuid().ToString(), "none" })
        {
            var unknown = await admin.GetFromJsonAsync<JsonElement>(Selection + "?customerId=" + key, Token);
            Assert.True(unknown.GetProperty("hasCustomers").GetBoolean());
            Assert.Equal(JsonValueKind.Null, unknown.GetProperty("customer").ValueKind);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await devices.GetAsync(Picker + "?cursor=" + cursor, Token)).StatusCode);
        foreach (var prefix in new[] { Picker + "?search=A&", Picker + "?mode=commands&", Root + "/page?" })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(prefix + "cursor=" + cursor, Token)).StatusCode);
        var boundary = choices[49].GetProperty("id").GetGuid();
        await host.UseDatabaseAsync(async db =>
        {
            await db.Customers.Where(c => c.Id == boundary).ExecuteDeleteAsync(Token);
            db.Customers.Add(new Customer { Id = Guid.NewGuid(), Name = "A changed", TenantId = Guid.NewGuid().ToString(), PartnerCenterId = Guid.NewGuid().ToString() });
            return await db.SaveChangesAsync(Token);
        });
        Assert.Equal(next, (await admin.GetFromJsonAsync<JsonElement>(Picker + "?cursor=" + cursor, Token)).GetProperty("items")[0].GetProperty("id").GetGuid());
    }
}

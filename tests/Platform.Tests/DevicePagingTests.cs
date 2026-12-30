using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class DevicePagingTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string PathFor(Customer customer, string? cursor = null, bool admin = false) =>
        $"/api/v1/{(admin ? "admin/" : "")}customers/{customer.Id}/devices/autopilot/devices?limit=2" + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));

    private void SetDevices(Customer customer, string prefix, int count)
    {
        host.PartnerCenter.Batches[customer.PartnerCenterId!] = new() { Id = "group" };
        host.PartnerCenter.Devices[customer.PartnerCenterId!] =
            [.. Enumerable.Range(1, count).Select(n => new PartnerCenterBatchDeviceResult { Id = prefix + n })];
    }

    private int Reads(Customer customer) => host.PartnerCenter.Calls.Count(c =>
        c == (nameof(IPartnerCenterAdapter.GetBatchDevicesAsync), customer.PartnerCenterId));

    private static string[] Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(d => d.GetProperty("id").GetString()!)];

    private static async Task AssertExpired(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var error = body.GetProperty("error");
        Assert.Equal("DEVICE_LIST_EXPIRED", error.GetProperty("code").GetString());
        Assert.Contains("Refresh devices", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task All_pages_come_from_one_read_and_the_last_page_releases_it(bool admin)
    {
        var (customer, owner) = await host.AddCustomerAsync();
        var client = admin ? await host.AddPartnerAsync() : owner;
        string Path(string? cursor = null) => PathFor(customer, cursor, admin);
        SetDevices(customer, "a", 5);
        var first = await client.GetFromJsonAsync<JsonElement>(Path(), Token);
        SetDevices(customer, "changed", 1);
        var second = await client.GetFromJsonAsync<JsonElement>(Path(first.GetProperty("nextCursor").GetString()), Token);
        var third = await client.GetFromJsonAsync<JsonElement>(Path(second.GetProperty("nextCursor").GetString()), Token);
        Assert.Equal(["a1", "a2", "a3", "a4", "a5"], [.. Ids(first), .. Ids(second), .. Ids(third)]);
        Assert.False(third.GetProperty("hasMore").GetBoolean());
        Assert.Equal(5, third.GetProperty("totalCount").GetInt32());
        await AssertExpired(client, Path(second.GetProperty("nextCursor").GetString()));
        Assert.Equal(1, Reads(customer));

        Assert.Equal(["changed1"], Ids(await client.GetFromJsonAsync<JsonElement>(Path(), Token)));
        Assert.Equal(2, Reads(customer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_foreign_expired_or_legacy_cursor_never_applies_an_offset_to_a_new_read(bool admin)
    {
        var (other, otherClient) = await host.AddCustomerAsync();
        SetDevices(other, "other", 5);
        var foreign = (await otherClient.GetFromJsonAsync<JsonElement>(PathFor(other), Token)).GetProperty("nextCursor").GetString();
        var (customer, owner) = await host.AddCustomerAsync();
        var client = admin ? await host.AddPartnerAsync() : owner;
        string Path(string? cursor = null) => PathFor(customer, cursor, admin);
        SetDevices(customer, "own", 5);
        var own = (await client.GetFromJsonAsync<JsonElement>(Path(), Token)).GetProperty("nextCursor").GetString();
        await AssertExpired(client, Path(foreign));
        Assert.Equal(["other3", "other4"], Ids(await otherClient.GetFromJsonAsync<JsonElement>(PathFor(other, foreign), Token)));

        ((MemoryCache)host.Factory.Services.GetRequiredService<IMemoryCache>()).Clear();
        SetDevices(customer, "new", 4);
        await AssertExpired(client, Path(own));
        await AssertExpired(client, Path(Encode("2"))); // Written by an earlier version.
        Assert.Equal(1, Reads(customer));
        Assert.Equal(["new1", "new2"], Ids(await client.GetFromJsonAsync<JsonElement>(Path(), Token)));
        Assert.Equal(2, Reads(customer));
        foreach (var broken in new[] { "!", Encode("-1"), Encode(".x") })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Path(broken), Token)).StatusCode);

        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }
}

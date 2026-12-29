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
    private static string PathFor(Customer customer, string? cursor = null) =>
        $"/api/v1/customers/{customer.Id}/devices/autopilot/devices?limit=2" + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));

    private void SetDevices(Customer customer, string prefix, int count)
    {
        host.PartnerCenter.Batches[customer.PartnerCenterId!] = new() { Id = "group" };
        host.PartnerCenter.Devices[customer.PartnerCenterId!] =
            [.. Enumerable.Range(1, count).Select(n => new PartnerCenterBatchDeviceResult { Id = prefix + n })];
    }

    private int Reads(Customer customer) => host.PartnerCenter.Calls.Count(c =>
        c == (nameof(IPartnerCenterAdapter.GetBatchDevicesAsync), customer.PartnerCenterId));

    private static string[] Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(d => d.GetProperty("id").GetString()!)];

    [Fact]
    public async Task All_pages_come_from_one_read_and_a_new_list_reads_again()
    {
        var (customer, client) = await host.AddCustomerAsync();
        SetDevices(customer, "a", 5);
        var first = await client.GetFromJsonAsync<JsonElement>(PathFor(customer), Token);
        SetDevices(customer, "changed", 1);
        var second = await client.GetFromJsonAsync<JsonElement>(PathFor(customer, first.GetProperty("nextCursor").GetString()), Token);
        var third = await client.GetFromJsonAsync<JsonElement>(PathFor(customer, second.GetProperty("nextCursor").GetString()), Token);
        Assert.Equal(["a1", "a2", "a3", "a4", "a5"], [.. Ids(first), .. Ids(second), .. Ids(third)]);
        Assert.False(third.GetProperty("hasMore").GetBoolean());
        Assert.Equal(5, third.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, Reads(customer));

        Assert.Equal(["changed1"], Ids(await client.GetFromJsonAsync<JsonElement>(PathFor(customer), Token)));
        Assert.Equal(2, Reads(customer));
    }

    [Fact]
    public async Task A_cursor_of_another_customer_an_expired_or_an_old_one_reads_the_own_devices_again()
    {
        var (other, otherClient) = await host.AddCustomerAsync();
        SetDevices(other, "other", 5);
        var foreign = (await otherClient.GetFromJsonAsync<JsonElement>(PathFor(other), Token)).GetProperty("nextCursor").GetString();
        var (customer, client) = await host.AddCustomerAsync();
        SetDevices(customer, "own", 5);
        var own = (await client.GetFromJsonAsync<JsonElement>(PathFor(customer), Token)).GetProperty("nextCursor").GetString();
        Assert.Equal(["own3", "own4"], Ids(await client.GetFromJsonAsync<JsonElement>(PathFor(customer, foreign), Token)));
        Assert.Equal(2, Reads(customer));

        ((MemoryCache)host.Factory.Services.GetRequiredService<IMemoryCache>()).Clear();
        Assert.Equal(["own3", "own4"], Ids(await client.GetFromJsonAsync<JsonElement>(PathFor(customer, own), Token)));
        // Written by an earlier version.
        Assert.Equal(["own3", "own4"], Ids(await client.GetFromJsonAsync<JsonElement>(PathFor(customer, Encode("2")), Token)));
        Assert.Equal(4, Reads(customer));
        foreach (var broken in new[] { "!", Encode("-1"), Encode(".x") })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(PathFor(customer, broken), Token)).StatusCode);

        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class PartnerRequestListTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Path = "/api/v1/admin/requests";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Only_exact_partner_admins_can_list_requests_across_customers()
    {
        var customer = await host.AddCustomerAsync();
        foreach (var client in new[] { customer.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path, Token)).StatusCode);
    }

    [Fact]
    public async Task Active_customers_share_a_newest_first_list_with_complete_open_work_and_bounded_history()
    {
        var owner = await host.AddCustomerAsync(configure: c => c.Name = "Alpine");
        var other = await host.AddCustomerAsync(configure: c => { c.Name = "Bluebird"; c.AllowedModules = []; });
        var suspended = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var admin = await host.AddPartnerAsync();
        var now = DateTimeOffset.UtcNow;
        LicenseCommerceAction Row(Customer customer, string status, int minutes) => new()
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, Status = status, CreatedAt = now.AddDays(-1),
            UpdatedAt = now.AddMinutes(minutes), ProviderResponseRaw = "private-response"
        };
        var waiting = Row(owner.Customer, "draft", -10);
        var azure = Row(other.Customer, "approved", -20);
        azure.ActionType = "azure_plan_create";
        var hidden = Row(suspended.Customer, "pending_approval", 1);
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.AddRange(waiting, azure, hidden);
            return db.SaveChangesAsync(Token);
        });
        var response = await admin.GetAsync(Path + "?requestId=" + hidden.Id, Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var list = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.False(list.GetProperty("finishedTruncated").GetBoolean());
        Assert.DoesNotContain("private-response", list.GetRawText());
        var items = list.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal("Alpine", items[0].GetProperty("customerName").GetString());
        Assert.True(items[0].GetProperty("canDecide").GetBoolean());
        Assert.Equal("Bluebird", items[1].GetProperty("customerName").GetString());
        Assert.Equal("azure_plan_create", items[1].GetProperty("actionType").GetString());
        Assert.True(items[1].GetProperty("canComplete").GetBoolean());
        var scoped = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{owner.Customer.Id}/licenses/actions", Token);
        var original = scoped.EnumerateArray().Single();
        Assert.False(original.TryGetProperty("customerName", out _));
        foreach (var field in original.EnumerateObject())
            Assert.Equal(field.Value.GetRawText(), items[0].GetProperty(field.Name).GetRawText());

        var history = Enumerable.Range(0, 502).Select(i => Row(owner.Customer, "executed", i)).ToArray();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.AddRange(history);
            return db.SaveChangesAsync(Token);
        });
        var capped = await admin.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.Equal(500, capped.GetProperty("finishedLimit").GetInt32());
        Assert.True(capped.GetProperty("finishedTruncated").GetBoolean());
        var ids = capped.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid());
        Assert.Equal(history.Skip(2).Reverse().Select(r => r.Id).Append(waiting.Id).Append(azure.Id), ids);
        var linked = await admin.GetFromJsonAsync<JsonElement>(Path + "?requestId=" + history[0].Id, Token);
        Assert.Equal(503, linked.GetProperty("items").GetArrayLength());
        Assert.Equal(history[0].Id, linked.GetProperty("items")[500].GetProperty("id").GetGuid());
        Assert.Empty(host.PartnerCenter.Calls);
    }
}

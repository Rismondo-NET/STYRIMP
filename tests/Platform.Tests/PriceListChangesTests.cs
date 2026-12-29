using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Platform.API.Services.Billing;

namespace Platform.Tests;

public sealed class PriceListChangesTests(DatabaseFactory host, ITestOutputHelper output) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Root = "/api/v1/admin/billing";
    private const string Header = "ProductId,SkuId,TermDuration,BillingPlan,Market,Currency,UnitPrice,EffectiveStartDate,EffectiveEndDate,Segment,ERP Price,PricingTierRangeMin,PricingTierRangeMax,ProductTitle,SkuTitle\n";

    private static async Task<Guid> Import(HttpClient client, string month, string rows, string market = "AT")
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{Root}/uploads?market={market}&month={month}")
        {
            Content = new StringContent(Header + rows)
        };
        message.Headers.Add("X-File-Name", "fiction.csv");
        using var response = await client.SendAsync(message, Token);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
    }

    private static Task<JsonElement> Get(HttpClient client, Guid id, string query = "") =>
        client.GetFromJsonAsync<JsonElement>($"{Root}/lists/{id}/changes{query}", Token);

    [Fact]
    public void Reference_clamps_today_to_the_list_month()
    {
        var today = new DateOnly(2024, 3, 17);
        Assert.Equal(today, PriceListChanges.Reference(new(2024, 3, 1), today));
        Assert.Equal(new DateOnly(2024, 2, 29), PriceListChanges.Reference(new(2024, 2, 1), today));
        Assert.Equal(new DateOnly(2024, 4, 1), PriceListChanges.Reference(new(2024, 4, 1), today));
    }

    [Theory]
    [InlineData("Customer.Viewer")]
    [InlineData("Customer.DeviceOperator")]
    [InlineData("Customer.LicenseManager")]
    [InlineData("Customer.BillingReader")]
    [InlineData("Customer.Admin")]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("partner.admin")]
    public async Task Only_partner_admin_can_compare(string role)
    {
        var client = role.StartsWith("Customer.", StringComparison.Ordinal)
            ? (await host.AddCustomerAsync(role)).Client : await host.AddPartnerAsync(role);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{Root}/lists/{Guid.NewGuid()}/changes", Token)).StatusCode);
    }

    [Fact]
    public async Task Replacement_uses_active_list_normalised_keys_and_exact_tiers()
    {
        var client = await host.AddPartnerAsync();
        var prior = await Import(client, "2023-02", """
            A,0001,P1Y,Yearly,AT,EUR,0,2020-01-01,,Commercial,10,1,9,Cloud,Basic
            A,1,P1Y,Annual,AT,EUR,20,2020-01-01,,Commercial,30,10,,Cloud,Basic
            B,1,P1Y,Annual,AT,GBP,10,2020-01-01,,Commercial,12,,,Old,Plan
            C,1,P1Y,Annual,AT,EUR,10,2020-01-01,,Commercial,12,,,Old,Plan
            D,1,P1Y,Annual,AT,EUR,10,2020-01-01,,Commercial,12,,,Old,Plan
            """);
        var id = await Import(client, "2023-02", """
            a,1,p1y,Annual,AT,EUR,5,2023-02-15,,Commercial,11,1,9,Nimbus,Basic
            A,1,P1Y,Annual,AT,EUR,20,2020-01-01,,Commercial,30,10,,Nimbus,Basic
            B,1,P1Y,Annual,AT,EUR,11,2020-01-01,,Commercial,12,,,New,Plan
            C,1,P3Y,Annual,AT,EUR,11,2020-01-01,,Commercial,12,,,New,Plan
            D,1,P1Y,Annual,AT,EUR,10,2020-01-01,,Commercial,13,,,New,Plan
            """);
        var result = await Get(client, id);
        Assert.Equal(prior, result.GetProperty("against").GetGuid());
        Assert.Equal("2023-02-28", result.GetProperty("newDate").GetString());
        Assert.Equal("2023-02-28", result.GetProperty("oldDate").GetString());
        foreach (var kind in new[] { "added", "removed", "repriced" })
            Assert.Equal(2, result.GetProperty("totals").GetProperty(kind).GetInt32());
        var filtered = await Get(client, id, $"?against={prior}&kind=repriced&search=nimb");
        var item = Assert.Single(filtered.GetProperty("items").EnumerateArray());
        Assert.Equal("Basic", item.GetProperty("skuTitle").GetString());
        Assert.Equal(5, item.GetProperty("difference").GetDecimal());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("percent").ValueKind);
        Assert.Equal(9, item.GetProperty("offer").GetProperty("tierMax").GetInt32());
        Assert.Equal(11, item.GetProperty("newErp").GetDecimal());
        var foreign = await Import(client, "2023-02", "A,1,P1Y,Annual,DE,EUR,10,2020-01-01,,Commercial,12,,,Old,Plan", "DE");
        var failed = await Import(client, "2023-02", "invalid");
        foreach (var other in new[] { foreign, failed, id })
            Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"{Root}/lists/{id}/changes?against={other}", Token)).StatusCode);
    }

    [Fact]
    public async Task Latest_earlier_active_list_and_inclusive_winners_preserve_conflicts()
    {
        var client = await host.AddPartnerAsync();
        var first = await Import(client, "2023-01", "A,1,P1Y,Annual,FR,EUR,1,2020-01-01,,Commercial,10,,,Old,Plan", "FR");
        Assert.False((await Get(client, first)).GetProperty("comparable").GetBoolean());
        var old = await Import(client, "2024-02", """
            A,1,P1Y,Annual,FR,EUR,10,2024-02-15,2024-02-29,Commercial,12,,,Old,Plan
            B,1,P1Y,Annual,FR,EUR,5,2020-01-01,,Commercial,12,,,Old,Plan
            C,1,P1Y,Annual,FR,EUR,1,2020-01-01,,Commercial,12,,,Old,Plan
            C,1,P1Y,Annual,FR,EUR,1,2020-01-01,,Commercial,,,,Old,Plan
            """, "FR");
        var id = await Import(client, "2024-04", """
            A,1,P1Y,Annual,FR,EUR,2,2020-01-01,2024-04-15,Commercial,20,,,New,Plan
            A,1,P1Y,Annual,FR,EUR,3,2020-01-01,,Commercial,20,,,New,Plan
            A,1,P1Y,Annual,FR,EUR,4,2020-01-01,2024-04-30,Commercial,20,,,New,Plan
            A,1,P1Y,Annual,FR,EUR,15,2024-04-30,2024-04-30,Commercial,20,,,New,Plan
            B,1,P1Y,Annual,FR,EUR,1,2020-01-01,,Commercial,20,,,New,Plan
            B,1,P1Y,Annual,FR,EUR,2,2020-01-01,,Commercial,20,,,New,Plan
            """, "FR");
        var result = await Get(client, id);
        Assert.Equal(old, result.GetProperty("against").GetGuid());
        Assert.Equal("2024-02-29", result.GetProperty("oldDate").GetString());
        Assert.Equal(2, result.GetProperty("totals").GetProperty("ambiguous").GetInt32());
        Assert.Equal(0, result.GetProperty("totals").GetProperty("removed").GetInt32());
        var items = result.GetProperty("items");
        Assert.Equal(50, items[0].GetProperty("percent").GetDecimal());
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("newCost").ValueKind);
        Assert.Equal("Old", items[2].GetProperty("productTitle").GetString());
        Assert.Equal(JsonValueKind.Null, items[2].GetProperty("oldCost").ValueKind);
    }

    [Fact]
    public async Task Stable_pages_across_large_lists()
    {
        var client = await host.AddPartnerAsync();
        async Task<Guid> Large(string month, int price)
        {
            var rows = new StringBuilder();
            for (var i = 99999; i >= 0; i--)
                rows.Append($"P{i:D5},1,P1Y,Annual,DK,EUR,{price},2020-01-01,,Commercial,12,,,Nimbus,Basic\n");
            return await Import(client, month, rows.ToString(), "DK");
        }
        await Large("2024-01", 10);
        var id = await Large("2024-02", 11);
        var timer = Stopwatch.StartNew();
        var first = await Get(client, id);
        output.WriteLine($"100,000 rows per list, first HTTP comparison: {timer.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(100000, first.GetProperty("total").GetInt32());
        Assert.Equal(50, first.GetProperty("items").GetArrayLength());
        var second = await Get(client, id, "?page=2");
        Assert.Equal("P00049", first.GetProperty("items")[49].GetProperty("offer").GetProperty("productId").GetString());
        Assert.Equal("P00050", second.GetProperty("items")[0].GetProperty("offer").GetProperty("productId").GetString());
    }
}

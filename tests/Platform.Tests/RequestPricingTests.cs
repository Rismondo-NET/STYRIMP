using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class RequestPricingTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Cart(Guid customer) => $"/api/v1/customers/{customer}/billing/seat-prices";
    private static string Estimate(Guid customer, Guid request) => $"/api/v1/admin/billing/customers/{customer}/requests/{request}/estimate";

    private async Task<Guid> Subscription(Guid customer, string name = "example", int seats = 8)
    {
        var id = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new LicenseSubscription
            {
                Id = id, CustomerId = customer, PartnerCenterSubscriptionId = name, Quantity = seats,
                Status = "active", OfferId = "FICT-1:0001:AV", BillingCycle = "monthly", TermDuration = "P1Y",
                RawPayload = """{"segment":"Charity"}"""
            });
            return db.SaveChangesAsync(Token);
        });
        return id;
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static async Task<Guid> Request(SignedInCustomer user, object input)
    {
        var response = await user.Client.PostAsJsonAsync($"/api/v1/customers/{user.Customer.Id}/licenses/actions", input, Token);
        var body = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.DoesNotContain("price", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        return body.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Store_and_partner_routes_enforce_scope_roles_and_the_price_switch()
    {
        var one = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["licenses", "prices"]);
        var two = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["licenses", "costs"]);
        var pricesOnly = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["prices"]);
        var input = new[] { new { subscriptionId = await Subscription(one.Customer.Id), currentQuantity = 8, quantity = 10 } };
        var route = Cart(one.Customer.Id);
        var admin = await host.AddPartnerAsync();
        foreach (var client in new[] { two.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(route, input, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Estimate(one.Customer.Id, Guid.NewGuid()), Token)).StatusCode);
        }
        foreach (var user in new[] { two, pricesOnly })
            Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.PostAsJsonAsync(Cart(user.Customer.Id), input, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await one.Client.PostAsJsonAsync(route, Enumerable.Repeat(input[0], 101), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await one.Client.PostAsJsonAsync(route, new[] { input[0] with { quantity = 7 } }, Token)).StatusCode);
        var missing = await Read(await admin.PostAsJsonAsync(Cart(two.Customer.Id), input, Token));
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("items")[0].GetProperty("unitPrice").ValueKind);
    }

    [Fact]
    public async Task Reductions_renewals_and_missing_markup_do_not_invent_savings_or_selling_prices()
    {
        var admin = await host.AddPartnerAsync();
        var user = await host.AddCustomerAsync(configure: c =>
        {
            c.BillingMarket = "IT";
            c.LicensesCommerceMode = "approval_required";
        });
        var id = user.Customer.Id;
        var row = BillingTests.Row.Replace(",AT,", ",IT,").Replace("Commercial", "Charity");
        await BillingDatabaseTests.Import(admin, BillingTests.Header + row, "IT");
        await Subscription(id);
        await Subscription(id, "second");
        var reduction = await Request(user, new { actionType = "change_quantity", partnerCenterSubscriptionId = "example", requestedQuantity = 4 });
        var addition = await Request(user, new { actionType = "change_quantity", partnerCenterSubscriptionId = "second", requestedQuantity = 10 });
        var lower = await Read(await admin.GetAsync(Estimate(id, reduction), Token));
        Assert.Equal(0, lower.GetProperty("seats").GetInt32());
        Assert.Equal(JsonValueKind.Null, lower.GetProperty("total").ValueKind);
        Assert.Equal(JsonValueKind.Null, lower.GetProperty("partnerCost").ValueKind);
        var higher = await Read(await admin.GetAsync(Estimate(id, addition), Token));
        Assert.Equal(2, higher.GetProperty("seats").GetInt32());
        Assert.Equal(JsonValueKind.Null, higher.GetProperty("total").ValueKind);
        Assert.Equal(20.02m, higher.GetProperty("partnerCost").GetDecimal());
        await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == addition).ExecuteUpdateAsync(s =>
            s.SetProperty(a => a.RenewalDate, Regions.Month.AddMonths(1)).SetProperty(a => a.RenewalSeats, 12)
             .SetProperty(a => a.RenewalCommitmentStart, DateTimeOffset.UtcNow.AddMonths(-11))
             .SetProperty(a => a.Status, "renewal_pending"), Token));
        var renewal = await Read(await admin.GetAsync(Estimate(id, addition), Token));
        Assert.Equal(JsonValueKind.Null, renewal.GetProperty("total").ValueKind);
        Assert.Equal(JsonValueKind.Null, renewal.GetProperty("partnerCost").ValueKind);
    }

    [Fact]
    public async Task Tier_uses_resulting_total_and_only_added_seats_are_priced_from_the_current_list()
    {
        var admin = await host.AddPartnerAsync();
        var user = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["licenses", "prices"];
            c.LicensesCommerceMode = "approval_required";
            c.BillingMarket = "DE";
            c.BillingMarkupPercent = 25m;
        });
        var id = user.Customer.Id;
        var subscriptionId = await Subscription(id);
        var foreign = await Subscription((await host.AddCustomerAsync()).Customer.Id);
        var action = await Request(user, new { actionType = "change_quantity", partnerCenterSubscriptionId = "example", requestedSeatDelta = 2 });
        var path = Estimate(id, action);
        var missing = await Read(await admin.GetAsync(path, Token));
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("listMonth").ValueKind);
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("total").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Estimate(Guid.NewGuid(), action), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync(path, Token)).StatusCode);

        var header = BillingTests.Header.Replace("Extra", "PricingTierRangeMin,PricingTierRangeMax");
        var commercial = BillingTests.Row.Replace(",AT,", ",DE,").Replace("Fictional product", "1,20");
        var first = commercial.Replace("Commercial", "Charity").Replace("1,20\n", "1,9\n").Replace("120.06", "120");
        var next = first.Replace("1,9\n", "10,20\n").Replace("120,", "96,");
        await BillingDatabaseTests.Import(admin, header + commercial + first + next + next.Replace("EUR", "GBP").Replace("96,", "240,"), "DE");
        var input = new { subscriptionId, currentQuantity = 8, quantity = 10 };
        var batch = new[] { input, input with { quantity = 9 }, input with { quantity = 21 },
            input with { currentQuantity = 7 }, input with { subscriptionId = foreign } };
        foreach (var client in new[] { user.Client, admin })
        {
            var prices = await Read(await client.PostAsJsonAsync(Cart(id), batch, Token));
            Assert.Equal("EUR", prices.GetProperty("currency").GetString());
            Assert.Equal([10m, 12.5m, null, null, null], prices.GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("unitPrice").Deserialize<decimal?>()));
            foreach (var name in new[] { "cost", "markup", "margin", "erp", "rawPayload" })
                Assert.DoesNotContain(name, prices.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
        var quote = await Read(await admin.GetAsync(path, Token));
        Assert.Equal(Regions.Month, quote.GetProperty("listMonth").Deserialize<DateOnly>());
        Assert.Equal("MONTHLY", quote.GetProperty("billingCycle").GetString());
        Assert.Equal(2, quote.GetProperty("seats").GetInt32());
        Assert.Equal(20m, quote.GetProperty("total").GetDecimal());
        Assert.Equal(16m, quote.GetProperty("partnerCost").GetDecimal());
        var buy = await Request(user, new { actionType = "buy", targetOfferId = "FICT-1", targetSkuId = "FICT-1:1",
            termDuration = "P1Y", billingPlan = "Monthly", requestedQuantity = 3 });
        Assert.Equal(37.53m, (await Read(await admin.GetAsync(Estimate(id, buy), Token))).GetProperty("total").GetDecimal());

        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id).ExecuteUpdateAsync(s =>
            s.SetProperty(c => c.BillingMarkupPercent, 0m), Token));
        Assert.Equal(16m, (await Read(await admin.GetAsync(path, Token))).GetProperty("total").GetDecimal());
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.Id == subscriptionId).ExecuteUpdateAsync(s =>
            s.SetProperty(r => r.Quantity, 10), Token));
        var fulfilled = await Read(await admin.GetAsync(path, Token));
        Assert.Equal(JsonValueKind.Null, fulfilled.GetProperty("total").ValueKind);
        Assert.Equal(JsonValueKind.Null, fulfilled.GetProperty("partnerCost").ValueKind);
        var metadata = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == action)
            .Select(a => a.Metadata).SingleAsync(Token));
        Assert.DoesNotContain("price", metadata!, StringComparison.OrdinalIgnoreCase);
    }
}

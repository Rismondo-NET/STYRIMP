using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.Tests;

/// <summary>Usage-based Azure items have no seats, so a seat change must be refused by the API whatever the screen offers.</summary>
public sealed class UsageSubscriptionRequestTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Path(Customer customer, bool admin = false) =>
        $"/api/v1/{(admin ? "admin/" : "")}customers/{customer.Id}/licenses/actions";

    private async Task<string> AddAsync(Customer customer, string? offerId, string payload, bool plan = false, int quantity = 1)
    {
        var id = Guid.NewGuid().ToString();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new LicenseSubscription
            {
                Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = id, OfferId = offerId,
                Status = "active", Quantity = quantity, IsAzurePlan = plan, RawPayload = payload,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow
            });
            return db.SaveChangesAsync(Token);
        });
        return id;
    }

    public static TheoryData<string?, string, bool> UsageRows => new()
    {
        { "MS-AZR-0145P", """{"billingType":"usage"}""", false },
        { "MS-AZR-0145P", """{"offerId":"MS-AZR-0145P"}""", false },
        { "OTHER", """{"billingType":"Usage"}""", false },
        { "OTHER", """{"unitType":"Usage-based"}""", false },
        { null, """{"productType":{"id":"Azure","subType":{"id":"Azure"}}}""", false },
        { null, "{}", true }
    };

    [Theory]
    [MemberData(nameof(UsageRows))]
    public async Task A_seat_change_for_a_usage_based_item_is_refused_with_a_plain_message(string? offer, string payload, bool plan)
    {
        var owner = await host.AddCustomerAsync("Customer.LicenseManager", c => c.AllowedModules = ["licenses", "azure"]);
        var admin = await host.AddPartnerAsync();
        var id = await AddAsync(owner.Customer, offer, payload, plan);
        foreach (var (client, path) in new[] { (owner.Client, Path(owner.Customer)), (admin, Path(owner.Customer, true)) })
        foreach (var body in new object[]
        {
            new { actionType = "change_quantity", partnerCenterSubscriptionId = id, requestedQuantity = 5 },
            new { actionType = "change_quantity", partnerCenterSubscriptionId = id, requestedSeatDelta = 2 }
        })
        {
            var response = await client.PostAsJsonAsync(path, body, Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var message = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("message").GetString();
            // An Azure plan is refused earlier, with its own message.
            Assert.Contains(plan ? "Azure" : "billed by use", message);
        }
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(a => a.CustomerId == owner.Customer.Id, Token)));
    }

    [Theory]
    [InlineData("""{"billingType":"license","productType":{"id":"OnlineServices"}}""")]
    [InlineData("""{"billingType":"license","productType":{"id":"Azure","subType":{"id":"Other"}}}""")]
    [InlineData("{}")]
    public async Task A_seat_change_for_a_license_is_still_recorded(string payload)
    {
        var owner = await host.AddCustomerAsync("Customer.LicenseManager");
        var id = await AddAsync(owner.Customer, "FICT-1", payload, quantity: 10);
        var response = await owner.Client.PostAsJsonAsync(Path(owner.Customer),
            new { actionType = "change_quantity", partnerCenterSubscriptionId = id, requestedQuantity = 12 }, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Suspend_and_cancel_of_a_usage_based_item_are_still_recorded()
    {
        var owner = await host.AddCustomerAsync("Customer.LicenseManager");
        foreach (var action in new[] { "suspend", "cancel" })
        {
            var id = await AddAsync(owner.Customer, "MS-AZR-0145P", """{"billingType":"usage"}""");
            Assert.Equal(HttpStatusCode.OK, (await owner.Client.PostAsJsonAsync(Path(owner.Customer),
                new { actionType = action, partnerCenterSubscriptionId = id }, Token)).StatusCode);
        }
    }
}

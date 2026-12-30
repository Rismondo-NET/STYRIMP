using System.Net;
using System.Net.Http.Json;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class RefundableQuantityTests
{
    [Fact]
    public async Task Broken_json_is_an_unreadable_response()
    {
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
            request.RequestUri!.Host == "login.microsoftonline.com"
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "test", expires_in = 3600 }) }
                : new(HttpStatusCode.OK) { Content = new StringContent("{") });
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
            adapter.GetSubscriptionDetailsAsync(Guid.NewGuid().ToString(), Guid.NewGuid(), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("{}", "unknown")]
    [InlineData("""{"autoRenewEnabled":false}""", "unknown")]
    [InlineData("""{"autoRenewEnabled":true}""", "unknown")]
    [InlineData("""{"scheduledActions":[]}""", "unknown")]
    [InlineData("""{"scheduledActions":[{"actionType":"RenewToNewTerm"}]}""", "renew")]
    [InlineData("""{"scheduledActions":[{"scheduledType":"TermEnd","actionType":"RenewToExtendedServiceTerm","instructions":{"quantity":9}}]}""", "extended")]
    [InlineData("""{"autoRenewEnabled":false,"scheduledActions":[{"actionType":"Cancel"}]}""", "cancel")]
    [InlineData("""{"scheduledActions":[{"scheduleType":"TermEnd","actionType":"RenewToNewTerm","instructions":{"quantity":7}}],"scheduledNextTermInstructions":{"quantity":4}}""", "change", 7)]
    [InlineData("""{"scheduledNextTermInstructions":{"quantity":4}}""", "change", 4)]
    [InlineData("""{"scheduledActions":[{"actionType":"Other"}],"scheduledNextTermInstructions":{"quantity":4}}""", "unknown")]
    [InlineData("""{"scheduledActions":[{"actionType":"Cancel","scheduleType":"Other"}]}""", "unknown")]
    [InlineData("""{"scheduledActions":[{"actionType":"Cancel","effectiveDate":"bad"}]}""", "unknown")]
    [InlineData("""{"scheduledActions":[{"actionType":"Cancel"},{"actionType":"RenewToNewTerm"}]}""", "unknown")]
    [InlineData("""{"scheduledActions":[{"actionType":"RenewToNewTerm","instructions":{"quantity":0}}]}""", "unknown")]
    [InlineData("""{"autoRenewEnabled":true,"scheduledActions":[{"actionType":"Cancel"}]}""", "unknown")]
    [InlineData("""{"scheduledNextTermInstructions":{"quantity":"5"}}""", "unknown")]
    [InlineData("""{"scheduledActions":"cancel"}""", "unknown")]
    public async Task Reads_only_explicit_end_of_term_instructions(string json, string state, int? seats = null)
    {
        var tenant = Guid.NewGuid();
        var id = Guid.NewGuid();
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "synthetic-token", expires_in = 3600 }) };
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/v1/customers/{tenant}/subscriptions/{id}", request.RequestUri.AbsolutePath);
            var body = json.Insert(1, $"\"id\":\"{id}\"" + (json.Length > 2 ? "," : ""));
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var result = await adapter.GetSubscriptionDetailsAsync(tenant.ToString(), id, TestContext.Current.CancellationToken);
        Assert.Null(result.Seats);
        Assert.Equal(new EndOfTerm(state, seats), result.EndOfTerm);
    }

    [Theory]
    [InlineData(""","quantity":1,"refundableQuantity":{"totalQuantity":2}""", null)]
    [InlineData(""","refundableQuantity":{"totalQuantity":2,"details":[{"quantity":2,"allowedUntilDateTime":"2027-01-01"}]}""", null)]
    [InlineData(""","quantity":1,"refundableQuantity":{"totalQuantity":1,"details":[{"quantity":2,"allowedUntilDateTime":"2099-01-01T10:00:00Z"}]}""", null)]
    [InlineData("", null)]
    [InlineData(""","refundableQuantity":{"totalQuantity":-1}""", null)]
    [InlineData(""","refundableQuantity":{"totalQuantity":4,"details":[{}]}""", null)]
    [InlineData(""","refundableQuantity":{"totalQuantity":4,"details":[{"quantity":-1,"allowedUntilDateTime":"2026-01-01T00:00:00Z"}]}""", null)]
    [InlineData(""","refundableQuantity":{"totalQuantity":4,"details":[{"quantity":2,"allowedUntilDateTime":"bad"}]}""", null)]
    [InlineData(""","refundableQuantity":{"totalQuantity":0}""", 0)]
    [InlineData(""","refundableQuantity":{"totalQuantity":4,"details":[]}""", 4)]
    [InlineData(""","refundableQuantity":{"totalQuantity":2,"details":[{"quantity":2,"allowedUntilDateTime":"2020-01-01T01:00:00+01:00"}]}""", 2)]
    public async Task Reads_only_the_matching_subscription_and_valid_quantities(string field, int? expected)
    {
        var tenant = Guid.NewGuid();
        var id = Guid.NewGuid();
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "synthetic-token", expires_in = 3600 }) };
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/v1/customers/{tenant}/subscriptions/{id}", request.RequestUri.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = new StringContent($$"""{"id":"{{id}}"{{field}}}""") };
        });
        var result = (await adapter.GetSubscriptionDetailsAsync(tenant.ToString(), id, TestContext.Current.CancellationToken)).Seats;
        Assert.Equal(expected, result?.Total);
        if (expected == 2)
            Assert.Equal(new SeatWindow(2, DateTimeOffset.Parse("2020-01-01T00:00:00Z")), Assert.Single(result!.Windows));
    }
}

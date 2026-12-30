using System.Net;
using System.Net.Http.Json;
using Platform.API.Services;
using Platform.Core.Entities;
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

    [Fact]
    public async Task Duplicate_properties_are_rejected_in_both_list_and_detail()
    {
        var tenant = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var item = $$"""{"id":"{{id}}","status":"active","status":"deleted"}""";
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
            request.RequestUri!.Host == "login.microsoftonline.com"
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "test", expires_in = 3600 }) }
                : new(HttpStatusCode.OK) { Content = new StringContent(request.RequestUri.AbsolutePath.EndsWith("/subscriptions")
                    ? $$"""{"items":[{{item}}]}""" : item) });
        var token = TestContext.Current.CancellationToken;
        var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync(tenant, token));
        Assert.Equal("Partner Center returned an unreadable answer.", error.Message);
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => adapter.GetSubscriptionDetailsAsync(tenant, id, token));
    }

    [Theory]
    [InlineData("P1Y", "monthly", "match")]
    [InlineData("P1M", "monthly", "differs")]
    [InlineData("P1Y", "annual", "differs")]
    [InlineData("unknown", "monthly", "pending")]
    [InlineData("P1Y", "unknown", "pending")]
    [InlineData(null, null, "match")]
    public async Task Planned_term_and_cycle_come_from_product_with_outer_fallback(string? term, string? cycle, string state)
    {
        object product = term == null ? new { productId = "Product", skuId = "1" } :
            new { productId = "Product", skuId = "1", termDuration = term, billingCycle = cycle };
        var instructions = new { quantity = 4, product, termDuration = "P1Y", billingCycle = "monthly" };
        var details = await Detail(new { commitmentEndDate = "2026-12-31",
            scheduledActions = new[] { new { actionType = "RenewToNewTerm", instructions } } });
        var item = new LicenseSubscription { Status = "active", CommitmentEndAt = DateTimeOffset.Parse("2026-12-31T23:59:59Z") };
        var action = new LicenseCommerceAction { ActionType = "change_quantity", RenewalDate = new(2027, 1, 1) };
        var check = LicenseVerificationJob.Scheduled(action, 4, new("PRODUCT", "1", "P1Y", "MONTHLY"), item, details, item.CommitmentEndAt.Value);
        Assert.Equal(state, check.MatchesAtLastCheck ? "match" : check.State);
        Assert.DoesNotContain("Product", System.Text.Json.JsonSerializer.Serialize(details.EndOfTerm), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<SubscriptionDetails> Detail(object body)
    {
        var id = Guid.NewGuid();
        var data = System.Text.Json.JsonSerializer.SerializeToNode(body)!;
        data["id"] = id;
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
            request.RequestUri!.Host == "login.microsoftonline.com"
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "test", expires_in = 3600 }) }
                : new(HttpStatusCode.OK) { Content = JsonContent.Create(data) });
        return await adapter.GetSubscriptionDetailsAsync(Guid.NewGuid().ToString(), id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Auto_renew_on_with_no_instruction_differs_after_26_hours()
    {
        var details = await Detail(new { autoRenewEnabled = true, scheduledActions = Array.Empty<object>(), commitmentEndDate = "2026-12-31" });
        var at = DateTimeOffset.Parse("2026-12-15T00:00:00Z");
        var action = new LicenseCommerceAction { ActionType = "cancel", RenewalDate = new(2027, 1, 1), ExecutedAt = at };
        var item = new LicenseSubscription { Status = "active", CommitmentEndAt = details.CommitmentEnd };
        string Check(int hours) => LicenseVerificationJob.Scheduled(action, null, null, item, details, at.AddHours(hours)).State;
        Assert.Equal("pending", Check(25));
        Assert.Equal("differs", Check(26));
    }

    [Fact]
    public async Task Midnight_and_last_second_of_the_same_UTC_day_are_the_same_commitment_end()
    {
        var details = await Detail(new { commitmentEndDate = "2023-12-27T00:00:00Z", commitmentEndDateTime = "2023-12-27T23:59:59Z",
            scheduledActions = new[] { new { actionType = "Cancel" } } });
        Assert.Equal("cancel", details.EndOfTerm.State);
        Assert.Equal(DateTimeOffset.Parse("2023-12-27T23:59:59Z"), details.CommitmentEnd);
    }

    [Theory]
    [InlineData("bad", "2026-12-31T23:59:59Z")]
    [InlineData("2026-12-31", "2027-01-31T23:59:59Z")]
    [InlineData("2026-12-31", "bad")]
    public async Task Invalid_commitment_dates_cannot_be_repaired_by_another_field(string commitmentEndDate, string commitmentEndDateTime)
    {
        var details = await Detail(new { commitmentEndDate, commitmentEndDateTime,
            scheduledActions = new[] { new { actionType = "Cancel", effectiveDate = "2026-12-31T00:00:00Z" } } });
        Assert.Equal(EndOfTerm.Unknown, details.EndOfTerm);
        Assert.Null(details.AutoRenewOff);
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

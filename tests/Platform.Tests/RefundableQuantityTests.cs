using System.Net;
using System.Net.Http.Json;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class RefundableQuantityTests
{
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
        var result = await adapter.GetRefundableQuantityAsync(tenant.ToString(), id, TestContext.Current.CancellationToken);
        Assert.Equal(expected, result?.Total);
        if (expected == 2)
            Assert.Equal(new SeatWindow(2, DateTimeOffset.Parse("2020-01-01T00:00:00Z")), Assert.Single(result!.Windows));
    }
}

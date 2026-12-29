using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class AzureAdapterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly string Tenant = Guid.NewGuid().ToString();
    private static readonly Guid Plan = Guid.NewGuid();
    private static readonly string Path = $"/v1/customers/{Tenant}/subscriptions/{Plan}/azureEntitlements";

    private static PartnerCenterAdapter Create(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.Host == "login.microsoftonline.com")
                return Json(new { access_token = "synthetic-token", expires_in = 3600 });

            Assert.Equal("api.partnercenter.microsoft.com", request.RequestUri.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            return answer(request);
        });

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    private static object Item(Guid id) => new { id, subscriptionId = Plan, friendlyName = "Production", status = "active" };

    [Fact]
    public async Task Discovery_uses_the_product_type_and_subtype_even_when_a_plan_was_renamed()
    {
        using var adapter = Create(request =>
        {
            Assert.Equal($"/v1/customers/{Tenant}/subscriptions", request.RequestUri!.AbsolutePath);
            return Json(new
            {
                items = new object[]
                {
                    new { id = "plan", friendlyName = "Renamed", productType = new { id = "Azure", subType = new { id = "Azure" } } },
                    new { id = "other", friendlyName = "Azure plan", productType = new { id = "Azure", subType = new { id = "Other" } } },
                    new { id = "legacy", offerId = "MS-AZR-0145P" },
                    new { id = "misleading", friendlyName = "Azure plan" }
                }
            });
        });

        Assert.Equal("plan", Assert.Single(await adapter.GetSubscriptionsAsync(Tenant, Token), s => s.IsAzurePlan).Id);
    }

    [Theory]
    [InlineData("link")]
    [InlineData("linkWithHeader")]
    [InlineData("header")]
    [InlineData("body")]
    public async Task Every_page_is_a_GET_within_the_original_plan(string paging)
    {
        var firstId = Guid.NewGuid();
        var lastId = Guid.NewGuid();
        var requests = 0;
        using var adapter = Create(request =>
        {
            Assert.Equal(Path, request.RequestUri!.AbsolutePath);
            if (++requests == 1)
            {
                Assert.Empty(request.RequestUri.Query);
                var first = new { totalCount = 2, items = new[] { Item(firstId) } };
                if (paging == "body") return Json(new { first.totalCount, first.items, continuationToken = "token" });
                if (paging == "header")
                {
                    var response = Json(first);
                    response.Headers.Add("MS-ContinuationToken", "token");
                    return response;
                }
                var uri = Path + (paging == "link" ? "?page=2" : "?seekOperation=Next");
                var headers = paging == "link" ? [] : new[] { new { key = "MS-ContinuationToken", value = "token" } };
                return Json(new { first.totalCount, first.items, links = new { next = new { uri, method = "GET", headers } } });
            }
            Assert.Equal(paging == "link" ? "?page=2" : "?seekOperation=Next", request.RequestUri.Query);
            if (paging != "link") Assert.Equal("token", Assert.Single(request.Headers.GetValues("MS-ContinuationToken")));
            return Json(new { totalCount = 2, items = new[] { Item(lastId) } });
        });

        var result = await adapter.GetAzureEntitlementsAsync(Tenant, Plan, Token);
        Assert.Equal([firstId, lastId], result.Select(row => row.Id));
        Assert.Equal("Production", result.First().FriendlyName);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("<html>error</html>")]
    [InlineData("{}")]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"totalCount":1,"items":[]}""")]
    [InlineData("""{"totalCount":0,"items":null}""")]
    [InlineData("""{"totalCount":0,"items":[],"links":{"next":{}}}""")]
    public async Task An_unreadable_or_truncated_collection_is_a_failure(string body)
    {
        using var adapter = Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetAzureEntitlementsAsync(Tenant, Plan, Token));
    }

    [Theory]
    [InlineData("id", "invalid")]
    [InlineData("subscriptionId", "00000000-0000-0000-0000-000000000001")]
    [InlineData("status", " ")]
    [InlineData("friendlyName", null)]
    public async Task A_single_incomplete_or_wrong_plan_item_invalidates_the_result(string property, string? value)
    {
        var bad = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(Item(Guid.NewGuid())))!;
        bad[property] = value;
        using var adapter = Create(_ => Json(new { totalCount = 2, items = new[] { Item(Guid.NewGuid()), bad } }));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetAzureEntitlementsAsync(Tenant, Plan, Token));
    }

    [Theory]
    [InlineData("https://example.invalid", "GET")]
    [InlineData("/v1/customers/other/subscriptions/other/azureEntitlements", "GET")]
    [InlineData("?page=2", "POST")]
    public async Task Next_links_cannot_change_host_customer_plan_or_method(string uri, string method)
    {
        var calls = 0;
        using var adapter = Create(_ =>
        {
            calls++;
            return Json(new { totalCount = 2, items = new[] { Item(Guid.NewGuid()) }, links = new { next = new { uri, method } } });
        });
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetAzureEntitlementsAsync(Tenant, Plan, Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_broken_later_page_does_not_return_the_first_page_as_complete()
    {
        var calls = 0;
        using var adapter = Create(_ => ++calls == 1
            ? Json(new { totalCount = 1, items = new[] { Item(Guid.NewGuid()) }, continuationToken = "next" })
            : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = JsonContent.Create(new { totalCount = 1, items = new[] { Item(Guid.NewGuid()) } }) });
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetAzureEntitlementsAsync(Tenant, Plan, Token));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Repeated_tokens_and_duplicate_ids_cannot_pass_as_a_complete_inventory()
    {
        using var repeated = Create(_ => Json(new { totalCount = 1, items = new[] { Item(Guid.NewGuid()) }, continuationToken = "same" }));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => repeated.GetAzureEntitlementsAsync(Tenant, Plan, Token));

        var id = Guid.NewGuid();
        using var duplicates = Create(_ => Json(new { totalCount = 2, items = new[] { Item(id), Item(id) } }));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => duplicates.GetAzureEntitlementsAsync(Tenant, Plan, Token));
    }

    [Fact]
    public async Task A_throttled_read_retries_and_can_confirm_an_empty_plan()
    {
        var calls = 0;
        using var adapter = Create(_ =>
        {
            if (++calls > 1) return Json(new { totalCount = 0, items = Array.Empty<object>() });
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        });
        Assert.Empty(await adapter.GetAzureEntitlementsAsync(Tenant, Plan, Token));
        Assert.Equal(2, calls);
    }
}

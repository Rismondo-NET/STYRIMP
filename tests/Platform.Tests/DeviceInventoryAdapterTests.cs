using System.Net;
using System.Net.Http.Json;
using Platform.Core.Modules.Customers;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed class DeviceInventoryAdapterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("devicesCount", false)]
    [InlineData("deviceCount", false)]
    [InlineData(null, false)]
    [InlineData("devicesCount", true)]
    public async Task Move_reads_every_page_with_either_count_spelling(string? countField, bool header)
    {
        var pages = 0;
        var batch = new Dictionary<string, object> { ["id"] = "A" };
        if (countField != null) batch[countField] = 101;
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/token", StringComparison.Ordinal))
                return Json(new { access_token = "synthetic-token", expires_in = 3600 });
            if (path.EndsWith("/deviceBatches", StringComparison.Ordinal)) return Json(new { items = new[] { batch } });
            Assert.EndsWith("/deviceBatches/A/devices", path);
            if (++pages == 2)
            {
                Assert.Equal("next", Assert.Single(request.Headers.GetValues("MS-ContinuationToken")));
                return Json(new { items = new[] { new { id = "last" } } });
            }
            Assert.Equal(1, pages);
            var first = Json(new { continuationToken = "next", items = Enumerable.Range(1, 100).Select(i => new { id = $"device-{i}" }) });
            if (header) first.Headers.Add("MS-ContinuationToken", "next");
            return first;
        });

        Assert.Equal(101, (await MoveInventory.LoadAsync(adapter, "customer", Token)).Members.Count);
        Assert.Equal(2, pages);
    }

    private static PartnerCenterAdapter Inventory(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        PartnerCenterAdapterTests.CreateWithHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Answer("""{"access_token":"synthetic-token","expires_in":3600}""") : respond(request));

    private static HttpResponseMessage Answer(string body, params string[] headers)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        if (headers.Length > 0) response.Headers.Add("MS-ContinuationToken", headers);
        return response;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Both_list_calls_accept_header_or_body_and_per_page_or_collection_counts(bool header)
    {
        var calls = 0;
        using var adapter = Inventory(request =>
        {
            var groups = request.RequestUri!.AbsolutePath.EndsWith("/deviceBatches", StringComparison.Ordinal);
            var first = ++calls % 2 == 1;
            var count = groups ? 1 : 2;
            if (first)
            {
                var token = header ? "" : ""","continuationToken":"next" """;
                return Answer($$"""{"items":[{"id":"first"}],"totalCount":{{count}}{{token}}}""", header ? ["next"] : []);
            }
            Assert.Equal("?seekOperation=Next", request.RequestUri.Query);
            Assert.Equal("next", Assert.Single(request.Headers.GetValues("MS-ContinuationToken")));
            return Answer($$"""{"items":[{"id":"last"}],"totalCount":{{count}}}""");
        });
        Assert.Equal(2, (await adapter.GetDeviceBatchesAsync("customer", Token, requireComplete: true)).Count);
        Assert.Equal(2, (await adapter.GetBatchDevicesAsync("customer", "first", Token, requireComplete: true)).Count);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("""{"items":[{"id":"a"}],"continuationToken":"two"}""", "one")]
    [InlineData("""{"items":[{"id":"a"}],"continuationToken":" "}""")]
    [InlineData("""{"items":[{"id":"a"}],"continuationToken":{}}""")]
    [InlineData("""{"items":[{"id":"a"}],"links":{"next":{"uri":"/customers/other/deviceBatches"}}}""")]
    [InlineData("""{"items":[{"id":"a"},{"id":"A"}]}""")]
    [InlineData("""{"items":[{"id":"a","id":"b"}]}""")]
    [InlineData("""{"items":[{"id":"a"}],"items":[]}""")]
    [InlineData("""{"items":[{"id":"a"}],"totalCount":2}""")]
    [InlineData("""{"items":[{"id":"a"}],"totalCount":0}""")]
    [InlineData("""{"items":[],"totalCount":"invalid"}""")]
    [InlineData("""{"items":[{"id":"a"}]}""", "one", "two")]
    public async Task Ambiguous_pages_cannot_authorize_a_move(string body, params string[] headers)
    {
        var calls = 0;
        using var adapter = Inventory(_ => { calls++; return Answer(body, headers); });
        var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() => MoveInventory.LoadAsync(adapter, "customer", Token));
        Assert.Null(error.ProviderErrorRaw);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("""{"items":[{"id":"b"}],"continuationToken":"one"}""")]
    [InlineData("""{"items":[{"id":"A"}],"continuationToken":"two"}""")]
    [InlineData("""{"items":[{"id":"b"}],"totalCount":4}""")]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"id":"b"}]}""")]
    public async Task Repeated_or_truncated_pages_fail_before_returning_any_members(string second)
    {
        var calls = 0;
        using var adapter = Inventory(_ => Answer(++calls == 1
            ? """{"items":[{"id":"a"}],"continuationToken":"one","totalCount":3}""" : second));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchDevicesAsync("customer", "A", Token, true));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_pages_and_equivalent_escaped_segments_continue_on_the_same_resource(bool strict)
    {
        var calls = 0;
        using var adapter = Inventory(request =>
        {
            Assert.EndsWith("/deviceBatches/Laptops (2024)/devices", Uri.UnescapeDataString(request.RequestUri!.AbsolutePath));
            if (++calls > 1) Assert.Equal($"next{calls - 1}", Assert.Single(request.Headers.GetValues("MS-ContinuationToken")));
            return calls switch
            {
                1 => Answer("""{"items":[],"continuationToken":"next1","totalCount":1}"""),
                2 => Answer("""{"items":[],"links":{"next":{"uri":"/v1/customers/customer/deviceBatches/Laptops%20(2024)/devices","headers":[{"key":"MS-ContinuationToken","value":"next2"}]}}}"""),
                3 => Answer("""{"items":[{"id":"one"}],"continuationToken":"next3"}"""),
                4 => Answer("""{"items":[]}"""),
                _ => throw new InvalidOperationException()
            };
        });
        Assert.Equal("one", Assert.Single(await adapter.GetBatchDevicesAsync("customer", "Laptops (2024)", Token, strict)).Id);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_pages_still_reject_repeated_tokens_and_changed_path_segments(bool strict)
    {
        using var repeated = Inventory(_ => Answer("""{"items":[],"continuationToken":"again"}"""));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => repeated.GetDeviceBatchesAsync("customer", Token, strict));
        using var changed = Inventory(_ => Answer("""{"items":[],"continuationToken":"next","links":{"next":{"uri":"/customers/customer/deviceBatches/A/B/devices"}}}"""));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => changed.GetBatchDevicesAsync("customer", "A/B", Token, strict));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_move_reads_reject_duplicate_ids(bool strict)
    {
        var calls = 0;
        using var adapter = Inventory(_ => Answer(++calls % 2 == 1
            ? """{"items":[{"id":"A"}],"continuationToken":"next"}""" : """{"items":[{"id":"A"}]}"""));
        if (strict)
        {
            await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetDeviceBatchesAsync("customer", Token, strict));
            await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchDevicesAsync("customer", "A", Token, strict));
        }
        else
        {
            Assert.Equal(2, (await adapter.GetDeviceBatchesAsync("customer", Token, strict)).Count);
            Assert.Equal(2, (await adapter.GetBatchDevicesAsync("customer", "A", Token, strict)).Count);
        }
    }

    [Fact]
    public async Task Explicit_null_oobe_is_unassigned_but_missing_malformed_or_contradictory_values_are_unreadable()
    {
        using var adapter = Inventory(_ => Answer("""
            {"items":[
                {"id":"a","policies":[{"key":"o_o_b_e","value":null}]},
                {"id":"b","policies":[{"key":"o_o_b_e"}]},
                {"id":"c","policies":[{"key":"o_o_b_e","value":""}]},
                {"id":"d","policies":[{"key":"o_o_b_e","value":{}}]},
                {"id":"e","policies":[{"key":"other","value":null}]},
                {"id":"f","policies":[null]},
                {"id":"g","profileId":"profile","policies":[{"key":"o_o_b_e","value":null}]},
                {"id":"h","policies":[{"key":"o_o_b_e","value":null},{"key":"o_o_b_e","value":"profile"}]}
            ]}
            """));
        var devices = await adapter.GetBatchDevicesAsync("customer", "A", Token, true);
        var unassigned = Assert.Single(devices, d => d.ProfileReadable);
        Assert.Equal("a", unassigned.Id);
        Assert.Null(unassigned.ProfileId);
    }

    [Fact]
    public async Task Even_distinct_tokens_have_a_bound()
    {
        var calls = 0;
        using var adapter = Inventory(_ =>
        {
            Assert.True(++calls <= 1000);
            return Answer($$"""{"items":[{"id":"{{calls}}"}],"continuationToken":"{{calls}}"}""");
        });
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetDeviceBatchesAsync("customer", Token));
        Assert.Equal(1000, calls);
    }

    [Theory]
    [InlineData("""{"id":"A","deviceCount":2}""")]
    [InlineData("""{"id":"A","devicesCount":"2"}""")]
    [InlineData("""{"id":"A","deviceCount":1,"devicesCount":2}""")]
    [InlineData("""{"id":"A","devicesCount":"bad"}""")]
    [InlineData("""{"id":"A","devicesCount":-1}""")]
    public async Task Only_moves_require_reliable_group_counts(string batch)
    {
        using var adapter = Inventory(request => Answer(request.RequestUri!.AbsolutePath.EndsWith("/devices", StringComparison.Ordinal)
            ? """{"items":[{"id":"one"}]}""" : $$"""{"items":[{{batch}}]}"""));
        Assert.Single(await adapter.GetDeviceBatchesAsync("customer", Token));
        Assert.Single(await adapter.GetBatchDevicesAsync("customer", "A", Token));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => MoveInventory.LoadAsync(adapter, "customer", Token));
    }

    [Fact]
    public async Task Stale_page_totals_do_not_block_ordinary_reads()
    {
        using var adapter = Inventory(_ => Answer("""{"items":[{"id":"one"}],"totalCount":2}"""));
        Assert.Single(await adapter.GetDeviceBatchesAsync("customer", Token));
        Assert.Single(await adapter.GetBatchDevicesAsync("customer", "A", Token));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchDevicesAsync("customer", "A", Token, true));
    }

    [Fact]
    public async Task One_device_listed_in_two_groups_makes_the_move_inventory_ambiguous()
    {
        using var adapter = Inventory(request => Answer(request.RequestUri!.AbsolutePath.EndsWith("/devices", StringComparison.Ordinal)
            ? """{"items":[{"id":"one"}]}""" : """{"items":[{"id":"A"},{"id":"B"}]}"""));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => MoveInventory.LoadAsync(adapter, "customer", Token));
    }
}

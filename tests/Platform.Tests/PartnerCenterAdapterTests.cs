using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

/// <summary>Reads made-up Partner Center answers. Nothing leaves the process.</summary>
public sealed class PartnerCenterAdapterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("<html></html>")]
    [InlineData("""{"items":null}""")]
    [InlineData("""{"items":{}}""")]
    [InlineData("""{"items":["text"]}""")]
    [InlineData("""{"items":[{"id":"one"},{"friendlyName":"No ID"}]}""")]
    [InlineData("""{"items":[{"id":{}}]}""")]
    [InlineData("""{"items":[{"id":["one"]}]}""")]
    [InlineData("""{"items":[{"id":" "}]}""")]
    public async Task An_incomplete_answer_is_a_failure_and_not_an_empty_inventory(string body)
    {
        using var adapter = Create(() => Json(body));

        var subscriptions = await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync("customer", Token));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchDevicesAsync("customer", "group", Token));

        Assert.Equal("Partner Center returned an unreadable answer.", subscriptions.Message);
    }

    [Theory]
    [InlineData("<html></html>")]
    [InlineData("[]")]
    public async Task An_unreadable_customer_answer_is_not_a_refusal(string body)
    {
        using var adapter = Create(() => Json(body));

        var result = await adapter.GetCustomerByTenantAsync("tenant", Token);

        Assert.False(result.IsCustomer);
        Assert.True(result.IsTransientError);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_rejected_integration_app_is_not_reported_as_a_passing_problem(HttpStatusCode status)
    {
        using var adapter = Create(() => new HttpResponseMessage(status) { Content = new StringContent("private-provider-text-4711") });

        var result = await adapter.GetCustomerByTenantAsync("tenant", Token);

        Assert.True(result.IsCredentialRejected);
        AssertRejectedMessage(result);
    }

    [Fact]
    public async Task A_rejected_token_request_is_reported_as_a_rejected_integration_app()
    {
        using var adapter = Create(() => Json("{}"), tokenResponse: () =>
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("private-provider-text-4711") });

        var result = await adapter.GetCustomerByTenantAsync("tenant", Token);

        Assert.True(result.IsCredentialRejected);
        AssertRejectedMessage(result);
    }

    [Fact]
    public async Task A_missing_customer_is_not_reported_as_a_rejected_integration_app()
    {
        using var adapter = Create(() => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await adapter.GetCustomerByTenantAsync("tenant", Token);

        Assert.False(result.IsCredentialRejected);
        Assert.IsType<InvalidOperationException>(Record.Exception(() => CustomerVerification.RequirePartnerCenterId(result)));
    }

    private static void AssertRejectedMessage(PartnerCenterCustomerResult result)
    {
        var error = Assert.Throws<CustomerVerificationUnavailableException>(() => CustomerVerification.RequirePartnerCenterId(result));
        Assert.Contains("rejected STYRIMP - Partner Center", error.Message);
        Assert.DoesNotContain("few minutes", error.Message);
        Assert.DoesNotContain("private-provider-text", error.Message);
    }

    [Fact]
    public void A_busy_Partner_Center_still_asks_the_administrator_to_wait()
    {
        var result = new PartnerCenterCustomerResult { ProviderErrorRaw = "private", IsTransientError = true };

        var error = Assert.Throws<CustomerVerificationUnavailableException>(() => CustomerVerification.RequirePartnerCenterId(result));

        Assert.Contains("few minutes", error.Message);
        Assert.DoesNotContain("private", error.Message);
    }

    [Fact]
    public async Task Device_inventory_identifies_a_failed_token_read()
    {
        using var adapter = Create(() => Json("""{"items":[]}"""), """{"access_token":"synthetic-token"}""");
        await Assert.ThrowsAsync<PartnerCenterAuthorizationException>(() => adapter.GetDeviceBatchesAsync("customer", Token));
    }

    [Fact]
    public async Task A_throttled_sign_in_keeps_its_waiting_time_for_device_reads()
    {
        using var adapter = Create(() => Json("""{"items":[]}"""), tokenResponse: () =>
        {
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3600));
            return limited;
        });
        var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetDeviceBatchesAsync("customer", Token));
        Assert.Equal((HttpStatusCode.TooManyRequests, "3600"), (error.StatusCode, error.RetryAfter));
    }

    [Fact]
    public async Task A_lost_sign_in_connection_is_retried_and_a_refused_one_is_not()
    {
        var signIns = 0;
        using var lost = Create(() => Json("""{"totalCount":0,"items":[]}"""), tokenResponse: () => ++signIns == 1
            ? throw new HttpRequestException("reset") : Json("""{"access_token":"synthetic-token","expires_in":3600}"""));
        Assert.Empty(await lost.GetDeviceBatchesAsync("customer", Token));
        Assert.Equal(2, signIns);

        signIns = 0;
        using var refused = Create(() => Json("{}"), tokenResponse: () => { signIns++; return new(HttpStatusCode.BadRequest); });
        await Assert.ThrowsAsync<PartnerCenterAuthorizationException>(() => refused.GetDeviceBatchesAsync("customer", Token));
        Assert.Equal(1, signIns);
    }

    [Fact]
    public async Task A_customer_without_a_company_profile_is_still_confirmed()
    {
        using var adapter = Create(() => Json("""{"id":"one","companyProfile":null}"""));

        var result = await adapter.GetCustomerByTenantAsync("tenant", Token);

        Assert.Equal((true, "one", null), (result.IsCustomer, result.PartnerCenterId, result.Name));
    }

    [Fact]
    public async Task Duplicate_subscription_ids_across_pages_reject_the_whole_inventory()
    {
        var page = 0;
        using var adapter = Create(() =>
        {
            var response = Json(++page == 1 ? """{"items":[{"id":"one","status":"active"}]}""" : """{"items":[{"id":"ONE","status":"deleted"}]}""");
            if (page == 1) response.Headers.Add("MS-ContinuationToken", "next");
            return response;
        });
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync("customer", Token));
        Assert.Equal(2, page);
    }

    [Theory]
    [InlineData("6f9619ff-8b86-d011-b42d-00c04fc964ff", "6F9619FF8B86D011B42D00C04FC964FF", true)]
    [InlineData("opaque-1", "opaque1", false)]
    public async Task Subscription_ids_in_another_GUID_format_are_duplicates(string first, string second, bool duplicate)
    {
        using var adapter = Create(() => Json($$"""{"items":[{"id":"{{first}}"},{"id":"{{second}}"}]}"""));
        if (duplicate) await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync("customer", Token));
        else Assert.Equal([first, second], (await adapter.GetSubscriptionsAsync("customer", Token)).Select(s => s.Id));
    }

    [Fact]
    public async Task An_empty_collection_is_an_empty_inventory()
    {
        using var adapter = Create(() => Json("""{"totalCount":0,"items":[]}"""));

        Assert.Empty(await adapter.GetSubscriptionsAsync("customer", Token));
    }

    [Fact]
    public async Task One_catalogue_entry_without_an_ID_does_not_hide_the_others()
    {
        using var adapter = Create(() => Json("""{"items":[{"id":"one"},{"title":"No ID"}]}"""));

        Assert.Equal("one", Assert.Single(await adapter.GetCatalogProductsAsync("AT", "OnlineServices", cancellationToken: Token)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_last_network_failure_or_timeout_is_a_provider_failure(bool timeout)
    {
        var attempts = 0;
        using var adapter = Create(() =>
        {
            if (++attempts == 5)
            {
                throw timeout ? new TaskCanceledException("synthetic") : new HttpRequestException("synthetic");
            }

            var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return busy;
        });

        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync("customer", Token));
        Assert.Equal(5, attempts);
    }

    [Fact]
    public async Task An_unreadable_sign_in_answer_is_a_provider_failure_without_its_content()
    {
        using var adapter = Create(() => Json("""{"items":[]}"""), """{"access_token":"synthetic-token"}""");

        var failure = await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetSubscriptionsAsync("customer", Token));

        Assert.Null(failure.ProviderErrorRaw);
        Assert.DoesNotContain("synthetic-token", failure.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("TRUE")]
    [InlineData(" true ")]
    public async Task No_change_is_sent_unless_the_setting_is_exactly_true(string? setting)
    {
        var requests = 0;
        using var adapter = Create(() => { requests++; return Json("{}"); }, writes: setting);

        foreach (var write in Writes(adapter))
        {
            var failure = await Assert.ThrowsAsync<PartnerCenterApiException>(write);
            Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
        }

        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task Changes_are_sent_when_the_setting_is_true()
    {
        var requests = 0;
        using var adapter = Create(() =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.Location = new Uri("/customers/customer/batchJobStatus/job", UriKind.Relative);
            return response;
        }, writes: "true");

        foreach (var write in Writes(adapter))
        {
            Assert.Equal(HttpStatusCode.Accepted, (await write()).StatusCode);
        }

        Assert.Equal(4, requests);
    }

    [Fact]
    public async Task Requests_share_one_sign_in_until_the_token_is_refused_or_the_secret_changes()
    {
        using var cache = new PartnerCenterTokenCache();
        var signIns = 0;
        async Task<(string, DateTime)> SignIn()
        {
            var number = Interlocked.Increment(ref signIns);
            await Task.Delay(20, Token);
            return ($"token-{number}", DateTime.UtcNow.AddHours(1));
        }

        var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetAsync("secret-1", SignIn, Token)));
        Assert.All(tokens, token => Assert.Equal("token-1", token));

        cache.Remove("an older token");
        Assert.Equal("token-1", await cache.GetAsync("secret-1", SignIn, Token));
        cache.Remove("token-1");
        Assert.Equal("token-2", await cache.GetAsync("secret-1", SignIn, Token));
        Assert.Equal("token-3", await cache.GetAsync("secret-2", SignIn, Token));
    }

    [Fact]
    public async Task A_failed_or_expiring_sign_in_is_not_kept()
    {
        using var cache = new PartnerCenterTokenCache();
        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetAsync("secret", () => throw new HttpRequestException(), Token));

        Assert.Equal("short", await cache.GetAsync("secret", () => Task.FromResult(("short", DateTime.UtcNow.AddMinutes(4))), Token));
        Assert.Equal("long", await cache.GetAsync("secret", () => Task.FromResult(("long", DateTime.UtcNow.AddHours(1))), Token));
    }

    [Theory]
    [InlineData("/customers/a/deviceBatches", true)]
    [InlineData("/customers/a/deviceBatches/b/devices/c", true)]
    [InlineData("/customers/a/DevicePolicyUpdates", true)]
    [InlineData("/customers/a/DevicePolicyUpdates/orders", false)]
    [InlineData("/customers/a/DevicePolicyUpdates?x", false)]
    [InlineData("/customers/a/DevicePolicyUpdates/", false)]
    [InlineData("/customers/a/batchJobStatus/x", false)]
    [InlineData("/customers/a/deviceBatches/%2E%2E/subscriptions", false)]
    [InlineData("/customers/a/orders", false)]
    [InlineData("/customers/a/carts", false)]
    [InlineData("/customers/a/carts/b/checkout", false)]
    [InlineData("/customers/a/subscriptions/b", false)]
    [InlineData("/customers/a/deviceBatches/../orders", false)]
    [InlineData("/customers//deviceBatches", false)]
    [InlineData("/customers", false)]
    public void Only_Device_Groups_can_be_changed(string path, bool allowed) =>
        Assert.Equal(allowed, PartnerCenterAdapter.IsDeviceGroupPath(path));

    [Theory]
    [InlineData("https://example.test/v1/customers/customer/batchJobStatus/one")]
    [InlineData("/customers/other/batchJobStatus/one")]
    [InlineData("/customers/customer/batchJobStatus/one?next=evil")]
    [InlineData("/customers/customer/batchJobStatus/../orders")]
    [InlineData("/customers/customer/batchJobStatus/%2e%2e")]
    [InlineData("/customers/customer/batchJobStatus/")]
    public async Task Foreign_or_invalid_tracking_addresses_never_leave_the_process(string location)
    {
        using var adapter = Create(() => throw new InvalidOperationException());
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchJobStatusAsync("customer", location, Token));
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("{}")]
    [InlineData("""{"status":"finished"}""")]
    [InlineData("""{"status":"finished","devicesStatus":[]}""")]
    [InlineData("""{"status":"finished","devicesStatus":[{"deviceId":"id"}]}""")]
    [InlineData("""{"status":"finished","devicesStatus":[{"status":"finished","serialNumber":3}]}""")]
    [InlineData("""{"status":"finished","devicesStatus":[{"deviceId":"id","status":"finished","errorCode":"812"}]}""")]
    [InlineData("""{"status":"finished","devicesStatus":[{"deviceId":"id","status":"in-progress"}]}""")]
    [InlineData("""{"status":"cancelled","devicesStatus":[{"deviceId":"id","status":"finished"}]}""")]
    [InlineData("""{"status":"finished","devicesStatus":[{"deviceId":"a","status":"finished"},{"deviceId":"b","status":"skipped"}]}""")]
    public async Task Broken_status_is_not_a_success(string body)
    {
        using var adapter = Create(() => Json(body));
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.GetBatchJobStatusAsync("customer", "/customers/customer/batchJobStatus/a", Token));
    }

    [Fact]
    public async Task Device_failure_is_preserved_in_a_finished_batch()
    {
        using var adapter = Create(() => Json("""{"status":"finished","devicesStatus":[{"deviceId":"d","status":"finished_with_errors","errorCode":808}]}"""),
            inspect: request => Assert.Equal("https://api.partnercenter.microsoft.com/v1/customers/customer/batchJobStatus/job-1", request.RequestUri!.AbsoluteUri));
        var job = await adapter.GetBatchJobStatusAsync("customer", "https://api.partnercenter.microsoft.com/v1/customers/customer/batchJobStatus/job-1", Token);
        Assert.True(job.Finished);
        Assert.Equal("808", Assert.Single(job.Devices).ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/customers/other/batchJobStatus/job")]
    [InlineData("https://example.test/customers/customer/batchJobStatus/job")]
    public async Task An_untrackable_profile_assignment_is_not_reported_as_success(string? location)
    {
        using var adapter = Create(() =>
        {
            var result = new HttpResponseMessage(HttpStatusCode.Accepted);
            if (location != null) result.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return result;
        }, writes: "true");
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => adapter.AssignDeviceProfileAsync("customer", "device", "profile", Token));
    }

    [Fact]
    public async Task A_throttled_status_read_is_one_attempt_and_preserves_retry_after()
    {
        var calls = 0;
        using var adapter = Create(() =>
        {
            calls++;
            var result = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            result.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(80));
            return result;
        });
        var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() =>
            adapter.GetBatchJobStatusAsync("customer", "/customers/customer/batchJobStatus/one", Token));
        Assert.Equal("80", error.RetryAfter);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Profile_patch_uses_new_device_and_oobe_policy_and_does_not_retry()
    {
        var calls = 0;
        using var adapter = Create(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), writes: "true",
            inspect: request =>
            {
                calls++;
                Assert.Equal(HttpMethod.Patch, request.Method);
                Assert.Equal("/v1/customers/customer/DevicePolicyUpdates", request.RequestUri!.AbsolutePath);
                using var reader = new StreamReader(request.Content!.ReadAsStream(Token));
                Assert.Equal("""{"Devices":[{"Id":"new","Policies":[{"Key":"o_o_b_e","Value":"profile"}]}],"Attributes":{"ObjectType":"DevicePolicyUpdateRequest"}}""", reader.ReadToEnd());
            });
        await adapter.AssignDeviceProfileAsync("customer", "new", "profile", Token);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_timeout_does_not_replay_any_write()
    {
        var calls = 0;
        using var adapter = Create(() => { calls++; throw new TaskCanceledException(); }, writes: "true");
        foreach (var write in Writes(adapter)) await Assert.ThrowsAnyAsync<OperationCanceledException>(write);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("throttled", "245")]
    [InlineData("unreadable", null)]
    [InlineData("timeout", null)]
    [InlineData("refused", null)]
    public async Task Token_failure_before_a_write_is_distinct_from_an_ambiguous_dispatch(string failure, string? retryAfter)
    {
        var calls = 0;
        using var adapter = Create(() => { calls++; return Json("{}"); }, writes: "true", tokenResponse: () => failure switch
        {
            "throttled" => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(245)) } },
            "unreadable" => Json("""{"access_token":"synthetic-token"}"""),
            "timeout" => throw new TaskCanceledException(),
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        });
        foreach (var write in Writes(adapter))
        {
            var error = await Assert.ThrowsAsync<PartnerCenterAuthorizationException>(write);
            Assert.Equal(retryAfter, error.RetryAfter);
            Assert.Null(error.ProviderErrorRaw);
            Assert.DoesNotContain("synthetic-token", error.ToString());
        }
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Policy_absence_and_malformed_assignments_are_distinct_from_unassigned()
    {
        using var adapter = Create(() => Json("""
            {"items":[{"id":"a"},{"id":"b","policies":[{"key":"o_o_b_e","value":42}]},
              {"id":"c","policies":[]},{"id":"d","policies":[{"key":"o_o_b_e","value":"profile"}]}]}
            """));
        var result = await adapter.GetBatchDevicesAsync("customer", "group", Token);
        Assert.Equal([false, false, true, true], result.Select(d => d.ProfileReadable));
        Assert.Equal("profile", result.Last().ProfileId);
    }

    private static Func<Task<PartnerCenterWriteResult>>[] Writes(PartnerCenterAdapter adapter) =>
    [
        () => adapter.CreateDeviceBatchAsync("customer", "group", [], Token),
        () => adapter.UploadDevicesToExistingBatchAsync("customer", "group", [], Token),
        () => adapter.AssignDeviceProfileAsync("customer", "device", "profile", Token),
        () => adapter.DeleteDeviceAsync("customer", "group", "device", Token)
    ];

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static PartnerCenterAdapter Create(Func<HttpResponseMessage> answer, string signIn = """{"access_token":"synthetic-token","expires_in":3600}""", string? writes = null,
        Action<HttpRequestMessage>? inspect = null, Func<HttpResponseMessage>? tokenResponse = null)
    {
        HttpResponseMessage Respond(HttpRequestMessage request)
        {
            inspect?.Invoke(request);
            return answer();
        }
        return CreateWithHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? tokenResponse?.Invoke() ?? Json(signIn) : Respond(request), writes);
    }

    internal static PartnerCenterAdapter CreateWithHandler(Func<HttpRequestMessage, HttpResponseMessage> answer, string? writes = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PartnerCenter:TenantId"] = "00000000-0000-0000-0000-000000000001",
            ["PartnerCenter:ClientId"] = "00000000-0000-0000-0000-000000000002",
            [DeviceProviderWrites.SettingName] = writes
        }).Build();
        var handler = new Handler(answer);
        return new PartnerCenterAdapter(new ClientFactory(handler), configuration, NullLogger<PartnerCenterAdapter>.Instance, new Secrets(), new PartnerCenterTokenCache());
    }

    private sealed class Secrets : IRuntimeClientSecrets
    {
        public CurrentClientSecret GetCurrent(string key) => new("synthetic-secret", Guid.Empty, "00000000-0000-0000-0000-000000000002");
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}

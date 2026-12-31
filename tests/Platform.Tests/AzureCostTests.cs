using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Routes;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class AzureCostTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Sync = "/api/v1/admin/billing/azure-costs/sync";
    private const string Root = "https://graph.microsoft.com/v1.0/reports/partners/billing/";
    private readonly Guid partner = Guid.NewGuid();

    private static string Row(string tenant, int month, string amount, int day = 1) => JsonSerializer.Serialize(new
    {
        CustomerId = tenant, EntitlementId = $"00000000-0000-0000-0000-{day:D12}",
        ChargeStartDate = $"{month}/1/2026T00:00:00.000Z", UsageDate = $"2026-{month:D2}-{day:D2}",
        BillingCurrency = "EUR", BillingPreTaxTotal = amount, SkuName = $"Service {day}", MeterCategory = (string?)null
    }) + "\n";

    private static byte[] Zip(string rows)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionMode.Compress)) gzip.Write(Encoding.UTF8.GetBytes(rows));
        return stream.ToArray();
    }

    private sealed class Fake(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler, IRuntimeClientSecrets
    {
        public CurrentClientSecret GetCurrent(string key) => new("secret-marker", Guid.Empty, "00000000-0000-0000-0000-000000000002");
        internal Action? SignedIn { get; init; }
        internal Func<Task<HttpResponseMessage>>? SignIn { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host != "login.microsoftonline.com") return send(request);
            SignedIn?.Invoke();
            if (SignIn != null) return SignIn();
            return Task.FromResult(Json(new { access_token = "token-marker", expires_in = 3600 }));
        }
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    private static HttpResponseMessage Accepted(string id) => new(HttpStatusCode.Accepted)
        { Headers = { Location = new Uri(Root + "operations/" + id) } };
    private JsonElement Manifest(string host = "store.blob.core.windows.net", string name = "a.gz", Guid? tenant = null) =>
        JsonSerializer.SerializeToElement(new
        {
            dataFormat = "compressedJSON", partnerTenantId = tenant ?? partner, rootDirectory = $"https://{host}/usage",
            sasToken = "?sig=sas-marker", blobCount = 2, blobs = new[] { new { name }, new { name = "b.gz" } }
        });

    private AzureBillingClient Client(HttpClient http, Fake fake, PartnerCenterTokenCache cache, TimeSpan? timeout = null,
        long file = 96 << 20, long all = 512 << 20,
        ManualClock? clock = null) =>
        new(http, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["PartnerCenter:TenantId"] = partner.ToString(), ["PartnerCenter:ClientId"] = Guid.NewGuid().ToString() }).Build(), fake, cache)
        {
            BodyTimeout = timeout ?? TimeSpan.FromMinutes(1), MaxFile = file, MaxTotal = all,
            Clock = (TimeProvider?)clock ?? TimeProvider.System
        };

    private Task Run(Fake fake, TimeSpan pause = default, ManualClock? clock = null) => host.UseDatabaseAsync(async db =>
    {
        using var http = new HttpClient(fake, false);
        using var cache = new PartnerCenterTokenCache();
        using var logging = LoggerFactory.Create(x => x.AddProvider(new QueueLoggerProvider(host.Logs)));
        var logger = logging.CreateLogger<AzureCostJob>();
        await new AzureCostJob(db, Client(http, fake, cache, clock: clock), new AuditService(db), logger, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["STYRIMP_VERSION"] = "0.4.20" }).Build()) { MinimumDelay = pause }.RunAsync(Token);
        return true;
    });

    private async Task<HttpClient> Start()
    {
        var admin = await host.AddPartnerAsync();
        foreach (var enabled in new[] { false, true })
            (await admin.PutAsJsonAsync(Sync, new { enabled }, Token)).EnsureSuccessStatusCode();
        await Due();
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.FailureCount, 0).SetProperty(x => x.Problem, (string?)null));
            return await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.FailureCount, 0)
                .SetProperty(x => x.LastAttemptAt, (DateTimeOffset?)null)
                .SetProperty(x => x.Problem, (string?)null).SetProperty(x => x.UserErrorReason, (string?)null));
        });
        return admin;
    }

    private Task Due() => host.UseDatabaseAsync(async db =>
    {
        await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.PollAt, (DateTimeOffset?)null)
            .SetProperty(x => x.RetryAt, (DateTimeOffset?)null));
        return await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
    });

    private sealed class Schedule : Hangfire.IRecurringJobManager
    {
        internal readonly Dictionary<string, (Type Type, string Cron)> Jobs = [];
        public void AddOrUpdate(string recurringJobId, Hangfire.Common.Job job, string cronExpression, Hangfire.RecurringJobOptions options) =>
            Jobs.Add(recurringJobId, (job.Type, cronExpression));
        public void Trigger(string recurringJobId) => throw new InvalidOperationException();
        public void RemoveIfExists(string recurringJobId) => throw new InvalidOperationException();
    }

    [Fact]
    public void Both_workers_check_every_minute()
    {
        var schedule = new Schedule();
        BillingSchedule.Register(schedule);
        Assert.Equal((typeof(AzureCostJob), "* * * * *"), schedule.Jobs["azure-cost-sync"]);
        Assert.Equal((typeof(PartnerInvoiceJob), "* * * * *"), schedule.Jobs["partner-invoice-sync"]);
    }

    private sealed class Queue(Func<bool> committed) : Hangfire.IBackgroundJobClient
    {
        internal int Calls;
        public string Create(Hangfire.Common.Job job, Hangfire.States.IState state)
        {
            Assert.Equal(typeof(AzureCostJob), job.Type);
            Assert.Equal(nameof(AzureCostJob.RunAsync), job.Method.Name);
            Assert.True(committed());
            Interlocked.Increment(ref Calls);
            return "test";
        }

        public bool ChangeState(string jobId, Hangfire.States.IState state, string expectedState) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task Enabling_queues_once_after_commit_and_an_immediate_click_reuses_the_request()
    {
        using var original = await host.AddPartnerAsync();
        (await original.PutAsJsonAsync(Sync, new { enabled = false }, Token)).EnsureSuccessStatusCode();
        await Due();
        await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.LastAttemptAt, (DateTimeOffset?)null)));
        var queue = new Queue(() =>
        {
            using var scope = host.Factory.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Set<AzureCostSync>()
                .Any(x => x.Enabled && x.RequestedAt != null && x.NextAttemptAt == x.RequestedAt);
        });
        await using var api = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<Hangfire.IBackgroundJobClient>(queue)));
        // Change only the route setting after startup. No Hangfire server or external storage.
        api.Services.GetRequiredService<IConfiguration>()["Hangfire:ServerEnabled"] = "true";
        using var admin = api.CreateClient();
        admin.DefaultRequestHeaders.Authorization = original.DefaultRequestHeaders.Authorization;
        var enabled = new { enabled = true };
        foreach (var response in await Task.WhenAll(admin.PutAsJsonAsync(Sync, enabled, Token), admin.PutAsJsonAsync(Sync, enabled, Token)))
            response.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync(Sync + "/run", null, Token)).StatusCode);
        Assert.Equal(1, queue.Calls);
        var status = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal("waiting", status.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("earliestCheckAt").ValueKind);
        Assert.All(status.GetProperty("periods").EnumerateArray(), period => Assert.Equal("waiting", period.GetProperty("state").GetString()));
        var posts = 0;
        using var fake = new Fake(_ =>
        {
            posts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        await Run(fake);
        for (var i = 0; i < 3; i++)
        {
            (await admin.PutAsJsonAsync(Sync, new { enabled = false }, Token)).EnsureSuccessStatusCode();
            (await admin.PutAsJsonAsync(Sync, enabled, Token)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsync(Sync + "/run", null, Token)).StatusCode);
            await Run(fake);
        }
        var scheduled = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal(scheduled.GetProperty("lastAttemptAt").GetDateTimeOffset().AddMinutes(1),
            scheduled.GetProperty("earliestCheckAt").GetDateTimeOffset());
        Assert.Equal(1, queue.Calls);
        Assert.Equal(2, posts);
        await Due();
        await Run(fake);
        Assert.Equal(4, posts);
        (await admin.PutAsJsonAsync(Sync, new { enabled = false }, Token)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Pending_invoice_releases_usage_on_next_tick_and_idle_ticks_do_no_work()
    {
        using var admin = await Start();
        var now = DateTimeOffset.UtcNow;
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Enabled, true).SetProperty(x => x.StartedAt, now)
            .SetProperty(x => x.OperationId, "invoice-marker").SetProperty(x => x.NextAttemptAt, now.AddMinutes(1))));
        var calls = 0;
        using var fake = new Fake(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        try
        {
            await Run(fake);
            Assert.Equal(0, calls);
            var waiting = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
            Assert.True(waiting.GetProperty("waitingForInvoices").GetBoolean());
            Assert.DoesNotContain("invoice-marker", waiting.GetRawText());
            Assert.Null(await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().Select(x => x.LastAttemptAt).SingleAsync()));
        }
        finally
        {
            await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Enabled, false).SetProperty(x => x.OperationId, (string?)null)
                .SetProperty(x => x.StartedAt, (DateTimeOffset?)null)));
        }
        // No rescheduling the usage row. The next tick must pick up the original due time.
        await Run(fake);
        Assert.Equal(2, calls);
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync());
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s
            .SetProperty(x => x.LastMaintenance, DateOnly.FromDateTime(DateTime.UtcNow))));
        var logs = host.Logs.Count;
        await Run(fake);
        await host.UseDatabaseAsync(async db =>
        {
            await new PartnerInvoiceJob(db, null!, null!, null!, new AuditService(db), NullLogger<PartnerInvoiceJob>.Instance).RunAsync(Token);
            return true;
        });
        Assert.Equal(logs, host.Logs.Count);
        Assert.Equal(2, calls);
        Assert.Equal(events, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync()));
    }

    [Fact]
    public async Task Wait_past_budget_resumes_each_operation_on_first_eligible_minute_without_reposting()
    {
        using var admin = await Start();
        var posts = 0;
        var polls = 0;
        using var fake = new Fake(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                polls++;
                return Task.FromResult(Json(new { code = "5000" }));
            }
            var response = Accepted("operation-marker-" + ++posts);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(125));
            return Task.FromResult(response);
        });
        await Run(fake);
        var saved = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.DoesNotContain("operation-marker", saved.GetRawText());
        Assert.All(saved.GetProperty("periods").EnumerateArray(), p =>
        {
            Assert.Equal("preparing", p.GetProperty("state").GetString());
            Assert.True(p.GetProperty("startedAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
        });
        Assert.Equal((2, 0), (posts, polls));
        // Shift the persisted provider waits instead of sleeping through three worker ticks.
        foreach (var seconds in new[] { 65, 5, -55 })
        {
            var at = DateTimeOffset.UtcNow.AddSeconds(seconds);
            await host.UseDatabaseAsync(async db =>
            {
                await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.PollAt, at));
                return await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, at));
            });
            await Run(fake);
            Assert.Equal((2, seconds > 0 ? 0 : 2), (posts, polls));
        }
        Assert.DoesNotContain(host.Logs, x => x.Contains("operation-marker"));
    }

    [Fact]
    public async Task Two_parts_resume_after_restart_without_double_counting_or_cross_customer_prices()
    {
        var admin = await Start();
        var own = await host.AddCustomerAsync("Customer.BillingReader", c => { c.AllowedModules = ["azure-costs"]; c.BillingMarkupPercent = 10; });
        var other = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["azure-costs"]);
        var tenant = own.Customer.TenantId;
        var unknown = Guid.NewGuid().ToString();
        var started = 0;
        var current = false;
        var leaked = false;
        using var fake = new Fake(async request =>
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Post)
            {
                started++;
                var period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString();
                var result = Accepted(period!);
                if (started == 1) result.Headers.RetryAfter = new(TimeSpan.FromMinutes(8));
                return result;
            }
            if (uri.Host == "graph.microsoft.com")
            {
                if (uri.AbsolutePath.Contains("/manifests/")) return Json(Manifest(name: uri.Segments.Last() + ".gz"));
                return Json(new Dictionary<string, string> { ["status"] = "succeeded",
                    ["resourceLocation" + AzureBillingClient.NavigationLink] = Root + "manifests/" + uri.Segments.Last() });
            }
            leaked |= request.Headers.Authorization != null;
            var rows = uri.Segments.Last() switch
            {
                "current.gz" => Row(tenant, 2, "1.00500000000000000001") + Row(tenant, 2, "-1") +
                    Row(other.Customer.TenantId, 2, "500") + Row(unknown, 2, "300") + Row(unknown, 2, "200"),
                "last.gz" => Row(tenant, 1, "10") + Row(tenant, 1, "0E-20") + Row(tenant, 1, "100", 3) + Row(tenant, 1, "50", 31),
                _ => ""
            };
            if (uri.Segments.Last() == "current.gz") current = true;
            if (uri.Segments.Last() == "last.gz") current = false;
            if (rows == "") rows = current ? Row(tenant, 2, ".005", 2) : Row(tenant, 1, "0");
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip(rows)) };
        });
        await Run(fake);
        Assert.Equal("running", (await admin.GetFromJsonAsync<JsonElement>(Sync, Token)).GetProperty("state").GetString());
        await Due();
        await Run(fake);
        Assert.Equal(2, started);
        await Due();
        await Run(fake);
        Assert.False(leaked);
        Assert.Equal(4, started);
        var snapshot = await host.UseDatabaseAsync(db => db.AzureCostSnapshots.SingleAsync(x => x.Month == new DateOnly(2026, 2, 1)));
        Assert.Equal(1, snapshot.UnmatchedCustomers);
        Assert.Equal(3, await host.UseDatabaseAsync(db => db.AzureCosts.CountAsync(x => x.SnapshotId == snapshot.Id)));
        var path = $"/customers/{own.Customer.Id}/azure/costs";
        using var response = await own.Client.GetAsync("/api/v1" + path, Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.DoesNotMatch("(?i)cost|markup|margin|fileName|private.csv", body);
        var data = JsonDocument.Parse(body).RootElement;
        Assert.Equal(11, data.GetProperty("previousTotal").GetDecimal());
        Assert.Equal(.01m, data.GetProperty("total").GetDecimal());
        foreach (var key in new[] { "days", "subscriptions", "services" })
            Assert.Equal(.01m, data.GetProperty(key).EnumerateArray().Sum(x => x.GetProperty("total").GetDecimal()));
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync("/api/v1" + path, Token)).StatusCode);
        var partner = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin" + path, Token);
        Assert.Equal(.01m, partner.GetProperty("cost").GetDecimal());
        Assert.Equal(10, partner.GetProperty("markupPercent").GetDecimal());
        const string filter = "?subscriptionId=00000000-0000-0000-0000-000000000002";
        var filtered = await own.Client.GetFromJsonAsync<JsonElement>("/api/v1" + path + filter, Token);
        Assert.Equal(0m, filtered.GetProperty("previousTotal").GetDecimal());
        Assert.Equal(2, filtered.GetProperty("subscriptions").GetArrayLength());
        foreach (var key in new[] { "days", "services", "subscriptions" })
        {
            var line = Assert.Single(filtered.GetProperty(key).EnumerateArray(), x => key != "subscriptions" ||
                x.GetProperty("id").GetGuid() == filtered.GetProperty("subscriptionId").GetGuid());
            Assert.Equal(.01m, line.GetProperty("total").GetDecimal());
        }
        var scoped = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin" + path + filter, Token);
        Assert.Equal(.01m, scoped.GetProperty("cost").GetDecimal());
        Assert.Single(scoped.GetProperty("days").EnumerateArray());
        var otherPath = $"/customers/{other.Customer.Id}/azure/costs";
        foreach (var (client, prefix) in new[] { (other.Client, "/api/v1"), (admin, "/api/v1/admin") })
        {
            var foreign = await client.GetAsync(prefix + otherPath + filter, Token);
            var missing = await client.GetAsync(prefix + otherPath + "?subscriptionId=" + Guid.NewGuid(), Token);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            Assert.Equal(await missing.Content.ReadAsStringAsync(Token), await foreign.Content.ReadAsStringAsync(Token));
        }
        var unpriced = await other.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{other.Customer.Id}/azure/costs", Token);
        Assert.Equal(JsonValueKind.Null, unpriced.GetProperty("total").ValueKind);
    }

    [Theory]
    [InlineData("Customer.Viewer", "azure-costs")]
    [InlineData("Customer.BillingReader", "azure,costs")]
    [InlineData("Customer.Admin", "azure")]
    [InlineData("Customer.Admin", "costs")]
    public async Task Azure_billing_requires_its_own_switch_and_billing_right(string role, string modules)
    {
        var own = await host.AddCustomerAsync(role, c => c.AllowedModules = modules.Split(','));
        Assert.Equal(HttpStatusCode.Forbidden, (await own.Client.GetAsync($"/api/v1/customers/{own.Customer.Id}/azure/costs", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await own.Client.GetAsync(Sync, Token)).StatusCode);
    }

    [Theory]
    [InlineData(401, "permission")]
    [InlineData(403, "permission")]
    [InlineData(400, "rejected")]
    [InlineData(410, "expired")]
    [InlineData(429, "temporary")]
    [InlineData(503, "temporary")]
    public async Task Failures_are_sanitized_and_preserve_retry_after(int status, string code)
    {
        using var fake = new Fake(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Headers = { RetryAfter = new(TimeSpan.FromHours(5)) }, Content = new StringContent("provider-marker") }));
        using var http = new HttpClient(fake);
        using var cache = new PartnerCenterTokenCache();
        var error = await Assert.ThrowsAsync<SyncProblem>(() => Client(http, fake, cache).Step("current", "EUR", null, Token));
        Assert.Equal(code, error.Code);
        Assert.Equal(TimeSpan.FromHours(5), error.Retry);
        Assert.DoesNotContain("marker", error.ToString());
    }

    private sealed class Stalled : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.Delay(Timeout.Infinite);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token) => Task.Delay(Timeout.Infinite, token);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task Stalled_body_ends()
    {
        using var fake = new Fake(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new Stalled() }));
        using var http = new HttpClient(fake);
        using var cache = new PartnerCenterTokenCache();
        var client = Client(http, fake, cache, TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.Step("current", "EUR", "test", Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
    }

    // Moves the clock on while a file arrives and ignores the token, like bytes that were already on the way.
    private sealed class Arriving(byte[] body, Action<bool> read) : MemoryStream(body)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var count = Read(buffer.Span);
            read(count == 0);
            return ValueTask.FromResult(count);
        }
    }

    private static HttpResponseMessage File(Stream body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.Content.Headers.ContentLength = body.Length;
        return response;
    }

    private byte[] Usage() => Zip(Row(Guid.NewGuid().ToString(), 2, "1"));

    private async Task<(Exception? Error, int Files)> Fetch(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        ManualClock clock, CancellationToken token, JsonElement? manifest = null, Func<Task>? check = null)
    {
        using var handler = new Transport(send);
        using var fake = new Fake(_ => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        using var cache = new PartnerCenterTokenCache();
        var parts = new List<FileStream>();
        try
        {
            var client = Client(http, fake, cache, clock: clock);
            if (check != null) client.CheckEnabled = check;
            var error = await Record.ExceptionAsync(() => client.Download(manifest ?? Manifest(), parts, token));
            return (error, parts.Count);
        }
        finally { foreach (var part in parts) await part.DisposeAsync(); }
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private static void Ends(Exception? error, string reason)
    {
        var problem = Assert.IsType<SyncProblem>(error);
        Assert.Equal("temporary", problem.Code);
        Assert.Equal(reason, problem.Reason);
    }

    [Fact]
    public async Task The_file_limit_counts_the_wait_for_the_headers()
    {
        var clock = new ManualClock();
        var (error, _) = await Fetch(async (_, token) =>
        {
            clock.Advance(TimeSpan.FromMinutes(3));
            // Asked before waiting, because the 100 seconds of HttpClient would end the wait as well.
            Assert.True(token.IsCancellationRequested);
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }, clock, Token);
        Ends(error, "download-interrupted");
    }

    [Theory]
    // The limit passes before the end of the file is seen, or while its last bytes arrive.
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_late_answer_is_not_a_success(bool atEnd)
    {
        var clock = new ManualClock();
        var body = Usage();
        var (error, _) = await Fetch((request, _) => Task.FromResult(File(new Arriving(body, end =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/b.gz") && end == atEnd) clock.Advance(TimeSpan.FromMinutes(3));
        }))), clock, Token);
        Ends(error, "download-interrupted");
    }

    private JsonElement Parts(int count) => JsonSerializer.SerializeToElement(new
    {
        dataFormat = "compressedJSON", partnerTenantId = partner, rootDirectory = "https://store.blob.core.windows.net/usage",
        sasToken = "?sig=sas-marker", blobCount = count, blobs = Enumerable.Range(1, count).Select(i => new { name = $"{i}.gz" })
    });

    [Fact]
    public async Task The_shared_limit_counts_all_files_together()
    {
        var clock = new ManualClock();
        var body = Usage();
        var requested = 0;
        // Each file stays within its own three minutes. Only together do they pass 15 minutes, at the sixth.
        var (error, files) = await Fetch((_, _) =>
        {
            requested++;
            clock.Advance(TimeSpan.FromSeconds(155));
            return Task.FromResult(File(new MemoryStream(body)));
        }, clock, Token, Parts(6));
        Ends(error, "download-too-slow");
        Assert.Equal(6, requested);
        Assert.Equal(5, files);
    }

    [Fact]
    public async Task A_limit_passing_before_a_request_sends_none()
    {
        var clock = new ManualClock();
        var body = Usage();
        var (requested, checks) = (0, 0);
        var (error, _) = await Fetch((_, _) =>
        {
            requested++;
            return Task.FromResult(File(new MemoryStream(body)));
        }, clock, Token, check: () =>
        {
            if (++checks == 2) clock.Advance(TimeSpan.FromMinutes(15));
            return Task.CompletedTask;
        });
        Ends(error, "download-too-slow");
        Assert.Equal(1, requested);
    }

    [Theory]
    [InlineData(403, "expired", "download-refused")]
    [InlineData(410, "expired", "download-refused")]
    [InlineData(429, "temporary", "download-interrupted")]
    public async Task A_late_refusal_keeps_its_reason_and_waiting_time(int status, string code, string reason)
    {
        var clock = new ManualClock();
        var (error, _) = await Fetch((_, _) =>
        {
            clock.Advance(TimeSpan.FromMinutes(3));
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(8)) } });
        }, clock, Token);
        var problem = Assert.IsType<SyncProblem>(error);
        Assert.Equal((code, reason, TimeSpan.FromMinutes(8)), (problem.Code, problem.Reason, problem.Retry!.Value));
    }

    [Fact]
    public async Task A_caller_who_cancels_as_a_refusal_arrives_gets_a_cancellation()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var (error, _) = await Fetch((_, _) =>
        {
            caller.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }, new ManualClock(), caller.Token);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_who_cancels_gets_a_cancellation(bool atEnd)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var body = Usage();
        var (error, _) = await Fetch((request, _) => Task.FromResult(File(new Arriving(body, end =>
        {
            if (end == atEnd) caller.Cancel();
        }))), new ManualClock(), caller.Token);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    [Fact]
    public async Task A_slow_export_is_stored_for_a_retry_of_the_same_export()
    {
        await Start();
        var clock = new ManualClock();
        using var fake = new Fake(request =>
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Post) return Task.FromResult(Accepted("test"));
            if (uri.Host == "graph.microsoft.com")
                return Task.FromResult(Json(new { status = "succeeded", resourceLocation = Manifest() }));
            clock.Advance(TimeSpan.FromMinutes(15));
            return Task.FromResult(File(new MemoryStream(Usage())));
        });
        await Run(fake);
        await Due();
        var before = await host.UseDatabaseAsync(db => db.AzureCostSnapshots.CountAsync());
        // The first run stored both periods. Its downloads moved the old clock on.
        clock = new ManualClock();
        await Run(fake, clock: clock);
        var operations = await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().OrderBy(x => x.Period).ToArrayAsync());
        var op = operations.Single(x => x.Period == "current");
        Assert.Equal("test", op.OperationId);
        Assert.NotNull(op.StartedAt);
        Assert.StartsWith("temporary:download-too-slow@", op.Problem);
        Assert.True(op.RetryAt > DateTimeOffset.UtcNow.AddMinutes(4));
        Assert.False(op.Completed);
        // The slow download used up the run, so the other period waits for the next check.
        var other = operations.Single(x => x.Period == "last");
        Assert.False(other.Completed);
        Assert.Null(other.Problem);
        Assert.Equal(before, await host.UseDatabaseAsync(db => db.AzureCostSnapshots.CountAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_period_starts_only_while_the_run_has_time(bool slow)
    {
        await Start();
        var clock = new ManualClock();
        var posts = new List<string>();
        var downloads = new List<string>();
        var tenant = Guid.NewGuid().ToString();
        using var fake = new Fake(async request =>
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Post)
            {
                var period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString()!;
                posts.Add(period);
                return Accepted(period);
            }
            if (uri.Host == "graph.microsoft.com")
                return Json(new { status = "succeeded", resourceLocation = new {
                    dataFormat = "compressedJSON", partnerTenantId = partner, rootDirectory = "https://store.blob.core.windows.net/usage",
                    sasToken = "?sig=sas-marker", blobCount = 1, blobs = new[] { new { name = uri.Segments.Last() + ".gz" } } } });
            downloads.Add(uri.Segments.Last());
            if (slow && uri.Segments.Last() == "current.gz") clock.Advance(TimeSpan.FromMinutes(2));
            return File(new MemoryStream(Zip(Row(tenant, uri.Segments.Last() == "last.gz" ? 1 : 2, "1"))));
        });
        await Run(fake, clock: clock);
        Task<AzureCostOperation[]> Operations() => host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().OrderBy(x => x.Period).ToArrayAsync());
        if (slow)
        {
            Assert.Equal(["current"], posts);
            var operations = await Operations();
            Assert.True(operations.Single(x => x.Period == "current").Completed);
            Assert.False(operations.Single(x => x.Period == "last").Completed);
            // Due at the next check, without any help.
            Assert.True(await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().AnyAsync(x => x.NextAttemptAt <= DateTimeOffset.UtcNow)));
            await Run(fake);
        }
        Assert.Equal(["current", "last"], posts);
        // Also after the second run the finished period was fetched once only.
        Assert.Equal(["current.gz", "last.gz"], downloads);
    }

    [Fact]
    public async Task Slow_answers_for_one_period_never_keep_the_other_from_its_turn()
    {
        await Start();
        var turns = new List<string>();
        var clock = new ManualClock();
        using var fake = new Fake(async request =>
        {
            var period = request.Method == HttpMethod.Post
                ? (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString()!
                : request.RequestUri!.Segments.Last();
            turns.Add(period);
            // Each answer uses up the time of its run and asks to wait longer than the run may last.
            clock.Advance(TimeSpan.FromSeconds(125));
            var answer = request.Method == HttpMethod.Post ? Accepted(period) : Json(new { status = "running" });
            answer.Headers.RetryAfter = new(TimeSpan.FromMinutes(3));
            return answer;
        });
        for (var run = 0; run < 6; run++)
        {
            clock = new ManualClock();
            await Run(fake, clock: clock);
            // Let the waiting times pass without sleeping. Their order stays.
            await host.UseDatabaseAsync(async db =>
            {
                await db.Set<AzureCostOperation>().Where(x => x.PollAt != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.PollAt, x => x.PollAt!.Value.AddMinutes(-5)));
                return await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
            });
        }
        Assert.Equal(["current", "last", "current", "last", "current", "last"], turns);
    }

    [Fact]
    public async Task Refused_local_access_is_a_storage_failure_without_a_path()
    {
        await Start();
        using var fake = new Fake(_ => throw new UnauthorizedAccessException("Access to the path '/private-marker/part' is denied."));
        await Run(fake);
        var operations = await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().ToArrayAsync());
        Assert.All(operations, op => Assert.StartsWith("storing:@", op.Problem));
        var status = await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().SingleAsync());
        Assert.Equal("storing", status.Problem);
        Assert.DoesNotContain("private-marker", status.UserErrorReason);
        Assert.DoesNotContain(host.Logs, x => x.ToString()!.Contains("private-marker"));
    }

    [Fact]
    public async Task A_throttled_file_keeps_the_waiting_time()
    {
        using var fake = new Fake(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Headers = { RetryAfter = new(TimeSpan.FromMinutes(20)) } }));
        using var http = new HttpClient(fake);
        using var cache = new PartnerCenterTokenCache();
        var error = await Assert.ThrowsAsync<SyncProblem>(() => Client(http, fake, cache).Download(Manifest(), [], Token));
        Assert.Equal(TimeSpan.FromMinutes(20), error.Retry);
    }

    [Fact]
    public async Task Waiting_time_holds_back_only_its_period_and_survives_the_switch()
    {
        var admin = await Start();
        var exports = 0;
        using var fake = new Fake(async request =>
        {
            exports++;
            var last = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString() == "last";
            var response = last ? Accepted("test") : new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(last ? TimeSpan.FromMinutes(3) : TimeSpan.FromHours(8));
            return response;
        });
        await Run(fake);
        var next = await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().Select(x => x.NextAttemptAt).SingleAsync());
        Assert.True(next < DateTimeOffset.UtcNow.AddMinutes(4));
        foreach (var enabled in new[] { false, true })
            (await admin.PutAsJsonAsync(Sync, new { enabled }, Token)).EnsureSuccessStatusCode();
        await Run(fake);
        Assert.Equal(2, exports);
    }

    [Fact]
    public async Task Refused_period_waits_for_the_day_while_an_outage_retries_soon()
    {
        var admin = await Start();
        var requests = new List<string>();
        using var fake = new Fake(async request =>
        {
            var period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString()!;
            requests.Add(period);
            return new(period == "current" ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable);
        });
        Task<int> Set(DateTimeOffset? last) => host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().Where(x => x.Period == "last")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RetryAt, last)));
        await Run(fake);
        var next = await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().Select(x => x.NextAttemptAt).SingleAsync());
        Assert.True(next < DateTimeOffset.UtcNow.AddMinutes(6));
        await Set(null);
        await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
        await Run(fake);
        Assert.Equal(["current", "last", "last"], requests);
        Assert.Equal("permission", (await admin.GetFromJsonAsync<JsonElement>(Sync, Token)).GetProperty("problem").GetString());
    }

    [Fact]
    public async Task Zero_waiting_time_does_not_poll_in_a_loop()
    {
        await Start();
        var polls = 0;
        using var fake = new Fake(request =>
        {
            if (request.Method == HttpMethod.Get) polls++;
            var response = request.Method == HttpMethod.Get ? Json(new { status = "running" }) : Accepted("test");
            response.Headers.RetryAfter = new(TimeSpan.Zero);
            return Task.FromResult(response);
        });
        await Run(fake, TimeSpan.FromMinutes(3));
        Assert.Equal(0, polls);
        Assert.True(await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().AllAsync(x => x.PollAt > DateTimeOffset.UtcNow.AddMinutes(2))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Throttled_sign_in_holds_back_both_periods(bool switched)
    {
        var admin = await Start();
        var tokens = 0;
        using var fake = new Fake(_ => throw new InvalidOperationException())
        {
            SignedIn = () => tokens++,
            SignIn = async () =>
            {
                if (switched)
                {
                    foreach (var enabled in new[] { false, true })
                        (await admin.PutAsJsonAsync(Sync, new { enabled }, Token)).EnsureSuccessStatusCode();
                }
                return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromHours(5)) } };
            }
        };
        await Run(fake);
        await Run(fake);
        Assert.Equal(1, tokens);
        Assert.True(await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().AllAsync(x => x.PollAt > DateTimeOffset.UtcNow.AddHours(4))));
    }

    [Fact]
    public void Run_across_the_daily_start_does_not_skip_it()
    {
        var day = new DateTimeOffset(2026, 3, 5, 3, 0, 0, TimeSpan.Zero);
        AzureCostOperation[] waiting = [new() { Period = "current", PollAt = day.AddHours(2) }];
        Assert.Equal(day, AzureCostJob.NextAttempt(waiting, day.AddMinutes(-1), day.AddMinutes(1)));
        Assert.Equal(day.AddHours(2), AzureCostJob.NextAttempt(waiting, day, day.AddMinutes(1)));
        Assert.Equal(day.AddDays(1), AzureCostJob.NextAttempt([], day, day.AddMinutes(1)));
    }

    [Fact]
    public async Task Accepted_export_from_before_a_switch_waits_and_is_shown_as_queued()
    {
        var admin = await Start();
        using var fake = new Fake(async _ =>
        {
            foreach (var enabled in new[] { false, true })
                (await admin.PutAsJsonAsync(Sync, new { enabled }, Token)).EnsureSuccessStatusCode();
            var response = Accepted("test");
            response.Headers.RetryAfter = new(TimeSpan.FromHours(2));
            return response;
        });
        await Run(fake);
        var op = await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().AsNoTracking().SingleAsync(x => x.Period == "current"));
        Assert.Null(op.OperationId);
        Assert.True(op.PollAt > DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal("waiting", (await admin.GetFromJsonAsync<JsonElement>(Sync, Token)).GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task Answer_from_before_a_switch_leaves_only_the_waiting_time(int hours)
    {
        var admin = await Start();
        using var fake = new Fake(async _ =>
        {
            foreach (var enabled in new[] { false, true })
                (await admin.PutAsJsonAsync(Sync, new { enabled }, Token)).EnsureSuccessStatusCode();
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (hours > 0) response.Headers.RetryAfter = new(TimeSpan.FromHours(hours));
            return response;
        });
        await Run(fake);
        var op = await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().AsNoTracking().SingleAsync(x => x.Period == "current"));
        Assert.Null(op.RetryAt);
        Assert.Null(op.Problem);
        Assert.Equal(hours > 0, op.PollAt > DateTimeOffset.UtcNow.AddHours(4));
    }

    [Fact]
    public async Task Accepted_retry_shows_preparing_and_a_later_failure_uses_the_second_backoff()
    {
        using var admin = await Start();
        var posts = 0;
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.ServiceUnavailable);
            var period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString();
            if (period == "last") return new(HttpStatusCode.NotFound);
            return ++posts == 1 ? new(HttpStatusCode.ServiceUnavailable) : Accepted("retry");
        });
        async Task<AzureCostOperation> Current() => await host.UseDatabaseAsync(db =>
            db.Set<AzureCostOperation>().SingleAsync(x => x.Period == "current", Token));
        await Run(fake);
        Assert.Equal(1, (await Current()).FailureCount);
        var past = DateTimeOffset.UtcNow.AddSeconds(-1);
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<AzureCostOperation>().Where(x => x.Period == "current")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RetryAt, past), Token);
            return await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, past), Token);
        });
        await Run(fake, TimeSpan.FromMinutes(3));
        var retry = await Current();
        Assert.Null(retry.RetryAt);
        Assert.Equal(1, retry.FailureCount);
        var status = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal("running", status.GetProperty("state").GetString());
        Assert.Equal("preparing", status.GetProperty("periods")[0].GetProperty("state").GetString());
        Assert.Equal(1, Assert.Single(status.GetProperty("failedPeriods").EnumerateArray()).GetProperty("failureCount").GetInt32());
        await Due();
        var before = DateTimeOffset.UtcNow;
        await Run(fake);
        var failed = await Current();
        Assert.Equal(2, failed.FailureCount);
        Assert.InRange(failed.RetryAt!.Value, before.AddMinutes(10).AddSeconds(-1), DateTimeOffset.UtcNow.AddMinutes(10));
    }

    [Fact]
    public async Task The_first_reset_of_a_month_replaces_exports_of_the_month_before()
    {
        using var admin = await Start();
        var now = DateTimeOffset.UtcNow;
        var month = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var poll = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(2);
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.OperationId, "old")
                .SetProperty(x => x.StartedAt, month.AddMinutes(-1)), Token);
            await db.Set<AzureCostOperation>().Where(x => x.Period == "last")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.PollAt, poll), Token);
            return await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, now.AddSeconds(-1))
                .SetProperty(x => x.RequestedAt, (DateTimeOffset?)null).SetProperty(x => x.LastAttemptAt, now.AddDays(-2)), Token);
        });
        var asked = new List<HttpMethod>();
        using var fake = new Fake(request =>
        {
            asked.Add(request.Method);
            return Task.FromResult(Accepted("new"));
        });
        await Run(fake, TimeSpan.FromMinutes(3));
        // Microsoft's waiting time outlives the reset: the other period is dropped but not requested yet.
        Assert.Equal([HttpMethod.Post], asked);
        var saved = await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().AsNoTracking().ToDictionaryAsync(x => x.Period, Token));
        Assert.True(saved["current"].StartedAt >= now);
        Assert.Equal("new", saved["current"].OperationId);
        Assert.Equal((null, null, poll), (saved["last"].OperationId, saved["last"].StartedAt, saved["last"].PollAt));
    }

    [Fact]
    public void Periods_use_UTC_and_wait_for_the_first_reset_after_a_month_change()
    {
        var before = new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero);
        var after = before.AddHours(1);
        var december = new DateOnly(2026, 12, 1);
        // The same instant is already January in Vienna.
        Assert.Equal(december, AzureCostImport.PeriodMonth("current", before.ToOffset(TimeSpan.FromHours(1))));
        Assert.Equal(december.AddMonths(-1), AzureCostImport.PeriodMonth("last", before));
        Assert.Equal(december.AddMonths(1), AzureCostImport.PeriodMonth("current", after));
        Assert.Equal(december, AzureCostImport.PeriodMonth("last", after));
        var status = new AzureCostSync { LastAttemptAt = before };
        var current = new AzureCostOperation { Period = "current", Completed = true };
        var last = new AzureCostOperation { Period = "last", Completed = true };
        var stored = new AzureCostSnapshot { Month = december, Currency = "EUR", SyncedAt = before };
        Assert.Equal("available", AzureCostRoutes.PeriodState(status, current, stored, before));
        Assert.Equal("waiting", AzureCostRoutes.PeriodState(status, current, null, after));
        Assert.Equal("waiting", AzureCostRoutes.PeriodState(status, last, stored, after));
        var open = new AzureCostOperation { Period = "current", OperationId = "open", StartedAt = before };
        Assert.Equal("preparing", AzureCostRoutes.PeriodState(status, open, null, before));
        Assert.Equal("waiting", AzureCostRoutes.PeriodState(status, open, null, after));
        open.StartedAt = after;
        Assert.Equal("preparing", AzureCostRoutes.PeriodState(status, open, null, after));
        status.LastAttemptAt = after;
        Assert.Equal("waiting", AzureCostRoutes.PeriodState(status, last, stored, after));
        // A final retry can also reset both flags and advance LastSuccessAt before 03:00.
        status.LastSuccessAt = after;
        last.Completed = false;
        Assert.Equal("waiting", AzureCostRoutes.PeriodState(status, last, stored, after));
        Assert.Equal("waiting", AzureCostRoutes.PeriodState(status, current, null, after));
        stored.SyncedAt = after;
        Assert.Equal("available", AzureCostRoutes.PeriodState(status, last, stored, after));
        status.LastAttemptAt = after.AddHours(3);
        Assert.Equal("empty", AzureCostRoutes.PeriodState(status, current, null, after.AddHours(3)));
    }

    [Fact]
    public async Task Recovered_period_is_no_longer_shown_as_failed()
    {
        var admin = await Start();
        var broken = true;
        using var fake = new Fake(async request =>
        {
            var last = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString() == "last";
            if (!last) return new(broken ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NotFound);
            var response = Accepted("test");
            response.Headers.RetryAfter = new(TimeSpan.FromMinutes(10));
            return response;
        });
        await Run(fake);
        Assert.Equal("failed", (await admin.GetFromJsonAsync<JsonElement>(Sync, Token)).GetProperty("state").GetString());
        broken = false;
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.RetryAt, (DateTimeOffset?)null));
            return await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        });
        await Run(fake);
        var status = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal("running", status.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("problem").ValueKind);
    }

    [Fact]
    public async Task Stalled_error_body_keeps_the_waiting_time()
    {
        using var fake = new Fake(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Headers = { RetryAfter = new(TimeSpan.FromHours(5)) }, Content = new Stalled() }));
        using var http = new HttpClient(fake);
        using var cache = new PartnerCenterTokenCache();
        var error = await Assert.ThrowsAsync<SyncProblem>(() => Client(http, fake, cache, TimeSpan.FromMilliseconds(50))
            .Step("current", "EUR", null, Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Equal(TimeSpan.FromHours(5), error.Retry);
    }

    [Fact]
    public async Task Lost_operation_restarts_and_refused_token_is_replaced()
    {
        var status = HttpStatusCode.NotFound;
        var tokens = 0;
        using var fake = new Fake(_ => Task.FromResult(new HttpResponseMessage(status))) { SignedIn = () => tokens++ };
        using var http = new HttpClient(fake);
        using var cache = new PartnerCenterTokenCache();
        var client = Client(http, fake, cache);
        Assert.Equal("expired", (await Assert.ThrowsAsync<SyncProblem>(() => client.Step("current", "EUR", "lost", Token))).Code);
        Assert.Null((await client.Step("current", "EUR", null, Token)).Id);
        Assert.Equal(1, tokens);
        status = HttpStatusCode.Forbidden;
        await Assert.ThrowsAsync<SyncProblem>(() => client.Step("current", "EUR", null, Token));
        await Assert.ThrowsAsync<SyncProblem>(() => client.Step("current", "EUR", null, Token));
        Assert.Equal(2, tokens);
    }

    [Fact]
    public async Task Failing_period_does_not_block_the_other_or_a_manual_sync_and_keeps_the_waiting_time()
    {
        var admin = await Start();
        var requests = new List<string>();
        var throttled = false;
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.ServiceUnavailable);
            var period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString()!;
            requests.Add(period);
            if (period == "current") return new(HttpStatusCode.NotFound);
            return throttled ? new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromHours(5)) } } : Accepted("test");
        });
        Task Attempted(TimeSpan ago) => host.UseDatabaseAsync(db => db.Set<AzureCostSync>()
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow - ago)));
        // Background jobs are off in this host. Reaching that check means that the sync state allows a request.
        async Task Request()
        {
            using var response = await admin.PostAsync(Sync + "/run", null, Token);
            Assert.Contains("Enable background jobs", await response.Content.ReadAsStringAsync(Token));
            await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s
                .SetProperty(x => x.RequestedAt, DateTimeOffset.UtcNow).SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        }
        await Run(fake);
        Assert.Equal("failed", (await admin.GetFromJsonAsync<JsonElement>(Sync, Token)).GetProperty("state").GetString());
        Assert.Equal(["current", "last"], requests);
        await Attempted(TimeSpan.FromDays(1));
        await Due();
        await Run(fake);
        Assert.Equal(["current", "last", "current"], requests);
        throttled = true;
        await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.OperationId, (string?)null)));
        await Attempted(TimeSpan.FromMinutes(2));
        await Request();
        await Run(fake);
        Assert.Equal(["current", "last", "current", "current", "last"], requests);
        await Attempted(TimeSpan.FromMinutes(2));
        await Request();
        await Run(fake);
        Assert.Equal(["current", "last", "current", "current", "last", "current"], requests);
    }

    [Fact]
    public async Task Rejects_foreign_locations_manifests_and_paths_before_download()
    {
        var calls = 0;
        using var fake = new Fake(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
                { Headers = { Location = new Uri("https://example.org/operations/test") } });
        });
        using var http = new HttpClient(fake);
        using var cache = new PartnerCenterTokenCache();
        var client = Client(http, fake, cache);
        await Assert.ThrowsAsync<SyncProblem>(() => client.Step("current", "EUR", null, Token));
        foreach (var manifest in new[] { Manifest("abc.blob.core.windows.net.example.org"), Manifest(name: "../a.gz"),
            Manifest(tenant: Guid.NewGuid()), Manifest(name: "b.gz") })
            await Assert.ThrowsAsync<SyncProblem>(() => client.Download(manifest, [], Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Switch_off_prevents_publication_and_concurrent_workers_cannot_start_an_export()
    {
        var admin = await Start();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var requests = 0;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post) { requests++; return Accepted("test"); }
            if (request.RequestUri!.Host == "graph.microsoft.com") return Json(new { status = "completed", resourceLocation = Manifest() });
            if (request.RequestUri.AbsolutePath.EndsWith("b.gz"))
            {
                reached.TrySetResult();
                await resume.Task.WaitAsync(Token);
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip(Row(tenant, 4, "1"))) };
        });
        var first = Run(fake);
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            await Due();
            await Run(fake);
            Assert.Equal(1, requests);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync(Sync + "/run", null, Token)).StatusCode);
            (await admin.PutAsJsonAsync(Sync, new { enabled = false }, Token)).EnsureSuccessStatusCode();
        }
        finally { resume.TrySetResult(); }
        await first;
        Assert.False(await host.UseDatabaseAsync(db => db.AzureCostSnapshots.AnyAsync(x => x.Month.Month == 4)));
    }

    [Fact]
    public async Task Bad_part_keeps_snapshot_and_other_period_can_succeed_without_exposing_provider_details()
    {
        var admin = await Start();
        var customer = (await host.AddCustomerAsync()).Customer;
        var tenant = customer.TenantId;
        var period = "";
        var corrupt = false;
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString()!;
                return Accepted(period);
            }
            if (request.RequestUri!.Host == "graph.microsoft.com")
                return Json(new { status = "succeeded", resourceLocation = Manifest() });
            var bytes = Zip(Row(tenant, period == "current" ? 9 : 8, corrupt ? "6" : "4"));
            if (corrupt && period == "current" && request.RequestUri.AbsolutePath.EndsWith("b.gz")) bytes = bytes[..^2];
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        });
        await Run(fake);
        corrupt = true;
        await Due();
        await Run(fake);
        var state = await admin.GetStringAsync(Sync, Token);
        Assert.Contains("failed", state);
        Assert.DoesNotContain("marker", state);
        Assert.DoesNotContain(host.Logs, x => x.Contains("marker"));
        Assert.DoesNotContain(await host.UseDatabaseAsync(db => db.AuditEvents.Select(x => x.Detail).ToListAsync()), x => x?.Contains("marker") == true);
        var stored = await host.UseDatabaseAsync(db => (from c in db.AzureCosts join s in db.AzureCostSnapshots on c.SnapshotId equals s.Id
            where c.CustomerId == customer.Id orderby s.Month select c.Cost).ToArrayAsync());
        Assert.Equal(new decimal[] { 12, 8 }, stored);
    }

    // The rows follow the attribute list and date notation in Microsoft's documentation. All values are made up.
    private string Documented(string tenant, int year, int month) => string.Concat(new[] { "9.99", "1.5E-05", "-0.25" }.Select((amount, i) =>
        $$"""
        {"PartnerId":"{{partner}}","PartnerName":"Fabrikam","CustomerId":"{{tenant.ToUpperInvariant()}}","CustomerName":"Contoso","InvoiceNumber":{{(i == 0 ? "null" : "\"\"")}},"ProductId":"DZH318Z0BPS6","SkuId":"0001","MeterCategory":"Virtual Machines","SkuName":"Azure plan","ChargeStartDate":"{{month}}/1/{{year}}T00:00:00.000Z","ChargeEndDate":"{{month}}/28/{{year}}T00:00:00.000Z","UsageDate":"{{month}}/{{i + 10}}/{{year}}T11:32:56.396Z","UnitPrice":0.5,"Quantity":2.0,"BillingPreTaxTotal":{{amount}},"BillingCurrency":"EUR","EntitlementId":"00000000-0000-0000-0000-000000000001","EntitlementDescription":"Contoso Production","Tags":"{\"env\":\"test\"}"}

        """));

    private async Task<(JsonElement Status, List<string> Requests)> Export(HttpClient admin, Func<object> answer, Func<object>? list = null, Func<byte[]>? file = null)
    {
        var requests = new List<string>();
        using var fake = new Fake(request =>
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Post) return Task.FromResult(Accepted("test"));
            requests.Add(uri.AbsolutePath);
            if (uri.Host != "graph.microsoft.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file!()) });
            return Task.FromResult(Json(uri.AbsolutePath.Contains("/operations/") ? answer() : list!()));
        });
        await Run(fake);
        return (await admin.GetFromJsonAsync<JsonElement>(Sync, Token), requests);
    }

    private object Files(string format = "compressedJSON", object? tenant = null, int count = 1, string root = "https://store.blob.core.windows.net/v1/PartnerTenantId=1/Fragment=full") => new
    {
        id = "list", schemaVersion = "2", dataFormat = format, partnerTenantId = tenant ?? partner, rootDirectory = root, sasToken = "sig=sas-marker",
        partitionType = "default", blobCount = count, blobs = new[] { new { name = "part-00123-5a93fa5d.c000.json.gz", partitionValue = "default" } }
    };

    [Theory]
    [InlineData("inline", "compressedJSON", "succeeded")]
    [InlineData("inline", "compressedJSONLines", "completed")]
    [InlineData("navigation", "compressedJSONLines", "Succeeded")]
    [InlineData("null and navigation", "compressedJSON", "succeeded")]
    [InlineData("stub and navigation", "compressedJSON", "succeeded")]
    [InlineData("text", "compressedJSONLines", "succeeded")]
    [InlineData("relative", "compressedJSON", "succeeded")]
    [InlineData("rooted", "compressedJSON", "succeeded")]
    [InlineData("key", "compressedJSON", "succeeded")]
    public async Task Every_documented_answer_is_imported(string shape, string format, string word)
    {
        var admin = await Start();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var answer = new Dictionary<string, object?> { ["@odata.type"] = "#microsoft.graph.partners.billing.exportSuccessOperation", ["status"] = word };
        var link = shape switch
        {
            "relative" => "reports/partners/billing/manifests/list", "rooted" => "/v1.0/reports/partners/billing/manifests/list",
            "key" => Root + "manifests('list')", _ => Root + "manifests/list"
        };
        if (shape == "inline") answer["resourceLocation"] = Files(format);
        else if (shape == "text") answer["resourceLocation"] = link;
        else answer["resourceLocation" + AzureBillingClient.NavigationLink] = link;
        if (shape.StartsWith("null")) answer["resourceLocation"] = null;
        if (shape.StartsWith("stub")) answer["resourceLocation"] = new { id = "list" };
        var year = 2030 + Array.IndexOf(["inline", "navigation", "null and navigation", "stub and navigation", "text", "relative", "rooted", "key"], shape) * 2 + (format == "compressedJSON" ? 0 : 1);
        var firstLog = host.Logs.Count;
        var file = Zip("\uFEFF" + Documented(tenant, year, 9) + "\r\n\n");
        var (status, requests) = await Export(admin, () => answer, () => Files(format), () => file);
        var timings = Assert.Single(host.Logs.Skip(firstLog), line => line.StartsWith("Azure usage sync timings"));
        Assert.Matches($@"^Azure usage sync timings \(ms\) total=\d+ requests=\d+ pollWait=\d+ download=\d+ publish=\d+ files=2 bytes={2 * file.Length}$", timings.Trim());
        Assert.Equal("ok", status.GetProperty("state").GetString());
        Assert.Empty(status.GetProperty("failedPeriods").EnumerateArray());
        Assert.Equal(shape == "inline" ? 0 : 2, requests.Count(x => x == "/v1.0/reports/partners/billing/manifests/list"));
        var snapshot = await host.UseDatabaseAsync(db => db.AzureCostSnapshots.SingleAsync(x => x.Month == new DateOnly(year, 9, 1)));
        Assert.Equal(3, snapshot.RowCount);
        Assert.Equal(9.740015m, await host.UseDatabaseAsync(db => db.AzureCosts.Where(x => x.SnapshotId == snapshot.Id).SumAsync(x => x.Cost)));
    }

    [Theory]
    [InlineData("no status", "invalid", "operation", "operation-answer")]
    [InlineData("failed", "failed", "operation", null)]
    [InlineData("no link", "invalid", "manifest", "manifest-link")]
    [InlineData("foreign link", "invalid", "manifest", "manifest-link")]
    [InlineData("climbing link", "invalid", "manifest", "manifest-link")]
    [InlineData("dotted link", "invalid", "manifest", "manifest-link")]
    [InlineData("stub", "invalid", "manifest", "manifest-answer")]
    [InlineData("no tenant", "invalid", "manifest", "manifest-answer")]
    [InlineData("tenant", "invalid", "manifest", "manifest-tenant")]
    [InlineData("format", "invalid", "manifest", "manifest-format")]
    [InlineData("count", "invalid", "manifest", "manifest-files")]
    [InlineData("storage", "invalid", "manifest", "manifest-storage")]
    [InlineData("no address", "invalid", "manifest", "manifest-address")]
    public async Task Refused_answers_name_the_stage_before_any_download(string shape, string problem, string stage, string? reason)
    {
        var admin = await Start();
        const string navigation = "resourceLocation" + AzureBillingClient.NavigationLink;
        Dictionary<string, object?> Done(string key, object? value) => new() { ["status"] = "succeeded", [key] = value };
        var (status, requests) = await Export(admin, () => shape switch
        {
            "no status" => new { note = "provider-marker" },
            "failed" => new { status = "failed", error = new { code = "5001", message = "provider-marker" } },
            "no link" => Done("resourceLocation", null),
            "foreign link" => Done("resourceLocation", "https://example.org/v1.0/reports/partners/billing/manifests/marker"),
            "climbing link" => Done(navigation, Root + "manifests/../../../../users/marker"),
            "dotted link" => Done(navigation, Root + "operations/../manifests/marker"),
            "stub" => Done("resourceLocation", new { id = "marker" }),
            "no tenant" => Done("resourceLocation", Files(tenant: "marker")),
            "tenant" => Done("resourceLocation", Files(tenant: Guid.NewGuid())),
            "format" => Done("resourceLocation", Files("marker")),
            "count" => Done("resourceLocation", Files(count: 2)),
            "no address" => Done("resourceLocation", new { dataFormat = "compressedJSON", partnerTenantId = partner, sasToken = "sig=marker",
                blobCount = 1, blobs = new[] { new { name = "marker.gz" } } }),
            _ => Done("resourceLocation", Files(root: "https://marker.example.org/usage"))
        });
        Assert.All(requests, x => Assert.EndsWith("/operations/test", x));
        Assert.Equal(problem, status.GetProperty("problem").GetString());
        var periods = status.GetProperty("failedPeriods").EnumerateArray().ToList();
        Assert.Equal(["current", "last"], periods.Select(x => x.GetProperty("period").GetString()));
        Assert.All(periods, x =>
        {
            Assert.Equal((problem, stage, reason), (x.GetProperty("problem").GetString(), x.GetProperty("stage").GetString(), x.GetProperty("reason").GetString()));
            Assert.True(x.GetProperty("nextAttemptAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        });
        Assert.False(status.GetProperty("backgroundJobs").GetBoolean());
        // A queued manual request replaces the later deadline.
        await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.RequestedAt, DateTimeOffset.UtcNow)));
        var queued = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/billing/azure-costs/sync");
        Assert.All(queued.GetProperty("failedPeriods").EnumerateArray(), x =>
            Assert.True(x.GetProperty("nextAttemptAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow));
        Assert.DoesNotContain("marker", status.GetRawText());
        Assert.DoesNotContain(host.Logs, x => x.Contains("marker") || x.Contains(partner.ToString()));
        Assert.Contains(host.Logs, x => x.Contains("Azure usage sync stopped") && x.Contains(reason ?? problem));
        Assert.DoesNotContain(await host.UseDatabaseAsync(db => db.AuditEvents.Select(x => x.Detail).ToListAsync()), x => x?.Contains("marker") == true);
    }

    [Theory]
    [InlineData("short", "invalid", "download", "file-size")]
    [InlineData("damaged", "invalid", "file", "file-damaged")]
    [InlineData("not json", "invalid", "rows", "row-json")]
    [InlineData("list", "invalid", "rows", "row-json")]
    [InlineData("subscription", "invalid", "rows", "row-EntitlementId")]
    [InlineData("date", "invalid", "rows", "row-UsageDate")]
    [InlineData("nested", "invalid", "rows", "row-BillingPreTaxTotal")]
    [InlineData("months", "invalid", "rows", "row-months")]
    [InlineData("billed", "invalid", "rows", "row-invoice")]
    [InlineData("currency", "currency", "rows", "row-currency")]
    public async Task Refused_files_name_the_stage_and_store_nothing(string shape, string problem, string stage, string reason)
    {
        var admin = await Start();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var rows = Documented(tenant, 2060, 9);
        var before = await host.UseDatabaseAsync(db => db.AzureCostSnapshots.CountAsync());
        var (status, _) = await Export(admin, () => new { status = "succeeded", resourceLocation = Files() }, file: () => shape switch
        {
            "short" => [1, 2],
            "damaged" => Zip(rows)[..^2],
            "not json" => Zip(rows + "marker"),
            "list" => Zip(rows + "[]"),
            "subscription" => Zip(rows.Replace("00000000-0000-0000-0000-000000000001", "")),
            "date" => Zip(rows.Replace("T11:32:56.396Z", " marker")),
            "nested" => Zip(rows.Replace("9.99", "{\"marker\":1}")),
            "months" => Zip(rows + Documented(tenant, 2060, 10)),
            "billed" => Zip(rows.Replace("\"InvoiceNumber\":\"\"", "\"InvoiceNumber\":\"marker\"")),
            _ => Zip(rows.Replace("EUR", "USD"))
        });
        Assert.Equal("failed", status.GetProperty("state").GetString());
        var periods = status.GetProperty("failedPeriods").EnumerateArray().ToList();
        Assert.Equal(2, periods.Count);
        Assert.All(periods, x => Assert.Equal((problem, stage, reason),
            (x.GetProperty("problem").GetString(), x.GetProperty("stage").GetString(), x.GetProperty("reason").GetString())));
        Assert.Contains("Stored estimates are unchanged", status.GetProperty("message").GetString());
        Assert.DoesNotContain("marker", status.GetRawText());
        Assert.DoesNotContain(host.Logs, x => x.Contains("marker"));
        Assert.Equal(before, await host.UseDatabaseAsync(db => db.AzureCostSnapshots.CountAsync()));
    }

    private sealed class Broken : HttpContent
    {
        private sealed class Cut : MemoryStream
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => throw new IOException("marker");
        }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Cut());
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("marker");
        protected override bool TryComputeLength(out long length) { length = 100; return true; }
    }

    [Theory]
    [InlineData("manifest", 403, "permission", "manifest", "manifest-refused", false)]
    [InlineData("manifest", 410, "expired", "manifest", "manifest-expired", false)]
    [InlineData("file", 403, "expired", "download", "download-refused", false)]
    [InlineData("file", 503, "temporary", "download", "download-interrupted", true)]
    [InlineData("file", 200, "temporary", "download", "download-interrupted", true)]
    public async Task Refused_steps_keep_their_retry_rule_and_name_the_right_stage(string step, int code, string problem, string stage, string reason, bool keeps)
    {
        var admin = await Start();
        using var fake = new Fake(request => Task.FromResult(request.Method == HttpMethod.Post ? Accepted("test")
            : request.RequestUri!.AbsolutePath.Contains("/operations/") ? Json(step == "manifest"
                ? new { status = "succeeded", resourceLocation = (object)(Root + "manifests/list") } : new { status = "succeeded", resourceLocation = Files() })
            : new HttpResponseMessage((HttpStatusCode)code) { Content = code == 200 ? new Broken() : new StringContent("marker") }));
        await Run(fake);
        var status = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal(problem, status.GetProperty("problem").GetString());
        Assert.All(status.GetProperty("failedPeriods").EnumerateArray(), x => Assert.Equal((stage, reason),
            (x.GetProperty("stage").GetString(), x.GetProperty("reason").GetString())));
        Assert.Equal(keeps, await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().AllAsync(x => x.OperationId == "test")));
        Assert.DoesNotContain("marker", status.GetRawText());
    }

    [Fact]
    public async Task Lost_database_connection_ends_the_run_and_the_next_one_continues()
    {
        var admin = await Start();
        var cut = true;
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post) return Accepted("test");
            if (cut)
            {
                cut = false;
                await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
                    "SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND objid = 751403892 AND database = (SELECT oid FROM pg_database WHERE datname = current_database())"));
            }
            return Json(new { status = "succeeded", resourceLocation = new { dataFormat = "compressedJSON", partnerTenantId = partner, rootDirectory = "", blobCount = 0, blobs = Array.Empty<object>() } });
        });
        await Assert.ThrowsAnyAsync<Exception>(() => Run(fake));
        Assert.Equal("test", await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().Where(x => x.Period == "current").Select(x => x.OperationId).SingleAsync()));
        await Due();
        await Run(fake);
        Assert.Equal("ok", (await admin.GetFromJsonAsync<JsonElement>(Sync, Token)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Data_and_completion_are_saved_together()
    {
        await Start();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        await host.UseDatabaseAsync(async db =>
        {
            var generation = await db.Set<AzureCostSync>().Select(x => x.Generation).SingleAsync();
            var op = await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == "current");
            op.OperationId = "test";
            await db.SaveChangesAsync(Token);
            using var part = new MemoryStream(Zip(Documented(tenant, 2070, 9)));
            await new AzureCostImport(db).Publish([part], "current", "EUR", generation, Token, op);
            db.ChangeTracker.Clear();
            var saved = await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == "current");
            Assert.True(saved.Completed);
            Assert.Null(saved.OperationId);
            Assert.True(await db.AzureCostSnapshots.AnyAsync(x => x.Month == new DateOnly(2070, 9, 1)));
            return true;
        });
    }

    [Fact]
    public async Task Empty_shrinking_and_late_results_follow_the_data_month()
    {
        using var admin = await Start();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var month = AzureCostImport.PeriodMonth("last", DateTimeOffset.UtcNow);
        string Data(int day) => Row(tenant, month.Month, "1", day).Replace("2026", month.Year.ToString());
        await host.UseDatabaseAsync(async db =>
        {
            var generation = await db.Set<AzureCostSync>().Select(x => x.Generation).SingleAsync();
            async Task Publish(string period, string rows)
            {
                using var part = new MemoryStream(Zip(rows));
                await new AzureCostImport(db).Publish(rows == "" ? [] : [part], period, "EUR", generation, Token);
                db.ChangeTracker.Clear();
            }
            Task<AzureCostSnapshot> Get() => db.AzureCostSnapshots.SingleAsync(x => x.Month == month);
            await Publish("current", Data(1) + Data(2));
            var original = (await Get()).Id;
            await Publish("last", Data(2));
            Assert.True((await Get()).KeptEarlierData);
            await Publish("last", "");
            await Publish("current", Data(1));
            Assert.Equal(original, (await Get()).Id);
            await Publish("current", Data(2));
            Assert.Equal(1, (await Get()).RowCount);
            Assert.False((await Get()).KeptEarlierData);
            foreach (var invalid in new[] { Data(2).Replace("EUR", "USD"), Data(1) + Row(tenant, 5, "1") + Row(tenant, 6, "1"),
                Data(2).Replace("{", "{\"UsageDate\":null,"), Data(1) + "broken" })
            {
                await Assert.ThrowsAnyAsync<Exception>(() => Publish("current", invalid));
                db.ChangeTracker.Clear();
                Assert.Equal(1, (await Get()).RowCount);
            }
            return true;
        });

        // A worker stopped between publishing one period and requesting the other one.
        var now = DateTimeOffset.UtcNow;
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<AzureCostSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSuccessAt, (DateTimeOffset?)null)
                .SetProperty(x => x.LastAttemptAt, now).SetProperty(x => x.NextAttemptAt, now.AddMinutes(5)));
            return await db.Set<AzureCostOperation>().Where(x => x.Period == "last").ExecuteUpdateAsync(s => s.SetProperty(x => x.Completed, true));
        });
        var partial = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal("waiting", partial.GetProperty("state").GetString());
        var periods = partial.GetProperty("periods").EnumerateArray().ToDictionary(p => p.GetProperty("period").GetString()!);
        Assert.Equal("available", periods["last"].GetProperty("state").GetString());
        Assert.Equal("waiting", periods["current"].GetProperty("state").GetString());
    }

    [Fact]
    public async Task Missing_data_is_success_and_expired_links_restart()
    {
        var admin = await Start();
        var snapshots = await host.UseDatabaseAsync(db => db.AzureCostSnapshots.CountAsync());
        int calls = 0;
        using var fake = new Fake(request =>
        {
            calls++;
            return Task.FromResult(calls switch
            {
                1 => Accepted("expired"),
                2 => new HttpResponseMessage(HttpStatusCode.Gone),
                3 => new HttpResponseMessage(HttpStatusCode.NotFound),
                _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = new { code = 5000, message = "provider-marker" } }) }
            });
        });
        await Run(fake);
        Assert.Contains("expired", await admin.GetStringAsync(Sync, Token));
        await Due();
        await Run(fake);
        var done = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal("ok", done.GetProperty("state").GetString());
        // The console says "the sync worked, Microsoft reported no usage" from exactly this: a success time and no new month.
        Assert.NotEqual(JsonValueKind.Null, done.GetProperty("lastSuccessAt").ValueKind);
        Assert.Equal(snapshots, done.GetProperty("months").GetArrayLength());
        Assert.Empty(done.GetProperty("failedPeriods").EnumerateArray());
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("permission", "access", true, "permission-guide")]
    [InlineData("permission:manifest-refused", "access", true, "permission-guide")]
    [InlineData("signin", "access", true, "app-registrations")]
    [InlineData("rejected", "unknown", true, "region-settings")]
    [InlineData("currency", "verify", true, "region-settings")]
    [InlineData("currency:row-currency", "verify", true, "region-settings")]
    [InlineData("invalid:manifest-tenant", "verify", true, "app-registrations")]
    [InlineData("invalid:manifest-format", "verify", true, "failure-guide")]
    [InlineData("invalid:row-EntitlementId", "verify", true, "failure-guide")]
    [InlineData("invalid", "unknown", true, "failure-guide")]
    [InlineData("storing", "local", true, "failure-guide")]
    [InlineData("temporary", "unavailable", false, "failure-guide")]
    [InlineData("expired", "unavailable", false, "failure-guide")]
    [InlineData("expired:manifest-expired", "unavailable", false, "failure-guide")]
    [InlineData("expired:download-refused", "unavailable", false, "failure-guide")]
    [InlineData("failed", "unavailable", false, "failure-guide")]
    [InlineData("temporary:download-interrupted", "unavailable", false, "failure-guide")]
    public void Every_failure_names_its_kind_and_one_next_step(string problem, string category, bool needsAction, string link)
    {
        var guide = AzureSyncReason.Guide(problem);
        Assert.Equal((category, needsAction, link), (guide.Category, guide.NeedsAction, guide.Link));
        Assert.Equal(needsAction, !guide.Step.Contains("No action is needed"));
    }

    [Theory]
    [InlineData("expired:download-refused", "403 or 410")]
    [InlineData("expired:manifest-expired", "404 or 410")]
    [InlineData("permission", "401 or 403")]
    [InlineData("permission", "usual things to check")]
    [InlineData("rejected", "HTTP 400")]
    [InlineData("rejected", "STYRIMP does not know why")]
    [InlineData("rejected", "currency")]
    [InlineData("rejected", "eligible")]
    [InlineData("invalid:manifest-tenant", "names a different partner tenant")]
    public void Steps_name_what_the_code_observed(string problem, string text)
    {
        Assert.Contains(text, AzureSyncReason.Guide(problem).Step);
        Assert.DoesNotContain("cannot see which", AzureSyncReason.Guide(problem).Step);
        Assert.DoesNotContain("did not answer in time", AzureSyncReason.Guide(problem).Step);
    }

    [Theory]
    [InlineData("https://store.blob.core.windows.net/usage", "sig=marker", null)]
    [InlineData("https://STORE.Blob.Core.Windows.Net:443/usage/", "?sig=marker", null)]
    [InlineData("https://store.dfs.core.windows.net/usage", "sig=marker", null)]
    [InlineData("https://store.z1.blob.storage.azure.net/usage", "sig=marker", null)]
    [InlineData("https://store.z38.blob.storage.azure.net/usage", "sig=marker", null)]
    [InlineData("https://store.z07.dfs.storage.azure.net/usage", "sig=marker", null)]
    [InlineData("https://store.blob.core.windows.net.example.org/usage", "sig=marker", "manifest-storage-lookalike")]
    [InlineData("https://store.z1.blob.storage.azure.net.example.org/usage", "sig=marker", "manifest-storage-lookalike")]
    [InlineData("https://storeblob.core.windows.net.evil/usage", "sig=marker", "manifest-storage-lookalike")]
    [InlineData("https://evilwindows.net/usage", "sig=marker", "manifest-storage-net")]
    [InlineData("https://127.0.0.1/usage", "sig=marker", "manifest-storage-ip")]
    [InlineData("https://[::1]/usage", "sig=marker", "manifest-storage-ip")]
    [InlineData("https://store.blob.core.windows.net./usage", "sig=marker", "manifest-storage-dot")]
    [InlineData("https://st\u00F6re.blob.core.windows.net/usage", "sig=marker", "manifest-storage-windows")]
    [InlineData("https://a.store.blob.core.windows.net/usage", "sig=marker", "manifest-storage-windows")]
    [InlineData("https://store.privatelink.blob.core.windows.net/usage", "sig=marker", "manifest-storage-windows")]
    [InlineData("https://store.file.core.windows.net/usage", "sig=marker", "manifest-storage-windows")]
    [InlineData("https://store.z0.blob.storage.azure.net/usage", "sig=marker", "manifest-storage-azure")]
    [InlineData("https://store.z123.blob.storage.azure.net/usage", "sig=marker", "manifest-storage-azure")]
    [InlineData("https://store.blob.storage.azure.net/usage", "sig=marker", "manifest-storage-azure")]
    [InlineData("https://marker.microsoft.com/usage", "sig=marker", "manifest-storage-microsoft")]
    [InlineData("https://export-a1b2c3d4e5f6a7b8.z01.azurefd.net/usage", "sig=marker", null)]
    [InlineData("https://export.azurefd.net/usage/", "?sig=marker", null)]
    [InlineData("https://export.azurefd.net/usage", "sp=r&sig=", "manifest-access")]
    [InlineData("https://export.azurefd.net/usage", "sp=r&nosig=marker", "manifest-access")]
    [InlineData("https://export.azurefd.net/usage", null, "manifest-access")]
    [InlineData("http://export.azurefd.net/usage", "sig=marker", "manifest-address")]
    [InlineData("https://export.azurefd.net:8443/usage", "sig=marker", "manifest-address")]
    [InlineData("https://azurefd.net/usage", "sig=marker", "manifest-storage-cdn")]
    [InlineData("https://a.marker.z01.azurefd.net/usage", "sig=marker", "manifest-storage-cdn")]
    [InlineData("https://a.marker.azurefd.net/usage", "sig=marker", "manifest-storage-cdn")]
    [InlineData("https://-marker.azurefd.net/usage", "sig=marker", "manifest-storage-cdn")]
    [InlineData("https://export.azurefd.net.example.org/usage", "sig=marker", "manifest-storage")]
    [InlineData("https://export-azurefd.net/usage", "sig=marker", "manifest-storage-net")]
    [InlineData("https://marker.azureedge.net/usage", "sig=marker", "manifest-storage-cdn")]
    [InlineData("https://marker.trafficmanager.net/usage", "sig=marker", "manifest-storage-service")]
    [InlineData("https://marker.blob.core.chinacloudapi.cn/usage", "sig=marker", "manifest-storage-national")]
    [InlineData("https://marker.blob.core.usgovcloudapi.net/usage", "sig=marker", "manifest-storage-national")]
    [InlineData("https://marker.sharepoint.com/usage", "sig=marker", "manifest-storage-office")]
    [InlineData("https://marker.blob.core.windows-int.net/usage", "sig=marker", "manifest-storage-test")]
    [InlineData("https://marker/usage", "sig=marker", "manifest-storage-name")]
    [InlineData("https://https://store.blob.core.windows.net/usage", "sig=marker", "manifest-storage-name")]
    [InlineData("https://marker.example.org/https://store.blob.core.windows.net/usage", "sig=marker", "manifest-storage-nested")]
    [InlineData("https://marker.example.com/usage", "sig=marker", "manifest-storage-com")]
    [InlineData("https://marker.example.ms/usage", "sig=marker", "manifest-storage-ms")]
    [InlineData("https://marker.example.org/usage", "sig=marker", "manifest-storage")]
    [InlineData(null, "sig=marker", "manifest-address")]
    [InlineData("store.blob.core.windows.net/usage", "sig=marker", "manifest-address")]
    [InlineData("http://store.blob.core.windows.net/usage", "sig=marker", "manifest-address")]
    [InlineData("https://store.blob.core.windows.net:8443/usage", "sig=marker", "manifest-address")]
    [InlineData("https://marker" + "@" + "store.blob.core.windows.net/usage", "sig=marker", "manifest-address")]
    [InlineData("https://store.blob.core.windows.net/usage?sig=marker", "sig=marker", "manifest-address")]
    [InlineData("https://store.blob.core.windows.net/usage#marker", "sig=marker", "manifest-address")]
    [InlineData("https://store.blob.core.windows.net/usage", null, "manifest-access")]
    [InlineData("https://store.blob.core.windows.net/usage", "?", "manifest-access")]
    [InlineData("https://store.blob.core.windows.net/usage", "sig=marker#", "manifest-access")]
    public async Task Downloads_go_only_to_documented_storage_and_a_refusal_names_its_kind(string? root, string? sas, string? reason)
    {
        var targets = new List<Uri>();
        using var fake = new Fake(request =>
        {
            targets.Add(request.RequestUri!);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[18]) });
        });
        using var http = new HttpClient(fake);
        using var cache = new PartnerCenterTokenCache();
        var manifest = JsonSerializer.SerializeToElement(new
        {
            dataFormat = "compressedJSON", partnerTenantId = partner, rootDirectory = root, sasToken = sas,
            blobCount = 1, blobs = new[] { new { name = "a.gz" } }
        });
        var parts = new List<FileStream>();
        try
        {
            var work = Client(http, fake, cache).Download(manifest, parts, Token);
            if (reason == null)
            {
                await work;
                var target = Assert.Single(targets);
                Assert.Equal((new Uri(root!).Host, "/usage/a.gz", "?sig=marker"), (target.Host, target.AbsolutePath, target.Query));
                return;
            }
            var problem = await Assert.ThrowsAsync<SyncProblem>(() => work);
            Assert.Equal(("invalid", reason), (problem.Code, problem.Reason));
            Assert.Empty(targets);
            // A value that is missing altogether has the same reason as an empty one.
            if (root == null || sas == null)
            {
                var shorter = JsonSerializer.SerializeToElement(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(manifest)!
                    .Where(x => x.Value.ValueKind != JsonValueKind.Null).ToDictionary());
                Assert.Equal(reason, (await Assert.ThrowsAsync<SyncProblem>(() => Client(http, fake, cache).Download(shorter, parts, Token))).Reason);
            }
            var line = AzureSyncReason.Diagnostic("0.4.19", "last", "invalid:" + reason, null, 1);
            Assert.Contains("stage=manifest; code=invalid:" + reason + ";", line);
            Assert.DoesNotContain("marker", problem.ToString() + line);
        }
        finally { foreach (var part in parts) await part.DisposeAsync(); }
    }

    [Fact]
    public void Every_fixed_reason_has_a_kind_and_a_next_step_and_no_provider_text()
    {
        var kinds = new[] { "access", "unavailable", "verify", "local", "unknown" };
        var links = new[] { "app-registrations", "permission-guide", "region-settings", "failure-guide" };
        foreach (var problem in AzureSyncReason.Reasons.Select(x => "invalid:" + x)
            .Concat(["permission", "signin", "currency", "rejected", "temporary", "expired", "failed", "storing", "invalid", "other:row-json", "x"]))
        {
            var guide = AzureSyncReason.Guide(problem);
            Assert.Contains(guide.Category, kinds);
            Assert.Contains(guide.Link, links);
            Assert.False(string.IsNullOrWhiteSpace(guide.Step));
        }
        // Access is named only for a refusal or a failed sign-in, never for a rejected request or a bad export.
        Assert.All(AzureSyncReason.Reasons.Select(x => AzureSyncReason.Guide("invalid:" + x)), x => Assert.NotEqual("access", x.Category));
        Assert.NotEqual("access", AzureSyncReason.Guide("rejected").Category);
    }

    [Fact]
    public void Next_attempt_follows_the_job_before_and_after_the_daily_run_and_never_precedes_microsofts_wait()
    {
        static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);
        // Before 03:00 UTC a longer pause ends at the daily run, which clears it.
        Assert.Equal(At(26, 3), AzureCostJob.NextFor(null, At(26, 6), At(26, 1)));
        // After 03:00 UTC the next daily run is tomorrow.
        Assert.Equal(At(27, 3), AzureCostJob.NextFor(null, At(28, 9), At(26, 5)));
        // A shorter pause still counts.
        Assert.Equal(At(26, 8), AzureCostJob.NextFor(null, At(26, 8), At(26, 5)));
        // Microsoft's waiting time survives the daily run, also when it is far later.
        Assert.Equal(At(26, 20), AzureCostJob.NextFor(At(26, 20), At(26, 8), At(26, 5)));
        Assert.Equal(At(28, 12), AzureCostJob.NextFor(At(28, 12), At(26, 6), At(26, 1)));
        // A waiting time that is earlier than the pause changes nothing.
        Assert.Equal(At(26, 8), AzureCostJob.NextFor(At(26, 6), At(26, 8), At(26, 5)));
        Assert.Equal(At(26, 6), AzureCostJob.NextFor(At(26, 6), null, At(26, 5)));
        Assert.Null(AzureCostJob.NextFor(null, null, At(26, 5)));
    }

    [Fact]
    public void Stored_failure_keeps_its_own_time_and_version_and_older_rows_stay_readable()
    {
        var at = new DateTimeOffset(2026, 12, 26, 5, 8, 31, TimeSpan.FromHours(2));
        var minute = new DateTimeOffset(2026, 12, 26, 3, 8, 0, TimeSpan.Zero);
        foreach (var problem in new[] { "permission", "invalid", "invalid:manifest-storage-cdn", "temporary:download-interrupted" })
        {
            var stored = AzureSyncReason.Stamp(problem, at, "0.4.20");
            Assert.Equal((problem, minute, "0.4.20"), AzureSyncReason.Read(stored));
            Assert.Equal((problem, null, null), AzureSyncReason.Read(problem));
            // The way versions up to 0.4.19 read the code.
            Assert.Equal(problem.Split(':')[0], stored.Split(':', 2)[0]);
        }
        Assert.Equal("permission:@2026-12-26T03:08Z@", AzureSyncReason.Stamp("permission", at, "https://marker"));
        Assert.Null(AzureSyncReason.Read("permission:@2026-12-26T03:08Z@https://marker").Version);
        Assert.Null(AzureSyncReason.Read("permission:@marker@0.4.20").At);
    }

    [Fact]
    public async Task Each_failure_keeps_its_time_while_another_period_or_job_runs()
    {
        var admin = await Start();
        async Task<List<JsonElement>> Failed() => (await admin.GetFromJsonAsync<JsonElement>(Sync, Token)).GetProperty("failedPeriods").EnumerateArray().ToList();
        var calls = 0;
        List<JsonElement> between = [];
        using var fake = new Fake(async _ =>
        {
            // The first period has failed and is stored, the second one is asking.
            if (++calls == 2) between = await Failed();
            return new(HttpStatusCode.BadRequest);
        });
        await Run(fake);
        Assert.Equal("current", Assert.Single(between).GetProperty("period").GetString());
        Assert.NotEqual(JsonValueKind.Null, between[0].GetProperty("failedAt").ValueKind);
        Assert.Equal("0.4.20", between[0].GetProperty("failedVersion").GetString());
        // An older failure keeps its own time and version through a new request, a switch cycle and a wait set by Microsoft.
        await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().Where(x => x.Period == "last").ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Problem, "permission:@2026-12-26T03:08Z@0.4.19").SetProperty(x => x.PollAt, DateTimeOffset.UtcNow.AddHours(5))));
        foreach (var enabled in new[] { false, true })
            (await admin.PutAsJsonAsync(Sync, new { enabled }, Token)).EnsureSuccessStatusCode();
        // Move only the switch cooldown past due. Microsoft's longer wait on the other period remains.
        await host.UseDatabaseAsync(db => db.Set<AzureCostSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        await Run(fake);
        Assert.Equal(3, calls);
        var last = (await Failed()).Single(x => x.GetProperty("period").GetString() == "last");
        Assert.Equal("2026-12-26T03:08:00+00:00", last.GetProperty("failedAt").GetString());
        Assert.StartsWith("STYRIMP 0.4.19; azure-sync; period=last; stage=request; code=permission; attempt=2026-12-26T03:08Z;", last.GetProperty("diagnostic").GetString());
        // Stored before failures carried a time.
        await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Problem, "invalid:manifest-storage")));
        Assert.All(await Failed(), x =>
        {
            Assert.Equal((JsonValueKind.Null, "manifest-storage"), (x.GetProperty("failedAt").ValueKind, x.GetProperty("reason").GetString()));
            Assert.StartsWith("STYRIMP unknown;", x.GetProperty("diagnostic").GetString());
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task File_without_a_stated_length_is_limited_and_checked_by_its_checksum(bool cut, bool complete)
    {
        var admin = await Start();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var period = "";
        var hosts = new List<string>();
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString()!;
                return Accepted(period);
            }
            if (request.RequestUri!.Host == "graph.microsoft.com") return Json(new { status = "succeeded", resourceLocation = new {
                dataFormat = "compressedJSON", partnerTenantId = partner, rootDirectory = "https://export-a1b2c3d4e5f6a7b8.z01.azurefd.net/usage/v1",
                sasToken = "sp=rl&sig=marker", blobCount = 1, blobs = new[] { new { name = "a.gz" } } } });
            hosts.Add(request.RequestUri.Host);
            Assert.Null(request.Headers.Authorization);
            var bytes = Zip(Row(tenant, period == "current" ? 9 : 8, "4"));
            var content = new StreamContent(new Unsized(cut ? bytes[..^2] : bytes));
            Assert.Null(content.Headers.ContentLength);
            return new(HttpStatusCode.OK) { Content = content, Headers = { TransferEncodingChunked = true } };
        });
        await Run(fake);
        Assert.NotEmpty(hosts);
        Assert.All(hosts, x => Assert.Equal("export-a1b2c3d4e5f6a7b8.z01.azurefd.net", x));
        var status = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal(complete ? "ok" : "failed", status.GetProperty("state").GetString());
        if (!complete) Assert.All(status.GetProperty("failedPeriods").EnumerateArray(), x => Assert.Equal("file-damaged", x.GetProperty("reason").GetString()));
        Assert.DoesNotContain("azurefd", status.GetRawText());
    }

    [Theory]
    [InlineData("chunked", 60, 100, null)]
    [InlineData("stated", 60, 100, null)]
    [InlineData("chunked", 39, 100, "file-size")]
    [InlineData("stated", 39, 100, "file-size")]
    [InlineData("chunked", 60, 79, "file-size")]
    [InlineData("stated", 60, 79, "file-size")]
    [InlineData("mixed", 60, 79, "file-size")]
    [InlineData("mixed", 60, 80, null)]
    [InlineData("closed", 60, 100, "file-size")]
    [InlineData("small", 60, 100, "file-size")]
    [InlineData("broken", 60, 100, "download-interrupted")]
    [InlineData("offline", 60, 100, "download-interrupted")]
    public async Task Downloads_stop_at_the_limits_and_need_a_visible_end(string kind, long file, long all, string? reason)
    {
        var calls = 0;
        using var fake = new Fake(_ =>
        {
            calls++;
            if (kind == "offline") throw new HttpRequestException("address-marker");
            var unsized = kind is not ("stated" or "small") && !(kind == "mixed" && calls == 1);
            HttpContent content = unsized ? new StreamContent(kind == "broken" ? new Severed() : new Unsized(new byte[40])) : new ByteArrayContent(new byte[kind == "small" ? 17 : 40]);
            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            if (unsized && kind != "closed") answer.Headers.TransferEncodingChunked = true;
            return Task.FromResult(answer);
        });
        using var http = new HttpClient(fake, false);
        using var cache = new PartnerCenterTokenCache();
        var client = Client(http, fake, cache, file: file, all: all);
        var parts = new List<FileStream>();
        try
        {
            var task = client.Download(Manifest("export.azurefd.net"), parts, Token);
            if (reason == null) { await task; Assert.Equal([40L, 40L], parts.Select(x => x.Length)); return; }
            var problem = await Assert.ThrowsAsync<SyncProblem>(() => task);
            Assert.Equal(reason, problem.Reason);
            Assert.DoesNotContain("marker", problem.ToString());
            Assert.All(parts, x => Assert.True(x.Length <= file));
        }
        finally { foreach (var part in parts) await part.DisposeAsync(); }
    }

    [Fact]
    public async Task A_cancelled_download_is_no_failure()
    {
        using var stop = new CancellationTokenSource();
        using var fake = new Fake(_ => { stop.Cancel(); throw new HttpRequestException("address-marker"); });
        using var http = new HttpClient(fake, false);
        using var cache = new PartnerCenterTokenCache();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(http, fake, cache).Download(Manifest(), [], stop.Token));
        Assert.DoesNotContain("marker", error.ToString());
    }

    [Fact]
    public void The_registered_download_client_refuses_redirects_and_cookies()
    {
        HttpMessageHandler? handler = host.Factory.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(AzureBillingClient));
        while (handler is DelegatingHandler next) handler = next.InnerHandler;
        var last = Assert.IsType<HttpClientHandler>(handler);
        Assert.False(last.AllowAutoRedirect);
        Assert.False(last.UseCookies);
    }

    private sealed class Severed() : MemoryStream(new byte[40])
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("address-marker");
    }

    private sealed class Unsized(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public void Support_line_holds_only_constants_and_numbers()
    {
        var at = new DateTimeOffset(2026, 12, 26, 3, 8, 59, TimeSpan.FromHours(2));
        Assert.Equal("STYRIMP 0.4.18; azure-sync; period=last; stage=manifest; code=invalid:manifest-format; attempt=2026-12-26T01:08Z; failures=3",
            AzureSyncReason.Diagnostic("0.4.18", "last", "invalid:manifest-format", at, 3));
        Assert.Equal("STYRIMP 0.4.18; azure-sync; period=current; stage=request; code=permission; attempt=unknown; failures=0",
            AzureSyncReason.Diagnostic("0.4.18", "current", "permission", null, -4));
        // Whatever arrives in any argument, only fixed words, the version pattern and numbers remain.
        const string hostile = "https://a.blob.core.windows.net/x?sig=sas-marker tenant 3f2a9c1e-0000-0000-0000-000000000000\nbearer-marker";
        foreach (var line in new[]
        {
            AzureSyncReason.Diagnostic(hostile, "current", "permission", at, 1),
            AzureSyncReason.Diagnostic("1.0", hostile, "invalid:" + hostile, at, 1),
            AzureSyncReason.Diagnostic("1.0", "last", hostile + ":row-json", at, 1),
            AzureSyncReason.Diagnostic("1.0", "last", "invalid:row-" + hostile, at, int.MaxValue),
            AzureSyncReason.Diagnostic("1.0.0", "last", "temporary:" + hostile, at, 7)
        })
        {
            Assert.Matches(@"\ASTYRIMP [0-9A-Za-z.+-]{1,32}; azure-sync; period=(current|last|unknown); stage=[a-z]+; code=[a-z]+(:[A-Za-z-]+)?; attempt=\d{4}-\d\d-\d\dT\d\d:\d\dZ; failures=\d{1,6}\z", line);
            Assert.DoesNotContain("marker", line);
            Assert.DoesNotContain("tenant", line);
            Assert.DoesNotContain("http", line);
        }
        Assert.Contains("STYRIMP unknown;", AzureSyncReason.Diagnostic(hostile, "last", "failed", at, 1));
        foreach (var version in new[] { "0.4", "1.2.3.4", "01.2.3", "1.2.3+x", "1.2.3-", "1.2.3-" + new string('a', 17), "v1.2.3", "1.2.3\n", "1.2.3-a b", "" })
            Assert.StartsWith("STYRIMP unknown;", AzureSyncReason.Diagnostic(version, "last", "failed", at, 1));
        foreach (var version in new[] { "0.4.18", "10.0.0", "0.4.18-rc1", "1.2.3-beta.2" })
            Assert.StartsWith($"STYRIMP {version};", AzureSyncReason.Diagnostic(version, "last", "failed", at, 1));
        Assert.Contains("code=unknown;", AzureSyncReason.Diagnostic("1.0", "last", hostile, at, 1));
        // A reason that is not on the fixed list is dropped, not echoed.
        Assert.Contains("stage=unknown; code=invalid; attempt", AzureSyncReason.Diagnostic("1.0", "last", "invalid:row-" + hostile, at, 1));
    }

    private static string Snapshots(PlatformDbContext db) => JsonSerializer.Serialize(new
    {
        snapshots = db.AzureCostSnapshots.AsNoTracking().OrderBy(x => x.Month).ToList(),
        costs = db.AzureCosts.AsNoTracking().OrderBy(x => x.SnapshotId).ThenBy(x => x.UsageDate).ThenBy(x => x.Service)
            .Select(x => new { x.SnapshotId, x.CustomerId, x.AzureSubscriptionId, x.UsageDate, x.Service, x.Cost }).ToList()
    });

    [Theory]
    [InlineData("permission", "access", "permission-guide")]
    [InlineData("unavailable", "unavailable", "failure-guide")]
    [InlineData("damaged", "verify", "failure-guide")]
    public async Task Failed_run_changes_no_snapshot_and_keeps_the_last_good_success(string failure, string category, string link)
    {
        var admin = await Start();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var period = "";
        var broken = false;
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                if (broken && failure != "damaged") return new HttpResponseMessage(failure == "permission" ? HttpStatusCode.Forbidden : HttpStatusCode.ServiceUnavailable)
                    { Content = new StringContent("provider-marker") };
                period = (await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("billingPeriod").GetString()!;
                return Accepted(period);
            }
            if (request.RequestUri!.Host == "graph.microsoft.com") return Json(new { status = "succeeded", resourceLocation = Manifest() });
            var bytes = Zip(Row(tenant, period == "current" ? 9 : 8, broken ? "99" : "4"));
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(broken ? bytes[..^2] : bytes) };
        });
        await Run(fake);
        var before = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal("ok", before.GetProperty("state").GetString());
        var stored = await host.UseDatabaseAsync(db => Task.FromResult(Snapshots(db)));
        Assert.Contains("\"Service\":", stored);
        broken = true;
        await Due();
        await Run(fake);
        Assert.Equal(stored, await host.UseDatabaseAsync(db => Task.FromResult(Snapshots(db))));
        var after = await admin.GetFromJsonAsync<JsonElement>(Sync, Token);
        Assert.Equal("failed", after.GetProperty("state").GetString());
        Assert.Equal(before.GetProperty("lastSuccessAt").GetRawText(), after.GetProperty("lastSuccessAt").GetRawText());
        Assert.Equal(before.GetProperty("months").GetRawText(), after.GetProperty("months").GetRawText());
        var periods = after.GetProperty("failedPeriods").EnumerateArray().ToList();
        Assert.NotEmpty(periods);
        Assert.All(periods, x =>
        {
            Assert.Equal((category, link), (x.GetProperty("category").GetString(), x.GetProperty("link").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(x.GetProperty("nextStep").GetString()));
            Assert.Equal(failure != "unavailable", x.GetProperty("needsAction").GetBoolean());
            Assert.Matches(@"\ASTYRIMP 0\.4\.20; azure-sync; period=(current|last); stage=[a-z]+; code=[a-z]+(:[A-Za-z-]+)?; attempt=\d{4}-\d\d-\d\dT\d\d:\d\dZ; failures=1\z",
                x.GetProperty("diagnostic").GetString());
            Assert.False(x.TryGetProperty("month", out _) || x.TryGetProperty("retry", out _));
            Assert.Equal(1, x.GetProperty("failureCount").GetInt32());
        });
        var text = after.GetRawText();
        Assert.DoesNotContain("marker", text);
        Assert.DoesNotContain(tenant, text);
        Assert.DoesNotContain(partner.ToString(), text);
    }
}

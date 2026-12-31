using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed partial class PartnerInvoiceTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Root = "/api/v1/admin/billing/partner-invoices";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Guid partner = Guid.NewGuid();

    private string Row(string tenant, string type = "cycleCharge", string amount = "8.37000000000000000000") =>
        JsonSerializer.Serialize(new
        {
            PartnerId = partner, InvoiceNumber = "TEST1", CustomerId = tenant, SubscriptionId = "sub",
            ProductName = "=1+2", CustomerName = "discard-marker", SkuId = "001", ProductId = "SKU",
            ChargeType = type, Quantity = 1, BillableQuantity = 1, EffectiveUnitPrice = "8.37000000000000000000000000000000",
            Subtotal = amount, TaxTotal = "0E-20", Total = amount, Currency = "EUR", PricingCurrency = "EUR",
            PCToBCExchangeRate = 1, ChargeStartDate = "2026-03-01T00:00:00.000Z", ChargeEndDate = "3/31/2026",
            SubscriptionStartDate = "2026-03-01", SubscriptionEndDate = "2026-03-31", BillingFrequency = "Monthly"
        }) + "\n";

    private static byte[] Zip(string rows)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress)) gzip.Write(Encoding.UTF8.GetBytes(rows));
        return buffer.ToArray();
    }

    [Theory]
    [InlineData("new")]
    [InlineData("renew")]
    [InlineData("cycleCharge")]
    [InlineData("addQuantity")]
    [InlineData("removeQuantity")]
    [InlineData("moveQuantity")]
    [InlineData("cancelImmediate")]
    [InlineData("convert")]
    [InlineData("customerCredit")]
    [InlineData("extendTerm")]
    [InlineData("futureType")]
    public void Full_attributes_preserve_types_and_decimal_values(string type)
    {
        var invoice = new PartnerInvoice { InvoiceNumber = "TEST1" };
        var line = PartnerInvoiceImport.Parse(Encoding.UTF8.GetBytes(Row(Guid.NewGuid().ToString(), type)), invoice, partner);
        Assert.Equal(type, line.ChargeType);
        Assert.Equal(8.37m, line.EffectiveUnitPrice);
        Assert.Equal(8.37m, invoice.Total);
        Assert.Equal(0m, invoice.Tax);
        Assert.Equal(new DateOnly(2026, 3, 31), line.ChargeEnd);
        Assert.DoesNotContain("discard-marker", JsonSerializer.Serialize(line));
    }

    [Fact]
    public void Malformed_pricing_currency_is_rejected_before_publication()
    {
        var row = Row(Guid.NewGuid().ToString()).Replace("\"PricingCurrency\":\"EUR\"", "\"PricingCurrency\":\"bad!\"");
        Assert.Throws<SyncProblem>(() => PartnerInvoiceImport.Parse(Encoding.UTF8.GetBytes(row), new() { InvoiceNumber = "TEST1" }, partner));
    }

    [Theory]
    [InlineData("1E-29")]
    [InlineData("0.111111111111111111111111111111")]
    [InlineData("1,234.56")]
    public void Never_round_unrepresentable_amounts(string text) =>
        Assert.Throws<SyncProblem>(() => PartnerInvoiceImport.Number(text));

    [Theory]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("Customer.Viewer")]
    [InlineData("Customer.Admin")]
    [InlineData("Customer.DeviceOperator")]
    [InlineData("Customer.LicenseManager")]
    [InlineData("Customer.BillingReader")]
    public async Task Every_endpoint_rejects_non_admins(string role)
    {
        var client = role.StartsWith("Partner.", StringComparison.Ordinal) ? await host.AddPartnerAsync(role) :
            (await host.AddCustomerAsync(role)).Client;
        foreach (var path in new[] { "", "/sync", "/TEST1", "/TEST1/csv", "/TEST1/reconciliation", "/unusual?month=2026-03-01" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Root + path, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Root + "/sync", new { enabled = true, revision = 0 }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Root + "/sync/run", new { revision = 0 }, Token)).StatusCode);
    }

    private sealed class Fake(Func<HttpRequestMessage, Task<HttpResponseMessage>> send, bool malformedSignIn = false) : HttpMessageHandler, IRuntimeClientSecrets
    {
        public CurrentClientSecret GetCurrent(string key) => new("fake", Guid.Empty, "00000000-0000-0000-0000-000000000002");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            request.RequestUri!.Host == "login.microsoftonline.com" ? Task.FromResult(malformedSignIn
                ? Json(new { access_token = new { value = "discard-marker" } }) : Json(new { access_token = "fake", expires_in = 3600 })) : send(request);
    }
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private Task Run(Fake fake, IPartnerCenterAdapter adapter, bool rejectWrites = false, TimeProvider? clock = null) => host.UseDatabaseAsync(async db =>
    {
        if (rejectWrites) db.SavingChanges += (_, _) => throw new DbUpdateException("Write refused");
        using var http = new HttpClient(fake, false);
        using var cache = new PartnerCenterTokenCache();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["PartnerCenter:TenantId"] = partner.ToString(), ["PartnerCenter:ClientId"] = Guid.NewGuid().ToString() }).Build();
        using var logging = LoggerFactory.Create(x => x.AddProvider(new QueueLoggerProvider(host.Logs)));
        await new PartnerInvoiceJob(db, new(http, config, fake, cache) { Clock = clock ?? TimeProvider.System }, new(() => adapter), config, new AuditService(db),
            logging.CreateLogger<PartnerInvoiceJob>()).RunAsync(Token);
        return true;
    });

    private Task Due() => host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
        s.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1)).SetProperty(x => x.PollAt, (DateTimeOffset?)null)));

    [Fact]
    public async Task Invoice_recovery_deadline_is_committed_before_export_and_a_write_failure_stops_the_request()
    {
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            PartnerInvoiceJob.Reset(sync);
            sync.Enabled = true;
            sync.LastMaintenance = DateOnly.FromDateTime(DateTime.UtcNow);
            sync.InvoiceNumber = "RECOVERY";
            sync.InvoiceDate = Regions.Month;
            return await db.SaveChangesAsync(Token);
        });
        await Due();
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(_ => throw new InvalidOperationException());
        PartnerInvoiceSync? observed = null;
        var posts = 0;
        using var fake = new Fake(async _ =>
        {
            posts++;
            observed = await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().SingleAsync(Token));
            return new(HttpStatusCode.Accepted) { Headers = { Location = new Uri("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/op") } };
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => Run(fake, adapter, rejectWrites: true));
        Assert.Equal(0, posts);
        await Run(fake, adapter);
        Assert.Equal(1, posts);
        Assert.NotNull(observed?.LastAttemptAt);
        Assert.Equal(observed.LastAttemptAt.Value.AddMinutes(5), observed.NextAttemptAt);
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.Equal(sync.PollAt, sync.NextAttemptAt);
            Assert.True(sync.NextAttemptAt < observed.NextAttemptAt);
            PartnerInvoiceJob.Reset(sync);
            sync.Enabled = false;
            sync.PollAt = null;
            return await db.SaveChangesAsync(Token);
        });
    }

    [Fact]
    public async Task A_slow_invoice_download_keeps_the_export_and_says_what_to_check()
    {
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            PartnerInvoiceJob.Reset(sync);
            sync.Enabled = true;
            sync.LastMaintenance = DateOnly.FromDateTime(DateTime.UtcNow);
            sync.InvoiceNumber = "SLOW";
            sync.InvoiceDate = Regions.Month;
            sync.OperationId = "op";
            sync.StartedAt = DateTimeOffset.UtcNow;
            return await db.SaveChangesAsync(Token);
        });
        await Due();
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(_ => throw new InvalidOperationException());
        var clock = new ManualClock();
        using var fake = new Fake(request =>
        {
            if (request.RequestUri!.Host == "graph.microsoft.com")
                return Task.FromResult(Json(new { status = "succeeded", resourceLocation = new {
                    partnerTenantId = partner, dataFormat = "compressedJSON", rootDirectory = "https://example.blob.core.windows.net/test",
                    sasToken = "sig=marker", blobCount = 1, blobs = new[] { new { name = "a.gz" } } } }));
            clock.Advance(TimeSpan.FromMinutes(15));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[64]) });
        });
        await Run(fake, adapter, clock: clock);
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.Equal("SLOW", sync.InvoiceNumber);
            Assert.Equal("op", sync.OperationId);
            Assert.Equal("temporary:download-too-slow", sync.Problem);
            Assert.True(sync.NextAttemptAt > DateTimeOffset.UtcNow.AddMinutes(14));
            var failure = PartnerInvoiceFailure.Read(sync.Problem!);
            Assert.Equal("download", failure.Stage);
            Assert.Contains("too slow", failure.Message);
            Assert.Contains("proxy or firewall", failure.NextStep);
            PartnerInvoiceJob.Reset(sync);
            sync.Enabled = false;
            return await db.SaveChangesAsync(Token);
        });
    }

    [Fact]
    public async Task Check_now_retries_skipped_invoices_in_order_after_the_provider_wait()
    {
        using var original = await host.AddPartnerAsync();
        await using var api = host.Factory.WithWebHostBuilder(_ => { });
        api.Services.GetRequiredService<IConfiguration>()["Hangfire:ServerEnabled"] = "true";
        using var admin = api.CreateClient();
        admin.DefaultRequestHeaders.Authorization = original.DefaultRequestHeaders.Authorization;
        var numbers = new[] { "RETRY1", "RETRY2" };
        var body = new { totalCount = 2, items = numbers.Select(id => new { id, invoiceDate = Regions.Month.AddMonths(-1),
            totalCharges = 1m, currencyCode = "EUR", documentType = "invoice", invoiceType = "OneTime" }) };
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 }) : Json(body));
        var posts = new List<string>();
        using var fake = new Fake(async request =>
        {
            posts.Add((await request.Content!.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("invoiceId").GetString()!);
            return new(HttpStatusCode.Forbidden);
        });
        var revision = await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            PartnerInvoiceJob.Reset(sync);
            sync.Enabled = true;
            sync.FailedInvoices = [];
            await db.SaveChangesAsync(Token);
            return sync.Revision;
        });
        async Task<PartnerInvoiceSync> State() => await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().SingleAsync(Token));
        for (var i = 0; i < 2; i++)
        {
            await Due();
            await Run(fake, adapter);
            Assert.Equal("permission", (await State()).Problem);
        }
        await Due();
        await Run(fake, adapter);
        Assert.Equal(numbers, posts);
        Assert.Equal("incomplete:permission", (await State()).Problem);
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s
            .SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-2))
            .SetProperty(x => x.PollAt, DateTimeOffset.UtcNow.AddHours(1)), Token));
        Task<HttpResponseMessage> Check() => admin.PostAsJsonAsync(Root + "/sync/run", new { revision }, Token);
        Assert.Equal(HttpStatusCode.Conflict, (await Check()).StatusCode);
        Assert.Equal(numbers, (await State()).FailedInvoices);
        await Due();
        Assert.Equal(HttpStatusCode.Accepted, (await Check()).StatusCode);
        Assert.Empty((await State()).FailedInvoices);
        await Run(fake, adapter);
        await Run(fake, adapter);
        Assert.Equal(["RETRY1", "RETRY2", "RETRY1"], posts);
        await Due();
        await Run(fake, adapter);
        Assert.Equal(["RETRY1", "RETRY2", "RETRY1", "RETRY2"], posts);
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            PartnerInvoiceJob.Reset(sync);
            sync.Enabled = false;
            sync.FailedInvoices = [];
            return await db.SaveChangesAsync(Token);
        });
    }

    [Theory]
    [InlineData(410, "expired")]
    [InlineData(429, "temporary")]
    public async Task Operation_errors_preserve_wait_and_hide_provider_text(int status, string problem)
    {
        using var fake = new Fake(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Headers = { RetryAfter = new(TimeSpan.FromMinutes(40)) }, Content = new StringContent("discard-marker")
        }));
        using var cache = new PartnerCenterTokenCache();
        using var http = new HttpClient(fake, false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["PartnerCenter:TenantId"] = partner.ToString(), ["PartnerCenter:ClientId"] = Guid.NewGuid().ToString() }).Build();
        var client = new AzureBillingClient(http, config, fake, cache);
        var error = await Assert.ThrowsAsync<SyncProblem>(() => client.Step("", "", "op", Token, "TEST1"));
        Assert.Equal(problem, error.Code);
        Assert.Equal(TimeSpan.FromMinutes(40), error.Retry);
        Assert.DoesNotContain("discard-marker", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invoice_from_Front_Door_is_read_without_our_token_and_a_broken_connection_is_tried_again(bool connected)
    {
        var day = Regions.Month.AddMonths(-1);
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request => Json(request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? new { access_token = "fake", expires_in = 3600 }
            : new { totalCount = 1, items = new[] { new { id = "TEST1", invoiceDate = day, totalCharges = 8.37m, currencyCode = "EUR", documentType = "invoice", invoiceType = "OneTime" } } }));
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<PartnerInvoice>().Where(x => x.InvoiceNumber == "TEST1").ExecuteDeleteAsync(Token);
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            sync.Enabled = true;
            sync.Problem = null;
            sync.FailedInvoices = [];
            PartnerInvoiceJob.Reset(sync);
            return await db.SaveChangesAsync(Token);
        });
        var downloads = 0;
        using var fake = new Fake(request =>
        {
            if (request.Method == HttpMethod.Post) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)
                { Headers = { Location = new Uri("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/op") } });
            if (request.RequestUri!.Host == "graph.microsoft.com") return Task.FromResult(Json(new { status = "succeeded", resourceLocation = new { partnerTenantId = partner,
                dataFormat = "compressedJSON", rootDirectory = "https://invoices-a1b2c3d4e5f6a7b8.b01.azurefd.net/v1", sasToken = "sp=rl&sig=marker",
                blobCount = 1, blobs = new[] { new { name = "a.gz" } } } }));
            downloads++;
            Assert.Equal("invoices-a1b2c3d4e5f6a7b8.b01.azurefd.net", request.RequestUri.Host);
            Assert.Null(request.Headers.Authorization);
            if (!connected) throw new HttpRequestException("address-marker");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip(Row(tenant))) });
        });
        for (var i = 0; i < 3; i++) { await Due(); await Run(fake, adapter); }
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.True(downloads > 0);
            Assert.Empty(sync.FailedInvoices);
            Assert.Equal(connected ? null : "temporary:download-interrupted", sync.Problem);
            Assert.Equal(connected, await db.Set<PartnerInvoice>().AnyAsync(x => x.InvoiceNumber == "TEST1" && x.Complete, Token));
            await db.Set<PartnerInvoice>().Where(x => x.InvoiceNumber == "TEST1").ExecuteDeleteAsync(Token);
            sync.Enabled = false;
            sync.PollAt = null;
            PartnerInvoiceJob.Reset(sync);
            return await db.SaveChangesAsync(Token);
        });
    }

    [Fact]
    public async Task Microsoft_list_counts_roots_only_and_exports_nested_adjustment_after_throttling()
    {
        var day = Regions.Month.AddMonths(-1);
        // Get a collection of invoices sample, with synthetic amounts and rolling issue dates.
        var body = new { totalCount = 2, items = new object[]
        {
            new { id = "D02005YFHI", invoiceDate = day, totalCharges = 100m, currencyCode = "EUR",
                documentType = "invoice", invoiceType = "Recurring" },
            new { id = "G000024130", invoiceDate = day, totalCharges = 200m, currencyCode = "EUR",
                documentType = "void_note", invoiceType = "OneTime",
                amendments = new[] { new { id = "G000024131", invoiceDate = day.AddDays(1), totalCharges = -50m,
                    currencyCode = "EUR", documentType = "adjustment_note", amendsOf = "G000024130", invoiceType = "OneTime" } } }
        }};
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 }) : Json(body));
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            sync.Enabled = true;
            db.Add(new PartnerInvoice { InvoiceNumber = "G000024131", InvoiceDate = day.AddDays(1), Currency = "EUR",
                Total = -45m, Complete = true, MatchedAmount = "total" });
            db.Add(new PartnerInvoice { InvoiceNumber = "G000024130", InvoiceDate = day, Complete = true });
            return await db.SaveChangesAsync(Token);
        });
        await Due();
        var posts = 0;
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(Token);
                if (payload.GetProperty("invoiceId").GetString() != "G000024131") throw new InvalidOperationException();
                if (++posts == 1) return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(40)) } };
                return new(HttpStatusCode.Accepted) { Headers = { Location = new Uri("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/op") } };
            }
            return Json(new { status = "completed", resourceLocation = new { partnerTenantId = partner, dataFormat = "compressedJSON",
                rootDirectory = "https://example.blob.core.windows.net/test", blobCount = 0, blobs = Array.Empty<object>() } });
        });
        await Run(fake, adapter);
        await Run(fake, adapter);
        Assert.Equal(1, posts);
        await host.UseDatabaseAsync(async db =>
        {
            var state = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.Equal("G000024131", state.InvoiceNumber);
            Assert.Equal(day.AddDays(1), state.InvoiceDate);
            Assert.Equal(-50m, state.ExpectedTotal);
            Assert.Empty(state.FailedInvoices);
            Assert.Null(state.Problem);
            Assert.True(state.PollAt > DateTimeOffset.UtcNow.AddMinutes(39));
            Assert.False(await db.Set<PartnerInvoice>().AnyAsync(x => x.InvoiceNumber == "G000024130", Token));
            return true;
        });
        await Due();
        await Run(fake, adapter);
        Assert.Equal(2, posts);
        await Due();
        await Run(fake, adapter);
        var admin = await host.AddPartnerAsync();
        var failed = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal("no-files", failed.GetProperty("reason").GetString());
        await Due();
        await Run(fake, adapter);
        var checkedList = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal("incomplete", checkedList.GetProperty("problem").GetString());
        Assert.Equal("no-files", checkedList.GetProperty("reason").GetString());
        Assert.Equal(2, posts);
        await host.UseDatabaseAsync(async db =>
        {
            var state = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.Equal("G000024131", Assert.Single(state.FailedInvoices));
            state.LastMaintenance = day;
            await db.SaveChangesAsync(Token);
            await new PartnerInvoiceJob(db, null!, null!, null!, new AuditService(db), NullLogger<PartnerInvoiceJob>.Instance).Retain(DateTimeOffset.UtcNow, Token);
            Assert.Empty(state.FailedInvoices);
            var prior = await db.Set<PartnerInvoice>().SingleAsync(x => x.InvoiceNumber == "G000024131", Token);
            Assert.False(prior.Complete);
            // Verified before the list changed: the lines and what they were verified against stay.
            Assert.True(prior.WasVerified);
            Assert.Equal(("total", -50m, "-5"), (prior.MatchedAmount, prior.ListedAmount, prior.Difference));
            Assert.Equal(-45m, prior.Total);
            Assert.DoesNotContain(day, state.CoveredMonths);
            var report = JsonSerializer.SerializeToElement(await new PartnerInvoiceReport(db).Unusual(day, Token));
            Assert.False(report.GetProperty("complete").GetBoolean());
            Assert.Contains("Legacy recurring", report.GetProperty("reason").GetString());
            state.Enabled = false;
            state.FailedInvoices = [];
            state.PollAt = null;
            PartnerInvoiceJob.Reset(state);
            return await db.SaveChangesAsync(Token);
        });
    }

    [Theory]
    [InlineData("Invoice", "one_time", InvoiceKind.Billable)]
    [InlineData("Credit Note", "OneTime", InvoiceKind.Billable)]
    [InlineData("adjustment_note", "Recurring", InvoiceKind.Legacy)]
    [InlineData("Void Note", "one_time", InvoiceKind.Void)]
    [InlineData("new_kind", "Recurring", InvoiceKind.Unknown)]
    public async Task Both_documented_spellings_of_a_document_are_read(string document, string type, InvoiceKind kind)
    {
        var body = new { totalCount = 1, items = new[] { new { id = "ONE", invoiceDate = Regions.Month, totalCharges = 1m,
            currencyCode = "EUR", documentType = document, invoiceType = type } } };
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 }) : Json(body));
        Assert.Equal(kind, Assert.Single(await adapter.GetInvoicesAsync(Token)).Kind);
    }

    [Fact]
    public async Task Unknown_document_blocks_only_its_month_and_a_credit_note_is_a_separate_bill()
    {
        var day = Regions.Month.AddMonths(-4);
        object Bill(string id, DateOnly date, string type, decimal value) => new
        {
            id, invoiceDate = date, documentType = type, invoiceType = "OneTime", currencyCode = "EUR", totalCharges = value
        };
        var body = new { totalCount = 3, items = new[]
        {
            Bill("CREDIT", day, "credit_note", -5), Bill("FUTURE", day, "new_kind", 2),
            Bill("OTHER", day.AddMonths(1), "invoice", 30)
        }};
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 }) : Json(body));
        var documents = await adapter.GetInvoicesAsync(Token);
        Assert.Equal(InvoiceKind.Billable, documents.Single(x => x.Number == "CREDIT").Kind);
        Assert.Equal(InvoiceKind.Unknown, documents.Single(x => x.Number == "FUTURE").Kind);
        var wasEnabled = await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            var prior = sync.Enabled;
            sync.Enabled = true;
            foreach (var header in documents.Where(x => x.Kind == InvoiceKind.Billable))
                db.Add(new PartnerInvoice { InvoiceNumber = header.Number, InvoiceDate = header.Date, Complete = true,
                    Currency = header.Currency, Total = header.Total, MatchedAmount = "total" });
            await db.SaveChangesAsync(Token);
            return prior;
        });
        await Due();
        using var fake = new Fake(_ => throw new InvalidOperationException());
        await Run(fake, adapter);
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.Equal(day.AddMonths(1), Assert.Single(sync.CoveredMonths));
            Assert.Equal("incomplete", sync.Problem);
            Assert.Empty(sync.FailedInvoices);
            sync.Enabled = wasEnabled;
            PartnerInvoiceJob.Reset(sync);
            return await db.SaveChangesAsync(Token);
        });
    }

    [Fact]
    public async Task Listed_subtotal_verifies_without_rewriting_provider_rounding()
    {
        var tenant = Guid.NewGuid().ToString();
        var row = Row(tenant).Replace("TEST1", "ROUND").Replace("\"Total\":\"8.37000000000000000000\"", "\"Total\":\"8.39\"");
        Assert.Throws<SyncProblem>(() => PartnerInvoiceImport.Parse(Encoding.UTF8.GetBytes(row.Replace("8.39", "8.40")),
            new PartnerInvoice { InvoiceNumber = "ROUND" }, partner));
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            var previous = sync.Enabled;
            sync.Enabled = true;
            await db.SaveChangesAsync(Token);
            sync.InvoiceNumber = "ROUND";
            sync.InvoiceDate = Regions.Month;
            sync.ExpectedTotal = 8.37m;
            await new PartnerInvoiceImport(db, new AuditService(db)).Publish([new MemoryStream(Zip(row))], partner, sync, Token);
            var stored = await db.Set<PartnerInvoice>().AsNoTracking().SingleAsync(i => i.InvoiceNumber == "ROUND", Token);
            Assert.Equal("subtotal", stored.MatchedAmount);
            Assert.Equal(8.39m, stored.Total);
            Assert.Equal(0m, stored.Tax);
            sync.Enabled = previous;
            return await db.SaveChangesAsync(Token);
        });
    }

    [Fact]
    public async Task Refused_storage_address_is_never_contacted_and_leaves_one_fixed_reason()
    {
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            sync.Enabled = true;
            (sync.InvoiceNumber, sync.InvoiceDate, sync.Currency) = ("REFUSED1", Regions.Month.AddMonths(-1), "EUR");
            (sync.OperationId, sync.StartedAt) = ("op", DateTimeOffset.UtcNow);
            return await db.SaveChangesAsync(Token);
        });
        await Due();
        var hosts = new List<string>();
        using var fake = new Fake(request =>
        {
            hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(Json(new { status = "completed", resourceLocation = new { partnerTenantId = partner, dataFormat = "compressedJSON",
                rootDirectory = "https://discard-marker.z1.blob.storage.azure.net.example.org/test", sasToken = "sig=discard-marker", blobCount = 1,
                blobs = new[] { new { name = "part.gz" } } } }));
        });
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(_ => throw new InvalidOperationException());
        await Run(fake, adapter);
        Assert.All(hosts, x => Assert.Equal("graph.microsoft.com", x));
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.Equal("invalid:manifest-storage-lookalike", sync.Problem);
            Assert.Equal("REFUSED1", Assert.Single(sync.FailedInvoices));
            var details = await db.AuditEvents.Where(x => x.Action == "billing.partner_invoice.failed").Select(x => x.Detail!).ToListAsync(Token);
            Assert.Contains(details, x => JsonDocument.Parse(x).RootElement.GetProperty("reason").GetString() == "manifest-storage-lookalike");
            Assert.All(details, x => Assert.DoesNotContain("discard-marker", x));
            sync.Enabled = false;
            sync.Problem = null;
            sync.FailedInvoices = [];
            sync.PollAt = sync.NextAttemptAt = null;
            return await db.SaveChangesAsync(Token);
        });
        Assert.DoesNotContain(host.Logs, x => x.Contains("discard-marker"));
    }

    [Fact]
    public async Task Concurrent_workers_resume_one_export_preserve_duplicates_and_keep_prior_on_damage()
    {
        var admin = await host.AddPartnerAsync();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var state = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        var revision = state.GetProperty("revision").GetInt32();
        var enable = new { enabled = true, revision };
        (await admin.PutAsJsonAsync(Root + "/sync", enable, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(Root + "/sync", enable, Token)).StatusCode);
        var issued = Regions.Month.AddMonths(-1);
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 }) :
            request.RequestUri.AbsolutePath == "/v1/invoices" ? Json(new { totalCount = 1,
                items = new[] { new { id = "TEST1", documentType = "invoice", invoiceType = "OneTime", invoiceDate = issued.ToString("yyyy-MM-dd") + "T00:00:00Z", currencyCode = "EUR", totalCharges = 15.74m } } })
                : throw new InvalidOperationException());
        var posts = 0;
        var rows = Row(tenant) + Row(tenant) + Row(tenant, "customerCredit", "-1");
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(Token);
                if (body.GetProperty("invoiceId").GetString() != "TEST1" || body.GetProperty("attributeSet").GetString() != "full" ||
                    !request.RequestUri!.AbsolutePath.EndsWith("/reconciliation/billed/export", StringComparison.Ordinal))
                    throw new InvalidOperationException();
                Interlocked.Increment(ref posts);
                return new(HttpStatusCode.Accepted) { Headers = { Location = new Uri("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/op") } };
            }
            if (request.RequestUri!.Host == "graph.microsoft.com")
                return Json(new { status = "completed", resourceLocation = new { partnerTenantId = partner, dataFormat = "compressedJSON",
                    rootDirectory = "https://example.z38.blob.storage.azure.net/test", sasToken = "sig=discard-marker", blobCount = 1,
                    blobs = new[] { new { name = "part.gz" } } } });
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip(rows)) };
        });
        await Due();
        await Task.WhenAll(Run(fake, adapter), Run(fake, adapter));
        Assert.Equal(1, posts);
        var pending = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal("running", pending.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(Root + "/sync/run", new { revision = revision + 1 }, Token)).StatusCode);
        await Due();
        await Run(fake, adapter);
        var published = await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().AsNoTracking().SingleAsync());
        Assert.NotNull(published.LastSuccessAt);
        Assert.Equal(published.LastSuccessAt.Value.AddMinutes(5), published.NextAttemptAt);
        await Run(fake, adapter);
        Assert.Equal(1, posts);
        var result = await admin.GetFromJsonAsync<JsonElement>(Root + "/TEST1", Token);
        Assert.Equal(3, result.GetProperty("lines").GetArrayLength());
        // Two separate 8.37 charges and a 1.00 credit give 15.74 before tax.
        Assert.Equal(15.74m, result.GetProperty("invoice").GetProperty("subtotal").GetDecimal());
        Assert.Equal("total", result.GetProperty("invoice").GetProperty("matchedAmount").GetString());
        var filtered = await admin.GetFromJsonAsync<JsonElement>(Root + "/TEST1?chargeType=CYCLECHARGE", Token);
        Assert.Equal(2, filtered.GetProperty("total").GetInt32());
        var csv = await admin.GetStringAsync(Root + "/TEST1/csv?chargeType=CUSTOMERCREDIT", Token);
        Assert.Contains("Pricing currency,Exchange rate", csv);
        Assert.EndsWith(",EUR,1", csv.TrimEnd());
        Assert.Contains("'=1+2", csv);
        Assert.DoesNotContain("cycleCharge", csv);
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(x => x.Action == "billing.partner_invoice.export", Token)));
        var report = await admin.GetFromJsonAsync<JsonElement>(Root + "/TEST1/reconciliation", Token);
        Assert.Equal("cannotCheck", report.GetProperty("result").GetString());
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            sync.InvoiceNumber = "TEST1";
            sync.InvoiceDate = issued;
            sync.ExpectedTotal = 15.74m;
            sync.Currency = "EUR";
            var importer = new PartnerInvoiceImport(db, new AuditService(db));
            foreach (var bad in new[] { Zip(rows)[..^3], Zip(Row(tenant)), Zip(rows + "bad"), Zip(rows.Replace("TEST1", "TEST2")), Zip(rows.Replace("EUR", "USD")), Zip(rows.Replace(partner.ToString(), Guid.NewGuid().ToString())) })
                await Assert.ThrowsAnyAsync<Exception>(() => importer.Publish([new MemoryStream(bad)], partner, sync, Token));
            Assert.Equal(result.GetProperty("invoice").GetProperty("importedAt").GetDateTimeOffset(),
                (await db.Set<PartnerInvoice>().AsNoTracking().SingleAsync(i => i.InvoiceNumber == "TEST1", Token)).ImportedAt);
            await importer.Publish([new MemoryStream(Zip(rows))], partner, sync, Token);
            Assert.Equal(3, await db.Set<PartnerInvoiceLine>().CountAsync(x => x.InvoiceNumber == "TEST1", Token));
            // Microsoft corrected the invoice to one line in another currency. Before the list shows it, nothing may shrink.
            var corrected = Zip(Row(tenant).Replace("EUR", "USD"));
            void Request(decimal? listed) => (sync.InvoiceNumber, sync.InvoiceDate, sync.Currency, sync.ExpectedTotal) = ("TEST1", issued, "USD", listed);
            Request(8.37m);
            Assert.Equal("replacement", (await Assert.ThrowsAsync<SyncProblem>(() =>
                importer.Publish([new MemoryStream(corrected)], partner, sync, Token))).Reason);
            await db.Set<PartnerInvoice>().ExecuteUpdateAsync(set => set.SetProperty(i => i.Complete, false).SetProperty(i => i.MatchedAmount, (string?)null), Token);
            db.ChangeTracker.Clear();
            sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Request(null);
            Assert.Equal("replacement", (await Assert.ThrowsAsync<SyncProblem>(() =>
                importer.Publish([new MemoryStream(corrected)], partner, sync, Token))).Reason);
            // A file that does not add up leaves the lines, and compares no amount across currencies.
            Request(9m);
            await importer.Publish([new MemoryStream(corrected)], partner, sync, Token);
            var kept = await db.Set<PartnerInvoice>().AsNoTracking().SingleAsync(i => i.InvoiceNumber == "TEST1", Token);
            Assert.Equal((false, 3, "EUR", (decimal?)null), (kept.Complete, kept.LineCount, kept.Currency, kept.ListedAmount));
            Request(8.37m);
            await importer.Publish([new MemoryStream(corrected)], partner, sync, Token);
            var replaced = await db.Set<PartnerInvoice>().AsNoTracking().SingleAsync(i => i.InvoiceNumber == "TEST1", Token);
            Assert.Equal((true, 1, "USD"), (replaced.Complete, replaced.LineCount, replaced.Currency));
            return true;
        });
        Assert.DoesNotContain(host.Logs, l => l.Contains("discard-marker"));
    }
}

public sealed class PartnerInvoiceReportTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Five_more_seats_are_unusual_even_for_a_large_subscription()
    {
        var current = new MonthlyValue(Guid.NewGuid(), "", Regions.Month, null, 1005, Coverage.Complete);
        var history = Enumerable.Range(1, 3).Select(i => current with { Month = current.Month.AddMonths(-i), Value = 1000 });
        Assert.Equal(ChangeStatus.Unusual, UnusualCosts.Check(current, history, 5, 1, true).Status);
        Assert.Equal(ChangeStatus.Normal, UnusualCosts.Check(current with { Value = 995 }, history, 5, 1, true).Status);
    }

    [Fact]
    public async Task Verified_opening_seats_use_purchase_list_and_ignore_tax()
    {
        var customer = (await host.AddCustomerAsync(configure: c => c.BillingMarket = "AT")).Customer;
        var month = Regions.Month.AddMonths(-2);
        var start = month.AddDays(11);
        var end = start.AddMonths(1).AddDays(-1);
        await host.UseDatabaseAsync(async db =>
        {
            var upload = new PriceListUpload { Month = month, Market = "AT", Active = true, RowCount = 1,
                Status = "completed", FileName = "synthetic.csv", Sha256 = new string('a', 64) };
            db.Add(upload);
            db.Add(new PriceListItem { UploadId = upload.Id, RowNumber = 1, Market = "AT", Currency = "EUR",
                ProductId = "ITEM", SkuId = "1", BillingPlan = "MONTHLY", TermDuration = "P1M", Segment = "COMMERCIAL",
                EffectiveStart = start, UnitPrice = 8.379m });
            db.Add(new LicenseSubscription { Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = "seat",
                OfferId = "ITEM:0001", TermDuration = "P1M", BillingCycle = "Monthly", Quantity = 3,
                CommitmentEndAt = end.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) });
            db.Add(new LicenseSeatObservation { CustomerId = customer.Id, Month = month, FormatVersion = 1,
                ReadAt = start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                Rows = JsonSerializer.Serialize(new[] { new StoredSeat("seat", "ITEM:1", "Item", 3) }) });
            var invoice = new PartnerInvoice { InvoiceNumber = "PRICE", InvoiceDate = end, Currency = "EUR",
                Complete = true, LineCount = 1, Subtotal = 25.13m, Tax = 5.03m, Total = 30.16m };
            db.Add(invoice);
            db.Add(new PartnerInvoiceLine { InvoiceNumber = "PRICE", LineNumber = 1, TenantId = Guid.Parse(customer.TenantId),
                CustomerId = customer.Id, SubscriptionId = "seat", ProductId = "ITEM", SkuId = "001", ChargeType = "new",
                PricingCurrency = "EUR", ExchangeRate = 1, ChargeStart = start, ChargeEnd = end, SubscriptionStart = start,
                SubscriptionEnd = end, BillingFrequency = "Monthly", BillableQuantity = 3, EffectiveUnitPrice = 8.379m, Subtotal = 25.13m, Tax = 5.03m, Total = 30.16m });
            await db.SaveChangesAsync(Token);
            var report = JsonSerializer.SerializeToElement(await new PartnerInvoiceReport(db).Reconcile(invoice, Token), JsonSerializerOptions.Web);
            var check = report.GetProperty("customers")[0].GetProperty("subscriptions")[0];
            // Truncate 8.379 to 8.37, multiply by 3 = 25.11. 25.13 - 25.11 exceeds the 0.01 tolerance.
            Assert.Equal(25.11m, check.GetProperty("expected").GetDecimal());
            Assert.Equal(.02m, check.GetProperty("delta").GetDecimal());
            Assert.Equal("difference", report.GetProperty("result").GetString());
            var reading = await db.LicenseSeatObservations.SingleAsync(x => x.CustomerId == customer.Id, Token);
            reading.Rows = JsonSerializer.Serialize(StoredSeat.Merge([], start.AddDays(9),
                JsonSerializer.Deserialize<StoredSeat[]>(reading.Rows)!, start));
            reading.ReadAt = start.AddDays(9).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            await db.SaveChangesAsync(Token);
            var retained = JsonSerializer.SerializeToElement(await new PartnerInvoiceReport(db).Reconcile(invoice, Token));
            Assert.Equal("difference", retained.GetProperty("result").GetString());
            var state = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            state.InvoiceNumber = invoice.InvoiceNumber;
            state.ExpectedTotal = 35m;
            await db.SaveChangesAsync(Token);
            var revised = JsonSerializer.SerializeToElement(await new PartnerInvoiceReport(db).Reconcile(invoice, Token));
            Assert.Equal("cannotCheck", revised.GetProperty("result").GetString());
            PartnerInvoiceJob.Reset(state);
            await db.SaveChangesAsync(Token);
            await db.LicenseSeatObservations.Where(x => x.CustomerId == customer.Id).ExecuteDeleteAsync(Token);
            var unknown = JsonSerializer.SerializeToElement(await new PartnerInvoiceReport(db).Reconcile(invoice, Token));
            Assert.Equal("cannotCheck", unknown.GetProperty("result").GetString());
            return true;
        });
    }

    [Fact]
    public async Task Only_closed_complete_months_and_strict_currency_thresholds_generate_alerts()
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var month = Regions.Month.AddMonths(-1);
        await host.UseDatabaseAsync(async db =>
        {
            var state = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            state.CoveredMonths = Enumerable.Range(0, 4).Select(i => month.AddMonths(-i)).ToArray();
            state.LastSuccessAt = DateTimeOffset.UtcNow;
            foreach (var date in state.CoveredMonths)
            {
                var old = new StoredSeat("departed", "ITEM:1", "Item", 10);
                var rows = date == month ? StoredSeat.Merge([], date.AddDays(1), [old], date) : [old];
                db.Add(new LicenseSeatObservation { CustomerId = customer.Id, Month = date, FormatVersion = 1,
                    ReadAt = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), Rows = JsonSerializer.Serialize(rows) });
            }
            foreach (var date in state.CoveredMonths)
            foreach (var currency in new[] { "EUR", "USD" })
            {
                var number = currency + date.Month;
                var amount = date != month ? 200 : currency == "EUR" ? 300.01m : 300m;
                db.Add(new PartnerInvoice { InvoiceNumber = number, Currency = currency, InvoiceDate = date, Complete = true,
                    LineCount = 1, Total = amount, Subtotal = amount });
                db.Add(new PartnerInvoiceLine { InvoiceNumber = number, LineNumber = 1, TenantId = Guid.Parse(customer.TenantId),
                    CustomerId = customer.Id, ChargeType = "new", Subtotal = amount, Total = amount });
            }
            await db.SaveChangesAsync(Token);
            var report = new PartnerInvoiceReport(db);
            var alert = JsonSerializer.SerializeToElement(await report.Unusual(month, Token), JsonSerializerOptions.Web);
            var change = Assert.Single(alert.GetProperty("changes").EnumerateArray());
            Assert.Equal("EUR", change.GetProperty("currency").GetString());
            Assert.Equal(JsonValueKind.Null, change.GetProperty("seats").ValueKind);
            Assert.Equal(100.01m, change.GetProperty("cost").GetProperty("delta").GetDecimal());
            Assert.Equal(100.01m, Assert.Single(change.GetProperty("contributions").EnumerateArray()).GetProperty("delta").GetDecimal());
            Assert.Equal("new", change.GetProperty("lines")[0].GetProperty("chargeType").GetString());
            state.CoveredMonths = state.CoveredMonths[..3];
            await db.SaveChangesAsync(Token);
            Assert.False(JsonSerializer.SerializeToElement(await report.Unusual(month, Token)).GetProperty("complete").GetBoolean());
            return true;
        });
    }
}

public sealed class PartnerInvoiceMigrationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task Off_by_default_prunes_only_before_utc_edge_and_rollback_preserves_other_tables()
    {
        var token = TestContext.Current.CancellationToken;
        var customer = (await host.AddCustomerAsync()).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var state = await db.Set<PartnerInvoiceSync>().SingleAsync(token);
            Assert.False(state.Enabled);
            state.LastMaintenance = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-40);
            state.FailedInvoices = ["FAILED"];
            var edge = Regions.Month.AddMonths(-23);
            foreach (var day in new[] { edge.AddDays(-1), edge })
            {
                var number = "EDGE" + day.Day;
                db.Add(new PartnerInvoice { InvoiceNumber = number, InvoiceDate = day, LineCount = 1 });
                db.Add(new PartnerInvoiceLine { InvoiceNumber = number, LineNumber = 1, TenantId = Guid.Parse(customer.TenantId) });
            }
            await db.SaveChangesAsync(token);
            var job = new PartnerInvoiceJob(db, null!, null!, null!, new AuditService(db), NullLogger<PartnerInvoiceJob>.Instance);
            await job.Retain(DateTimeOffset.UtcNow.AddYears(5), token);
            Assert.Equal(2, await db.Set<PartnerInvoice>().CountAsync(token));
            await job.RunAsync(token);
            Assert.Empty(state.FailedInvoices);
            Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), state.LastMaintenance);
            Assert.Equal(edge, (await db.Set<PartnerInvoice>().SingleAsync(token)).InvoiceDate);
            Assert.Equal(1, await db.Set<PartnerInvoiceLine>().CountAsync(token));
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "billing.partner_invoice.retention").ToArrayAsync(token));
            var previous = db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_AddPartnerInvoices", StringComparison.Ordinal)).Last();
            await db.Database.MigrateAsync(previous, token);
            Assert.True(await db.Customers.AnyAsync(x => x.Id == customer.Id, token));
            await db.Database.MigrateAsync(token);
            Assert.Empty(await db.Set<PartnerInvoice>().ToListAsync(token));
            return true;
        });
    }
}

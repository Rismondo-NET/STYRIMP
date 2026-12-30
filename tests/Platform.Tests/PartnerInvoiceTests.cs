using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class PartnerInvoiceTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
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

    private sealed class Fake(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler, IRuntimeClientSecrets
    {
        public CurrentClientSecret GetCurrent(string key) => new("fake", Guid.Empty);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            request.RequestUri!.Host == "login.microsoftonline.com" ? Task.FromResult(Json(new { access_token = "fake", expires_in = 3600 })) : send(request);
    }
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private Task Run(Fake fake, IPartnerCenterAdapter adapter) => host.UseDatabaseAsync(async db =>
    {
        using var http = new HttpClient(fake, false);
        using var cache = new PartnerCenterTokenCache();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["PartnerCenter:TenantId"] = partner.ToString(), ["PartnerCenter:ClientId"] = Guid.NewGuid().ToString() }).Build();
        await new PartnerInvoiceJob(db, new(http, config, fake, cache), new(() => adapter), config, new AuditService(db)).RunAsync(Token);
        return true;
    });

    private Task Due() => host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
        s.SetProperty(x => x.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1)).SetProperty(x => x.PollAt, (DateTimeOffset?)null)));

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
                items = new[] { new { id = "TEST1", invoiceDate = issued.ToString("yyyy-MM-dd") + "T00:00:00Z", currencyCode = "EUR", totalCharges = 15.74m } } })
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
                    rootDirectory = "https://example.blob.core.windows.net/test", sasToken = "sig=discard-marker", blobCount = 1,
                    blobs = new[] { new { name = "part.gz" } } } });
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip(rows)) };
        });
        await Task.WhenAll(Run(fake, adapter), Run(fake, adapter));
        Assert.Equal(1, posts);
        var pending = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal("running", pending.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(Root + "/sync/run", new { revision = revision + 1 }, Token)).StatusCode);
        await Due();
        await Run(fake, adapter);
        var result = await admin.GetFromJsonAsync<JsonElement>(Root + "/TEST1", Token);
        Assert.Equal(3, result.GetProperty("lines").GetArrayLength());
        // Two separate 8.37 charges and a 1.00 credit give 15.74 before tax.
        Assert.Equal(15.74m, result.GetProperty("invoice").GetProperty("subtotal").GetDecimal());
        var csv = await admin.GetStringAsync(Root + "/TEST1/csv?chargeType=customerCredit", Token);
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
        var start = Regions.Month.AddMonths(-2);
        var end = start.AddMonths(1).AddDays(-1);
        await host.UseDatabaseAsync(async db =>
        {
            var upload = new PriceListUpload { Month = start, Market = "AT", Active = true, RowCount = 1,
                Status = "completed", FileName = "synthetic.csv", Sha256 = new string('a', 64) };
            db.Add(upload);
            db.Add(new PriceListItem { UploadId = upload.Id, RowNumber = 1, Market = "AT", Currency = "EUR",
                ProductId = "ITEM", SkuId = "1", BillingPlan = "MONTHLY", TermDuration = "P1M", Segment = "COMMERCIAL",
                EffectiveStart = start, UnitPrice = 8.379m });
            db.Add(new LicenseSubscription { Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = "seat",
                OfferId = "ITEM:0001", TermDuration = "P1M", BillingCycle = "Monthly", Quantity = 3,
                CommitmentEndAt = end.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) });
            db.Add(new LicenseSeatObservation { CustomerId = customer.Id, Month = start, FormatVersion = 1,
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
            var edge = Regions.Month.AddMonths(-23);
            foreach (var day in new[] { edge.AddDays(-1), edge })
            {
                var number = "EDGE" + day.Day;
                db.Add(new PartnerInvoice { InvoiceNumber = number, InvoiceDate = day, LineCount = 1 });
                db.Add(new PartnerInvoiceLine { InvoiceNumber = number, LineNumber = 1, TenantId = Guid.Parse(customer.TenantId) });
            }
            await db.SaveChangesAsync(token);
            var job = new PartnerInvoiceJob(db, null!, null!, null!, new AuditService(db));
            await job.Retain(DateTimeOffset.UtcNow.AddYears(5), token);
            Assert.Equal(2, await db.Set<PartnerInvoice>().CountAsync(token));
            await job.RunAsync(token);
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

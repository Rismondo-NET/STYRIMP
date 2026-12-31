using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

/// <summary>Invoices whose lines do not add up to the listed amount. All identities and amounts are synthetic.</summary>
public sealed partial class PartnerInvoiceTests
{
    private sealed record Bill(string Number, DateOnly Day, decimal Amount, string Currency = "EUR");

    private static PartnerCenterAdapter ListedBills(Func<Bill[]> bills) => PartnerCenterAdapterTests.CreateWithHandler(request =>
        request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 })
            : Json(new { totalCount = bills().Length, items = bills().Select(b => new { id = b.Number, invoiceDate = b.Day,
                totalCharges = b.Amount, currencyCode = b.Currency, documentType = "invoice", invoiceType = "OneTime" }) }));

    // Every export of any invoice. posted records one entry per export that Microsoft is asked to prepare.
    private Fake Exports(List<string> posted, Func<string, byte[]> file) => new(async request =>
    {
        if (request.Method == HttpMethod.Post)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(Token);
            var number = body.GetProperty("invoiceId").GetString()!;
            posted.Add(number);
            return new(HttpStatusCode.Accepted)
                { Headers = { Location = new Uri("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/" + number) } };
        }
        var name = request.RequestUri!.Segments[^1];
        if (request.RequestUri.Host == "graph.microsoft.com")
            return Json(new { status = "succeeded", resourceLocation = new { partnerTenantId = partner,
                rootDirectory = "https://example.blob.core.windows.net/test/" + name, sasToken = "sig=discard-marker",
                dataFormat = "compressedJSONLines", blobCount = 1, blobs = new[] { new { name = "0.gz" } } } });
        return new(HttpStatusCode.OK) { Content = new ByteArrayContent(file(request.RequestUri.Segments[^2].TrimEnd('/'))) };
    });

    private byte[] File(string number, string tenant, string currency = "EUR", params Charge[] lines) =>
        Zip(string.Concat(lines.Select(x => Line(number, tenant, currency, x))));

    private static Charge Plain(decimal amount) => new(amount, 0, amount);

    // No invoice of another test may stay: the status lists every stored mismatch.
    private async Task Fresh()
    {
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<PartnerInvoiceLine>().ExecuteDeleteAsync(Token);
            await db.Set<PartnerInvoice>().ExecuteDeleteAsync(Token);
            await db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSuccessAt, (DateTimeOffset?)null)
                .SetProperty(x => x.Problem, (string?)null).SetProperty(x => x.CoveredMonths, Array.Empty<DateOnly>()), Token);
            return true;
        });
        await ConfigureImport(true);
    }

    private async Task Done()
    {
        await ConfigureImport(false);
        await host.UseDatabaseAsync(async db =>
        {
            await db.Set<PartnerInvoiceLine>().ExecuteDeleteAsync(Token);
            await db.Set<PartnerInvoice>().ExecuteDeleteAsync(Token);
            await db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Problem, (string?)null), Token);
            return true;
        });
    }

    // The daily maintenance releases every held and failed invoice.
    private async Task NextDay(Fake fake, IPartnerCenterAdapter adapter)
    {
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.LastMaintenance, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)), Token));
        await Tick(fake, adapter);
    }

    private Task<PartnerInvoice> Stored(string number) =>
        host.UseDatabaseAsync(db => db.Set<PartnerInvoice>().AsNoTracking().SingleAsync(x => x.InvoiceNumber == number, Token));

    private async Task<(HttpClient Client, IAsyncDisposable Api)> AdminWithJobs()
    {
        var original = await host.AddPartnerAsync();
        var api = host.Factory.WithWebHostBuilder(_ => { });
        api.Services.GetRequiredService<IConfiguration>()["Hangfire:ServerEnabled"] = "true";
        var admin = api.CreateClient();
        admin.DefaultRequestHeaders.Authorization = original.DefaultRequestHeaders.Authorization;
        return (admin, api);
    }

    private static async Task<(string State, string Reason, string Next)> InvoiceConnection(HttpClient admin)
    {
        var report = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/connection-status", Token);
        var row = report.GetProperty("rows").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "Microsoft invoices")
            .GetProperty("status");
        return (row.GetProperty("state").GetString()!, row.GetProperty("reason").GetString()!, row.GetProperty("nextStep").GetString()!);
    }

    // What a version without listed_amount reads: an invoice is verified when complete is true.
    private static async Task<(bool Complete, string? Matched)> OldView(PlatformDbContext db, string number)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT complete, matched_amount FROM partner_invoices WHERE invoice_number = @number";
        var parameter = command.CreateParameter();
        (parameter.ParameterName, parameter.Value) = ("number", number);
        command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        return (reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    [Theory]
    [InlineData("ABOVE", "20.01", "20", "0", "total", "0.01")]
    [InlineData("BELOW", "19.99", "20", "0", "total", "-0.01")]
    [InlineData("LARGE", "5000", "20", "0", "total", "4980")]
    [InlineData("CREDIT", "-3.61", "-3", "-0.60", "total", "-0.01")]
    [InlineData("ZERO-LISTED", "0", "0.01", "0", "total", "-0.01")]
    [InlineData("ZERO-LINES", "0.01", "0", "0", "total", "0.01")]
    [InlineData("PRETAX", "19.99", "20", "2.01", "subtotal", "-0.01")]
    public async Task A_mismatch_is_stored_as_not_verified_with_the_exact_difference(
        string number, string listedText, string subtotalText, string taxText, string compared, string differenceText)
    {
        static decimal Value(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var (listed, subtotal, tax, difference) = (Value(listedText), Value(subtotalText), Value(taxText), Value(differenceText));
        var month = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", new Charge(subtotal, tax, subtotal + tax)));
        using var adapter = ListedBills(() => [new(number, month, listed)]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        await Tick(fake, adapter);
        await Tick(fake, adapter);

        var invoice = await Stored(number);
        Assert.Equal((false, (string?)null, (decimal?)listed, 1), (invoice.Complete, invoice.MatchedAmount, invoice.ListedAmount, invoice.LineCount));
        Assert.Equal((compared, (decimal?)difference), (invoice.ComparedSum, invoice.Difference));
        Assert.Equal(compared == "total" ? subtotal + tax : subtotal, invoice.LineSum);
        Assert.Equal((false, (string?)null), await host.UseDatabaseAsync(db => OldView(db, number)));
        var state = await ImportState();
        Assert.Null(state.Problem);
        Assert.Null(state.LastSuccessAt);
        Assert.Equal("~" + number, Assert.Single(state.FailedInvoices));

        // The list check that follows downloads nothing, reports no failure and keeps the month open.
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        state = await ImportState();
        Assert.Single(posted);
        Assert.Null(state.Problem);
        Assert.NotNull(state.LastSuccessAt);
        Assert.DoesNotContain(month, state.CoveredMonths);

        var sync = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal("ok", sync.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, sync.GetProperty("problem").ValueKind);
        var shown = Assert.Single(sync.GetProperty("mismatches").EnumerateArray());
        Assert.Equal((number, "EUR", listed, difference), (shown.GetProperty("invoiceNumber").GetString(), shown.GetProperty("currency").GetString(),
            shown.GetProperty("listedAmount").GetDecimal(), shown.GetProperty("difference").GetDecimal()));
        var row = Assert.Single((await admin.GetFromJsonAsync<JsonElement>(Root, Token)).EnumerateArray());
        Assert.False(row.GetProperty("complete").GetBoolean());
        Assert.Equal((listed, difference, compared), (row.GetProperty("listedAmount").GetDecimal(),
            row.GetProperty("difference").GetDecimal(), row.GetProperty("comparedSum").GetString()));
        var report = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{number}/reconciliation", Token);
        var check = report.GetProperty("customers")[0].GetProperty("subscriptions")[0];
        Assert.Equal("cannotCheck", report.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, check.GetProperty("expected").ValueKind);

        var connection = await InvoiceConnection(admin);
        Assert.Equal("Not verified", connection.State);
        Assert.StartsWith("1 invoice is not verified. Difference: ", connection.Reason);
        Assert.EndsWith(" EUR.", connection.Reason);
        Assert.DoesNotContain(number, connection.Reason + connection.Next);
        Assert.Equal("Open Microsoft invoices and compare with Partner Center. STYRIMP checks it again automatically.", connection.Next);

        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.Where(x => x.Action == "billing.partner_invoice.unverified")
            .OrderByDescending(x => x.CreatedAt).Select(x => x.Detail!).FirstAsync(Token));
        using var detail = JsonDocument.Parse(audit);
        Assert.Equal("amountMismatch", detail.RootElement.GetProperty("outcome").GetString());
        Assert.False(detail.RootElement.GetProperty("Complete").GetBoolean());
        Assert.Equal(3, detail.RootElement.EnumerateObject().Count());

        // Once a day, as a refused import was.
        await NextDay(fake, adapter);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.Equal(2, posted.Count);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceLine>().CountAsync(x => x.InvoiceNumber == number, Token)));
        await Done();
    }

    [Theory]
    [InlineData("next day")]
    [InlineData("check now")]
    [InlineData("one invoice")]
    public async Task A_mismatch_becomes_verified_when_a_later_import_adds_up(string retry)
    {
        const string number = "LATER";
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        var lines = 19.99m;
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", Plain(lines)));
        using var adapter = ListedBills(() => [new(number, day, 20m)]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.Equal(.01m, (await Stored(number)).Difference);

        // An import by number compares with the stored listed amount again.
        lines = retry == "one invoice" ? 19.98m : 20m;
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-2)), Token));
        var revision = (await ImportState()).Revision;
        if (retry == "next day") await NextDay(fake, adapter);
        else
        {
            object body = retry == "check now" ? new { revision } : new { revision, invoiceNumber = number, invoiceDate = day };
            Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsJsonAsync(Root + "/sync/run", body, Token)).StatusCode);
            await Tick(fake, adapter);
        }
        await Tick(fake, adapter);
        if (retry == "one invoice")
        {
            Assert.Equal(.02m, (await Stored(number)).Difference);
            lines = 20m;
            await NextDay(fake, adapter);
            await Tick(fake, adapter);
        }

        var invoice = await Stored(number);
        Assert.Equal((true, "total", (decimal?)null, (decimal?)null, 20m),
            (invoice.Complete, invoice.MatchedAmount, invoice.ListedAmount, invoice.Difference, invoice.Total));
        Assert.Empty((await ImportState()).FailedInvoices);
        await Tick(fake, adapter);
        var state = await ImportState();
        Assert.Null(state.Problem);
        Assert.Contains(day, state.CoveredMonths);
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token)).GetProperty("mismatches").EnumerateArray());
        Assert.Equal("Working", (await InvoiceConnection(admin)).State);
        await Done();
    }

    [Fact]
    public async Task A_changed_listing_updates_the_difference_without_another_download()
    {
        const string number = "RELISTED";
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", Plain(12), Plain(8)));
        var listing = new Bill(number, day, 20m);
        using var adapter = ListedBills(() => [listing]);
        await Fresh();
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.True((await Stored(number)).Complete);
        Assert.Contains(day, (await ImportState()).CoveredMonths);
        Assert.Single(posted);

        // Verified, then listed with another amount: shown at once, then read again.
        listing = listing with { Amount = 20.01m };
        await Tick(fake, adapter);
        var invoice = await Stored(number);
        Assert.Equal((false, (string?)null, (decimal?)20.01m, (decimal?).01m), (invoice.Complete, invoice.MatchedAmount, invoice.ListedAmount, invoice.Difference));
        Assert.DoesNotContain(day, (await ImportState()).CoveredMonths);
        await Tick(fake, adapter);
        invoice = await Stored(number);
        Assert.Equal((false, (decimal?)20.01m, 2), (invoice.Complete, invoice.ListedAmount, invoice.LineCount));
        Assert.Equal(2, posted.Count);

        // Still different: only the stored difference changes.
        listing = listing with { Amount = 20.02m };
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.Equal(.02m, (await Stored(number)).Difference);
        Assert.Equal(2, posted.Count);
        Assert.Null((await ImportState()).Problem);
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(x => x.Action == "billing.partner_invoice.relisted", Token)));

        // Now it equals the stored lines: read again at once and verified.
        listing = listing with { Amount = 20m };
        await Tick(fake, adapter);
        invoice = await Stored(number);
        Assert.Equal((false, (decimal?)null), (invoice.Complete, invoice.ListedAmount));
        await Tick(fake, adapter);
        invoice = await Stored(number);
        Assert.Equal((true, (decimal?)null), (invoice.Complete, invoice.ListedAmount));
        Assert.Equal(3, posted.Count);
        await Done();
    }

    [Fact]
    public async Task Two_currencies_keep_their_own_differences_and_a_changed_currency_is_never_compared()
    {
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, number => File(number, customer.TenantId, number == "CUR-EUR" ? "EUR" : "USD", Plain(10)));
        Bill[] listing = [new("CUR-EUR", day, 10.01m), new("CUR-USD", day, 7m, "USD")];
        using var adapter = ListedBills(() => listing);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        for (var i = 0; i < 6; i++) await Tick(fake, adapter);
        Assert.Equal(["CUR-EUR", "CUR-USD"], posted);
        var sync = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal([("EUR", .01m), ("USD", -3m)], sync.GetProperty("mismatches").EnumerateArray()
            .Select(x => (x.GetProperty("currency").GetString()!, x.GetProperty("difference").GetDecimal())));
        var connection = await InvoiceConnection(admin);
        Assert.Equal("Not verified", connection.State);
        Assert.Equal("2 invoices are not verified. Differences: 0,01 EUR; -3,00 USD.", connection.Reason);
        Assert.DoesNotContain("2,99", connection.Reason);

        listing = [listing[0], listing[1] with { Currency = "EUR" }];
        await Tick(fake, adapter);
        var changed = await Stored("CUR-USD");
        Assert.Equal((false, "USD", (decimal?)null, (decimal?)null), (changed.Complete, changed.Currency, changed.ListedAmount, changed.Difference));
        Assert.Equal(.01m, (await Stored("CUR-EUR")).Difference);
        Assert.Equal(2, posted.Count);
        await Done();
    }

    [Fact]
    public async Task A_real_failure_stays_visible_beside_a_mismatch()
    {
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        var damaged = false;
        using var fake = Exports(posted, number => number == "B-BROKEN" || damaged
            ? File(number, customer.TenantId, "EUR", Plain(10))[..^3]
            : File(number, customer.TenantId, "EUR", Plain(10)));
        using var adapter = ListedBills(() => [new("A-DIFFERENT", day, 11m), new("B-BROKEN", day, 10m)]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        for (var i = 0; i < 4; i++) await Tick(fake, adapter);
        var sync = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal(("failed", "file-damaged"), (sync.GetProperty("state").GetString(), sync.GetProperty("reason").GetString()));
        Assert.Single(sync.GetProperty("mismatches").EnumerateArray());
        await Tick(fake, adapter);
        Assert.Equal("incomplete:file-damaged", (await ImportState()).Problem);
        var connection = await InvoiceConnection(admin);
        Assert.Equal("Needs attention", connection.State);
        Assert.Contains("could not import", connection.Reason);
        Assert.Contains("1 invoice is not verified. Difference: 1,00 EUR.", connection.Reason);

        // The same invoice fails the next day. Its stored difference and the failure both stay.
        damaged = true;
        await NextDay(fake, adapter);
        for (var i = 0; i < 4; i++) await Tick(fake, adapter);
        Assert.Equal(1m, (await Stored("A-DIFFERENT")).Difference);
        Assert.Contains("A-DIFFERENT", (await ImportState()).FailedInvoices);
        Assert.Equal("incomplete:file-damaged", (await ImportState()).Problem);
        await Done();
    }

    [Theory]
    [InlineData("currency")]
    [InlineData("number")]
    [InlineData("field")]
    [InlineData("json")]
    [InlineData("empty")]
    [InlineData("damaged")]
    [InlineData("oversized")]
    [InlineData("implausible")]
    public async Task Anything_but_an_amount_difference_stays_refused(string fault)
    {
        var number = "REFUSED-" + fault;
        var tenant = Guid.NewGuid().ToString();
        var good = File(number, tenant, "EUR", Plain(10));
        var line = Line(number, tenant, "EUR", Plain(10));
        byte[] second = fault switch
        {
            "currency" => File(number, tenant, "USD", Plain(10)),
            "number" => File("OTHER", tenant, "EUR", Plain(10)),
            "field" => Zip(line.Replace("\"Subtotal\":10,", "")),
            "json" => Zip(line + "{"),
            "empty" => Zip(" \n"),
            "damaged" => good[..^3],
            "oversized" => Zip(new string(' ', 256 * 1024 + 1)),
            _ => good
        };
        await Fresh();
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            var request = new PartnerInvoiceSync { InvoiceNumber = number, InvoiceDate = Regions.Month, Currency = "EUR",
                Revision = sync.Revision, ExpectedTotal = fault == "implausible" ? 100000000000000000000m : 999m };
            await Assert.ThrowsAnyAsync<Exception>(() => new PartnerInvoiceImport(db, new AuditService(db))
                .Publish([new MemoryStream(good), new MemoryStream(second)], partner, request, Token));
            Assert.False(await db.Set<PartnerInvoice>().AsNoTracking().AnyAsync(Token));
            return true;
        });
        await Done();
    }

    [Fact]
    public async Task A_mismatch_never_replaces_verified_lines_or_removes_stored_lines()
    {
        const string number = "KEEP";
        var tenant = Guid.NewGuid().ToString();
        await Fresh();
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            var importer = new PartnerInvoiceImport(db, new AuditService(db));
            async Task Publish(decimal listed, params Charge[] lines)
            {
                db.ChangeTracker.Clear();
                await importer.Publish([new MemoryStream(File(number, tenant, "EUR", lines))], partner, new PartnerInvoiceSync
                    { InvoiceNumber = number, InvoiceDate = Regions.Month, Currency = "EUR", Revision = sync.Revision, ExpectedTotal = listed }, Token);
            }
            Task<PartnerInvoice> Row() => db.Set<PartnerInvoice>().AsNoTracking().SingleAsync(x => x.InvoiceNumber == number, Token);

            await Publish(20, Plain(10), Plain(10));
            var refused = await Assert.ThrowsAsync<SyncProblem>(() => Publish(20, Plain(10), Plain(9)));
            Assert.Equal("invoice-total.medium.several", refused.Reason);
            Assert.Equal((true, (decimal?)null, 20m), ((await Row()).Complete, (await Row()).ListedAmount, (await Row()).Total));

            await db.Set<PartnerInvoice>().ExecuteDeleteAsync(Token);
            await Publish(21, Plain(10), Plain(10));
            Assert.Equal("invoice-total.medium.one", (await Assert.ThrowsAsync<SyncProblem>(() => Publish(21, Plain(20.5m)))).Reason);
            Assert.Equal((2, (decimal?)1m), ((await Row()).LineCount, (await Row()).Difference));
            return true;
        });
        await Done();
    }

    // The stored combinations. A version without listed_amount reads only the first two columns.
    [Theory]
    [InlineData(true, "total", null, null, false)]
    [InlineData(true, "subtotal", null, null, false)]
    [InlineData(false, null, null, null, false)]
    [InlineData(false, null, 11, 1, true)]
    public async Task Each_stored_combination_reads_the_same_way_before_and_after_a_downgrade(
        bool complete, string? matched, int? listed, int? difference, bool mismatch)
    {
        var day = Regions.Month.AddMonths(-1);
        await Fresh();
        await host.UseDatabaseAsync(async db =>
        {
            db.Add(new PartnerInvoice { InvoiceNumber = "COMBINATION", InvoiceDate = day, Currency = "EUR", Complete = complete,
                MatchedAmount = matched, ListedAmount = listed, Subtotal = 10, Total = 10, LineCount = 1 });
            await db.SaveChangesAsync(Token);
            Assert.Equal((complete, matched), await OldView(db, "COMBINATION"));
            return true;
        });
        Assert.Equal((decimal?)difference, (await Stored("COMBINATION")).Difference);
        var admin = await host.AddPartnerAsync();
        var sync = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal(mismatch ? 1 : 0, sync.GetProperty("mismatches").GetArrayLength());
        await Done();
    }

    [Fact]
    public async Task A_mismatch_stays_out_of_history_end_of_service_and_unusual_costs()
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var earlier = Regions.Month.AddMonths(-2);
        var later = Regions.Month.AddMonths(-1);
        await Fresh();
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            foreach (var (number, day, currency, listed, amount) in new[]
            {
                ("OUT-VERIFIED", earlier, "EUR", 100m, 100m), ("OUT-BESIDE", earlier, "EUR", 1m, 5000m),
                ("OUT-ALONE", later, "EUR", 1m, 7000m), ("OUT-DOLLAR", later, "USD", 1m, 8000m)
            })
            {
                db.ChangeTracker.Clear();
                await new PartnerInvoiceImport(db, new AuditService(db)).Publish(
                    [new MemoryStream(File(number, customer.TenantId, currency, Plain(amount)))], partner, new PartnerInvoiceSync
                    { InvoiceNumber = number, InvoiceDate = day, Currency = currency, Revision = sync.Revision, ExpectedTotal = listed }, Token);
            }
            db.ChangeTracker.Clear();
            sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            sync.CoveredMonths = Enumerable.Range(0, 4).Select(i => later.AddMonths(-i)).ToArray();
            sync.LastSuccessAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(Token);
            var unusual = JsonSerializer.SerializeToElement(await new PartnerInvoiceReport(db).Unusual(later, Token), JsonSerializerOptions.Web);
            Assert.True(unusual.GetProperty("complete").GetBoolean());
            Assert.Empty(unusual.GetProperty("changes").EnumerateArray());
            return true;
        });
        var admin = await host.AddPartnerAsync();
        var history = await admin.GetFromJsonAsync<JsonElement>(
            $"{Root}/customers/{customer.Id}/history?from={earlier:yyyy-MM}&to={later:yyyy-MM}", Token);
        var month = history.GetProperty("months").EnumerateArray().Single(x => x.GetProperty("month").GetString() == later.ToString("yyyy-MM"));
        Assert.Equal(("unverified", 2), (month.GetProperty("state").GetString(), month.GetProperty("unverified").GetInt32()));
        Assert.Empty(month.GetProperty("currencies").EnumerateArray());
        Assert.Empty(history.GetProperty("rows").EnumerateArray());
        Assert.Empty(history.GetProperty("totals").EnumerateArray());
        var end = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{customer.Id}/end-service", Token);
        Assert.Equal(1, end.GetProperty("invoices").GetInt32());
        await Done();
    }
}

public sealed class PartnerInvoiceDowngradeTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task An_older_schema_keeps_a_mismatch_unverified()
    {
        var token = TestContext.Current.CancellationToken;
        await host.UseDatabaseAsync(async db =>
        {
            db.Add(new PartnerInvoice { InvoiceNumber = "OLDER", InvoiceDate = Regions.Month, Currency = "EUR",
                ListedAmount = 11, Subtotal = 10, Total = 10, LineCount = 1 });
            await db.SaveChangesAsync(token);
            var previous = db.Database.GetMigrations()
                .TakeWhile(m => !m.EndsWith("_AddMicrosoft365RunsAndLicenseNotices", StringComparison.Ordinal)).Last();
            await db.Database.MigrateAsync(previous, token);
            Assert.False(await db.Database.SqlQuery<bool>(
                $"""SELECT complete OR matched_amount IS NOT NULL AS "Value" FROM partner_invoices WHERE invoice_number = 'OLDER'""")
                .SingleAsync(token));
            await db.Database.MigrateAsync(token);
            db.ChangeTracker.Clear();
            var upgraded = await db.Set<PartnerInvoice>().SingleAsync(x => x.InvoiceNumber == "OLDER", token);
            Assert.False(upgraded.Complete);
            Assert.Null(upgraded.Difference);
            return true;
        });
    }
}

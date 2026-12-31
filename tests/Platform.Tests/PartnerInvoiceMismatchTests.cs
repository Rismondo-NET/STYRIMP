using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

/// <summary>Invoices whose lines do not add up to the listed amount. All identities and amounts are synthetic.</summary>
public sealed partial class PartnerInvoiceTests
{
    private sealed record Bill(string Number, DateOnly Day, decimal Amount, string Currency = "EUR",
        string Document = "invoice", string? Voids = null);

    private static PartnerCenterAdapter ListedBills(Func<Bill[]> bills) => PartnerCenterAdapterTests.CreateWithHandler(request =>
        request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 })
            : Json(new { totalCount = bills().Length, items = bills().Select(b => new { id = b.Number, invoiceDate = b.Day,
                totalCharges = b.Amount, currencyCode = b.Currency, documentType = b.Document, amendsOf = b.Voids, invoiceType = "OneTime" }) }));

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
        Assert.Equal((compared, differenceText), (invoice.ComparedSum, invoice.Difference));
        Assert.Equal(compared == "total" ? subtotal + tax : subtotal, Value(invoice.LineSum!));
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
            Value(shown.GetProperty("listedAmount").GetString()!), Value(shown.GetProperty("difference").GetString()!)));
        var row = Assert.Single((await admin.GetFromJsonAsync<JsonElement>(Root, Token)).EnumerateArray());
        Assert.False(row.GetProperty("complete").GetBoolean());
        Assert.Equal((listed, differenceText, compared), (Value(row.GetProperty("listedAmount").GetString()!),
            row.GetProperty("difference").GetString(), row.GetProperty("comparedSum").GetString()));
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
        Assert.Equal("0.01", (await Stored(number)).Difference);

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
            // The export changed, but only one that adds up replaces the stored lines.
            Assert.Equal(("0.01", 19.99m), ((await Stored(number)).Difference, (await Stored(number)).Total));
            lines = 20m;
            await NextDay(fake, adapter);
            await Tick(fake, adapter);
        }

        var invoice = await Stored(number);
        Assert.Equal((true, "total", (decimal?)null, (string?)null, 20m),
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
        // The matched amount stays beside the listed one: these lines were verified.
        Assert.Equal((false, "total", (decimal?)20.01m, "0.01"), (invoice.Complete, invoice.MatchedAmount, invoice.ListedAmount, invoice.Difference));
        Assert.DoesNotContain(day, (await ImportState()).CoveredMonths);
        await Tick(fake, adapter);
        invoice = await Stored(number);
        Assert.Equal((false, (decimal?)20.01m, 2), (invoice.Complete, invoice.ListedAmount, invoice.LineCount));
        Assert.Equal(2, posted.Count);

        // Still different: only the stored difference changes.
        listing = listing with { Amount = 20.02m };
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.Equal("0.02", (await Stored(number)).Difference);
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
        Assert.Equal([("EUR", "0.01"), ("USD", "-3")], sync.GetProperty("mismatches").EnumerateArray()
            .Select(x => (x.GetProperty("currency").GetString()!, x.GetProperty("difference").GetString()!)));
        var connection = await InvoiceConnection(admin);
        Assert.Equal("Not verified", connection.State);
        Assert.Equal("2 invoices are not verified. Differences: 0,01 EUR; -3,00 USD.", connection.Reason);
        Assert.DoesNotContain("2,99", connection.Reason);

        listing = [listing[0], listing[1] with { Currency = "EUR" }];
        await Tick(fake, adapter);
        var changed = await Stored("CUR-USD");
        Assert.Equal((false, "USD", (decimal?)null, (string?)null), (changed.Complete, changed.Currency, changed.ListedAmount, changed.Difference));
        Assert.Equal("0.01", (await Stored("CUR-EUR")).Difference);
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
        Assert.Equal("1", (await Stored("A-DIFFERENT")).Difference);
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
            async Task Publish(decimal? listed, params Charge[] lines)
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
            // A later export that does not add up brings only the listed amount up to date.
            await Publish(22, Plain(20.5m));
            Assert.Equal((2, "2"), ((await Row()).LineCount, (await Row()).Difference));
            // Without a listed amount nothing can show that new lines are right.
            Assert.Equal("replacement", (await Assert.ThrowsAsync<SyncProblem>(() => Publish(null, Plain(20.5m)))).Reason);
            Assert.Equal((2, "2"), ((await Row()).LineCount, (await Row()).Difference));
            return true;
        });
        await Done();
    }

    private Task<decimal[]> Amounts(string number) => host.UseDatabaseAsync(db => db.Set<PartnerInvoiceLine>().AsNoTracking()
        .Where(x => x.InvoiceNumber == number).OrderBy(x => x.LineNumber).Select(x => x.Subtotal).ToArrayAsync(Token));

    private async Task<HttpStatusCode> ImportByNumber(HttpClient admin, string number, DateOnly day)
    {
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-2)), Token));
        var revision = (await ImportState()).Revision;
        using var response = await admin.PostAsJsonAsync(Root + "/sync/run", new { revision, invoiceNumber = number, invoiceDate = day }, Token);
        return response.StatusCode;
    }

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

    [Fact]
    public async Task Verified_lines_are_kept_until_an_export_adds_up_to_the_new_listing()
    {
        const string number = "KEPT";
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        decimal[] export = [12, 8];
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", export.Select(Plain).ToArray()));
        var listing = new Bill(number, day, 20m);
        using var adapter = ListedBills(() => [listing]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        var verifiedAt = (await Stored(number)).ImportedAt;
        Assert.True((await Stored(number)).Complete);

        // Listed with another amount, and the newer export has other lines that do not add up to it.
        (listing, export) = (listing with { Amount = 21m }, [11, 8]);
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        Assert.Equal([12m, 8m], await Amounts(number));
        var invoice = await Stored(number);
        Assert.Equal((false, 20m, verifiedAt), (invoice.Complete, invoice.Total, invoice.ImportedAt));
        Assert.False((await host.UseDatabaseAsync(db => OldView(db, number))).Complete);
        Assert.Equal(2, posted.Count);
        Assert.Null((await ImportState()).Problem);
        var detail = (await admin.GetFromJsonAsync<JsonElement>($"{Root}/{number}", Token)).GetProperty("invoice");
        Assert.Equal((true, "21", "20", "1"), (detail.GetProperty("wasVerified").GetBoolean(),
            Text(detail, "listedAmount"), Text(detail, "lineSum"), Text(detail, "difference")));
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("matchedAmount").ValueKind);
        var report = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{number}/reconciliation", Token);
        Assert.Equal("cannotCheck", report.GetProperty("result").GetString());

        // Another amount: only the difference follows.
        listing = listing with { Amount = 22m };
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        detail = (await admin.GetFromJsonAsync<JsonElement>($"{Root}/{number}", Token)).GetProperty("invoice");
        Assert.Equal(("22", "2"), (Text(detail, "listedAmount"), Text(detail, "difference")));
        Assert.Equal(2, posted.Count);

        // The daily retry and an import by number keep the lines too.
        await NextDay(fake, adapter);
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.Equal(HttpStatusCode.Accepted, await ImportByNumber(admin, number, day));
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.Equal(4, posted.Count);
        Assert.Equal([12m, 8m], await Amounts(number));
        Assert.Null((await ImportState()).Problem);

        // An export that adds up replaces them.
        export = [12, 10];
        await NextDay(fake, adapter);
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.Equal([12m, 10m], await Amounts(number));
        invoice = await Stored(number);
        Assert.Equal((true, "total", (decimal?)null), (invoice.Complete, invoice.MatchedAmount, invoice.ListedAmount));
        await Done();
    }

    [Fact]
    public async Task Verified_lines_are_kept_when_the_listing_moves_to_another_currency_or_back()
    {
        const string number = "KEPT-CURRENCY";
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        var currency = "EUR";
        decimal[] export = [12, 8];
        using var fake = Exports(posted, _ => File(number, customer.TenantId, currency, export.Select(Plain).ToArray()));
        var listing = new Bill(number, day, 20m);
        using var adapter = ListedBills(() => [listing]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);

        (listing, currency, export) = (listing with { Amount = 21m, Currency = "USD" }, "USD", [11, 8]);
        for (var i = 0; i < 4; i++) await Tick(fake, adapter);
        Assert.Equal([12m, 8m], await Amounts(number));
        // Nothing is compared across currencies, and keeping the lines is not a failure.
        Assert.Null((await ImportState()).Problem);
        var row = Assert.Single((await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token)).GetProperty("mismatches").EnumerateArray());
        Assert.Equal(("EUR", "20"), (Text(row, "currency"), Text(row, "lineSum")));
        Assert.Equal(JsonValueKind.Null, row.GetProperty("difference").ValueKind);
        // Without an amount to compare with, an import by number could only replace the verified lines.
        Assert.Equal(HttpStatusCode.Conflict, await ImportByNumber(admin, number, day));

        // Microsoft goes back. The next read adds up and verifies.
        (listing, currency, export) = (listing with { Amount = 20m, Currency = "EUR" }, "EUR", [12, 8]);
        await NextDay(fake, adapter);
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.True((await Stored(number)).Complete);
        await Done();
    }

    [Fact]
    public async Task Lines_cleared_by_an_earlier_version_survive_every_export_that_does_not_add_up()
    {
        const string number = "EARLIER";
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        decimal[] export = [12, 8];
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", export.Select(Plain).ToArray()));
        var listing = new Bill(number, day, 20m);
        using var adapter = ListedBills(() => [listing]);
        await Fresh();
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        // Version 0.4.20 cleared both marks when the list changed. Those lines were verified.
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoice>().ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Complete, false).SetProperty(x => x.MatchedAmount, (string?)null), Token));

        listing = listing with { Amount = 21m };
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        Assert.Equal([12m, 8m], await Amounts(number));
        Assert.Equal((21m, "1"), ((await Stored(number)).ListedAmount, (await Stored(number)).Difference));

        // The second export finds the row looking like any stored mismatch. It still keeps the lines.
        export = [11, 8];
        await NextDay(fake, adapter);
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.Equal(3, posted.Count);
        Assert.Equal([12m, 8m], await Amounts(number));
        Assert.Equal((false, "1"), ((await Stored(number)).Complete, (await Stored(number)).Difference));
        await Done();
    }

    [Fact]
    public async Task Three_exports_that_do_not_add_up_keep_the_first_lines_until_one_does()
    {
        const string number = "THREE";
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        decimal[] export = [12, 8];
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", export.Select(Plain).ToArray()));
        using var adapter = ListedBills(() => [new(number, day, 25m)]);
        await Fresh();
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        var first = await Stored(number);
        Assert.Equal((false, "5"), (first.Complete, first.Difference));

        foreach (var later in new decimal[][] { [12, 9], [13, 9, 1] })
        {
            export = later;
            await NextDay(fake, adapter);
            for (var i = 0; i < 2; i++) await Tick(fake, adapter);
            Assert.Equal([12m, 8m], await Amounts(number));
            Assert.Equal((false, "5", first.ImportedAt),
                ((await Stored(number)).Complete, (await Stored(number)).Difference, (await Stored(number)).ImportedAt));
            Assert.Null((await ImportState()).Problem);
        }
        Assert.Equal(3, posted.Count);

        export = [12, 13];
        await NextDay(fake, adapter);
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.Equal([12m, 13m], await Amounts(number));
        Assert.Equal((true, (decimal?)null), ((await Stored(number)).Complete, (await Stored(number)).ListedAmount));
        await Done();
    }

    [Fact]
    public async Task Lines_imported_without_a_listed_amount_are_not_replaced_by_another_import_by_number()
    {
        const string number = "UNLISTED";
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", Plain(10)));
        using var adapter = ListedBills(() => []);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        Assert.Equal(HttpStatusCode.Accepted, await ImportByNumber(admin, number, day));
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.False((await Stored(number)).Complete);

        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-2)), Token));
        using var refused = await admin.PostAsJsonAsync(Root + "/sync/run",
            new { revision = (await ImportState()).Revision, invoiceNumber = number, invoiceDate = day }, Token);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Choose Check now", await refused.Content.ReadAsStringAsync(Token));
        Assert.Single(posted);
        await Done();
    }

    [Fact]
    public async Task An_export_that_spells_the_listed_number_with_another_case_is_accepted()
    {
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, _ => File("Case-1", customer.TenantId, "EUR", Plain(10)));
        using var adapter = ListedBills(() => [new("CASE-1", day, 10m)]);
        await Fresh();
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        Assert.Null((await ImportState()).Problem);
        Assert.True((await Stored("CASE-1")).Complete);
        Assert.Equal([10m], await Amounts("CASE-1"));
        await Done();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_second_spelling_is_counted_once_before_and_after_the_list_check(bool bothVerified)
    {
        var customer = (await host.AddCustomerAsync()).Customer;
        var day = Regions.Month.AddMonths(-1);
        var posted = new List<string>();
        using var fake = Exports(posted, _ => throw new InvalidOperationException());
        using var adapter = ListedBills(() => [new("BASE", day.AddMonths(-1), 5m), new("CASE-1", day, 10m)]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        // Two rows for one number, as version 0.4.20 could store them. The newer verified one counts.
        await Seed("BASE", day.AddMonths(-1), null, 5, true, DateTimeOffset.UtcNow);
        await Seed("Case-1", day, customer, 10, bothVerified, DateTimeOffset.UtcNow.AddDays(-2));
        await Seed("CASE-1", day, customer, 10, true, DateTimeOffset.UtcNow.AddDays(-1));

        async Task CountedOnce()
        {
            var history = await admin.GetFromJsonAsync<JsonElement>(
                $"{Root}/customers/{customer.Id}/history?from={day.AddMonths(-1):yyyy-MM}&to={day:yyyy-MM}", Token);
            Assert.Equal(10m, history.GetProperty("totals")[0].GetProperty("to").GetDecimal());
            var month = history.GetProperty("months").EnumerateArray().Single(x => x.GetProperty("month").GetString() == $"{day:yyyy-MM}");
            Assert.Equal((1, 0), (month.GetProperty("invoices").GetInt32(), month.GetProperty("unverified").GetInt32()));
            var end = await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{customer.Id}/end-service", Token);
            Assert.Equal(1, end.GetProperty("invoices").GetInt32());

            var rows = (await admin.GetFromJsonAsync<JsonElement>(Root, Token)).EnumerateArray()
                .ToDictionary(x => x.GetProperty("invoiceNumber").GetString()!, x => x.GetProperty("copyOf").GetString());
            Assert.Equal(("CASE-1", null, null), (rows["Case-1"], rows["CASE-1"], rows["BASE"]));
            var detail = await admin.GetFromJsonAsync<JsonElement>(Root + "/Case-1", Token);
            Assert.Equal("CASE-1", detail.GetProperty("invoice").GetProperty("copyOf").GetString());
            var report = await admin.GetFromJsonAsync<JsonElement>(Root + "/Case-1/reconciliation", Token);
            Assert.Equal(("cannotCheck", "This is a second copy of invoice CASE-1 and is not counted."),
                (report.GetProperty("result").GetString(), report.GetProperty("reason").GetString()));
            Assert.Empty((await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token)).GetProperty("mismatches").EnumerateArray());
            Assert.DoesNotContain("not verified", (await InvoiceConnection(admin)).Reason);
        }

        await CountedOnce();
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        await CountedOnce();

        var extra = await Stored("Case-1");
        Assert.Equal((false, (string?)null, (decimal?)null), (extra.Complete, extra.MatchedAmount, extra.ListedAmount));
        Assert.Equal([10m], await Amounts("Case-1"));
        Assert.True((await Stored("CASE-1")).Complete);
        var state = await ImportState();
        Assert.Null(state.Problem);
        Assert.Contains(day, state.CoveredMonths);
        Assert.Empty(posted);
        await Done();
    }

    private Task Seed(string number, DateOnly day, Customer? customer, decimal amount, bool complete, DateTimeOffset imported) =>
        host.UseDatabaseAsync(async db =>
        {
            db.Add(new PartnerInvoice { InvoiceNumber = number, InvoiceDate = day, Currency = "EUR", LineCount = 1, Subtotal = amount,
                Total = amount, Complete = complete, MatchedAmount = "total", ImportedAt = imported });
            await db.SaveChangesAsync(Token);
            db.Add(new PartnerInvoiceLine { InvoiceNumber = number, LineNumber = 1, CustomerId = customer?.Id,
                TenantId = customer == null ? Guid.NewGuid() : Guid.Parse(customer.TenantId), SubscriptionId = "sub",
                ProductId = "product", SkuId = "sku", ChargeType = "new", Subtotal = amount, Total = amount });
            return await db.SaveChangesAsync(Token);
        });

    [Fact]
    public void The_copy_that_counts_is_verified_then_verified_before_then_newest()
    {
        var now = DateTimeOffset.UtcNow;
        PartnerInvoice Row(string number, bool complete, string? matched, int age) =>
            new() { InvoiceNumber = number, Complete = complete, MatchedAmount = matched, ImportedAt = now.AddDays(-age) };
        Assert.Equal("A-1", PartnerInvoice.Copies([Row("a-1", false, "total", 0), Row("A-1", true, "total", 9)])["a-1"]);
        Assert.Equal("B-1", PartnerInvoice.Copies([Row("b-1", false, null, 0), Row("B-1", false, "total", 9)])["b-1"]);
        Assert.Equal("c-1", PartnerInvoice.Copies([Row("c-1", false, null, 0), Row("C-1", false, null, 9)])["C-1"]);
        Assert.Empty(PartnerInvoice.Copies([Row("D-1", true, "total", 0), Row("D-2", true, "total", 0)]));
    }

    // The multipart, rounding, tax and adjustment shapes that were refused before. Each value is one part with one line.
    [Theory]
    [InlineData("ROUNDED", "8.37", "8.374:0", "8.374", "-0.004")]
    [InlineData("ROUNDING", "22", "9.75:0.98;10.25:1.03", "22.01", "-0.01")]
    [InlineData("INVOICE-TAX", "22", "9.75:0;10.25:0", "20", "2")]
    [InlineData("ADJUSTMENT", "19.50", "9.75:0;10.25:0", "20", "-0.5")]
    public async Task Rounding_tax_and_adjustment_differences_over_parts_are_stored_as_not_verified(
        string number, string listedText, string partsText, string lineSum, string difference)
    {
        static decimal Value(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var charges = partsText.Split(';').Select(part => part.Split(':'))
            .Select(x => new Charge(Value(x[0]), Value(x[1]), Value(x[0]) + Value(x[1]))).ToArray();
        using var fake = ExportFiles(number, charges.Length,
            i => new ByteArrayContent(Zip(Line(number, customer.TenantId, "EUR", charges[i]))));
        using var adapter = ListedBills(() => [new(number, day, Value(listedText))]);
        await Fresh();
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);

        var invoice = await Stored(number);
        Assert.Equal((false, (string?)null, (decimal?)Value(listedText), charges.Length),
            (invoice.Complete, invoice.MatchedAmount, invoice.ListedAmount, invoice.LineCount));
        Assert.Equal((lineSum, difference), (invoice.LineSum, invoice.Difference));
        Assert.Equal(charges.Select(x => x.Subtotal), await Amounts(number));
        Assert.Null((await ImportState()).Problem);
        await Done();
    }

    [Fact]
    public async Task A_daily_reset_during_the_list_request_survives_a_released_invoice()
    {
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, number => File(number, customer.TenantId, "EUR", Plain(10)));
        Bill[] listing = [new("A-RELEASED", day, 11m), new("B-HELD", day, 11m)];
        var reset = false;
        using var adapter = ListedBills(() =>
        {
            if (reset)
            {
                reset = false;
                host.UseDatabaseAsync(async db =>
                {
                    await db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s.SetProperty(
                        x => x.LastMaintenance, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)), Token);
                    await new PartnerInvoiceJob(db, null!, null!, null!, new AuditService(db), NullLogger<PartnerInvoiceJob>.Instance)
                        .Retain(DateTimeOffset.UtcNow, Token);
                    return true;
                }).GetAwaiter().GetResult();
            }
            return listing;
        });
        await Fresh();
        for (var i = 0; i < 4; i++) await Tick(fake, adapter);
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.FailedInvoices, new[] { "~A-RELEASED", "~B-HELD", "C-FAILED" }), Token));

        listing = [listing[0] with { Amount = 10m }, listing[1]];
        reset = true;
        await Tick(fake, adapter);
        var state = await ImportState();
        Assert.False(reset);
        Assert.Empty(state.FailedInvoices);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), state.LastMaintenance);
        await Done();
    }

    [Theory]
    [InlineData("20.0000000000000000000000001", "20", "0.0000000000000000000000001", "0,0000000000000000000000001")]
    [InlineData("0.0000000000000000000000000001", "10000", "-9999.9999999999999999999999999999", "9999,9999999999999999999999999999")]
    public async Task A_difference_keeps_every_digit(string listedText, string totalText, string difference, string german)
    {
        const string number = "DIGITS";
        static decimal Value(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, _ => File(number, customer.TenantId, "EUR", Plain(Value(totalText))));
        using var adapter = ListedBills(() => [new(number, day, Value(listedText))]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);

        var shown = Assert.Single((await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token)).GetProperty("mismatches").EnumerateArray());
        Assert.Equal((listedText, totalText, difference), (Text(shown, "listedAmount"), Text(shown, "lineSum"), Text(shown, "difference")));
        var row = Assert.Single((await admin.GetFromJsonAsync<JsonElement>(Root, Token)).EnumerateArray());
        Assert.Equal(difference, Text(row, "difference"));
        // The group separator depends on the culture data of the host.
        var reason = (await InvoiceConnection(admin)).Reason;
        var group = System.Globalization.CultureInfo.GetCultureInfo("de-AT").NumberFormat.NumberGroupSeparator;
        Assert.Contains(german + " EUR.", reason.Replace(group, ""));
        await Done();
    }

    [Fact]
    public async Task A_voided_failure_is_not_kept_alive_by_an_unrelated_mismatch()
    {
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        using var fake = Exports(posted, number => number == "B-BROKEN"
            ? File(number, customer.TenantId, "EUR", Plain(10))[..^3] : File(number, customer.TenantId, "EUR", Plain(10)));
        Bill[] listing = [new("A-DIFFERENT", day, 11m), new("B-BROKEN", day, 10m)];
        using var adapter = ListedBills(() => listing);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        for (var i = 0; i < 5; i++) await Tick(fake, adapter);
        Assert.Equal("incomplete:file-damaged", (await ImportState()).Problem);

        listing = [.. listing, new("V-NOTE", day, 0m, Document: "void_note", Voids: "B-BROKEN")];
        await Tick(fake, adapter);
        Assert.Null((await ImportState()).Problem);
        Assert.Equal("Not verified", (await InvoiceConnection(admin)).State);
        await Done();
    }

    [Fact]
    public async Task One_number_in_two_spellings_is_one_invoice()
    {
        var day = Regions.Month.AddMonths(-1);
        var customer = (await host.AddCustomerAsync()).Customer;
        var posted = new List<string>();
        var spelled = "Case-1";
        var amount = 10m;
        using var fake = Exports(posted, number => File(number, customer.TenantId, "EUR", Plain(amount)));
        using var adapter = ListedBills(() => [new(spelled, day, amount)]);
        var (admin, api) = await AdminWithJobs();
        await using var _ = api;
        await Fresh();
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        Task<string[]> Numbers() => host.UseDatabaseAsync(db => db.Set<PartnerInvoice>().AsNoTracking()
            .Select(x => x.InvoiceNumber).ToArrayAsync(Token));

        // Typed differently: the stored spelling is asked for.
        Assert.Equal(HttpStatusCode.Accepted, await ImportByNumber(admin, "CASE-1", day));
        for (var i = 0; i < 2; i++) await Tick(fake, adapter);
        Assert.Equal("Case-1", posted[^1]);
        // Listed differently: the newer lines are stored under the spelling already there.
        (spelled, amount) = ("case-1", 11m);
        for (var i = 0; i < 3; i++) await Tick(fake, adapter);
        Assert.Equal(["Case-1"], await Numbers());
        Assert.Equal([11m], await Amounts("Case-1"));
        Assert.True((await Stored("Case-1")).Complete);

        // Two rows from an earlier version no longer stop the list check, and their month is not covered.
        await host.UseDatabaseAsync(db =>
        {
            db.Add(new PartnerInvoice { InvoiceNumber = "CASE-1", InvoiceDate = day, Currency = "EUR", Subtotal = 11,
                Total = 11, Complete = true, MatchedAmount = "total", ImportedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync(Token);
        });
        await Tick(fake, adapter);
        var state = await ImportState();
        Assert.Null(state.Problem);
        Assert.Contains(day, state.CoveredMonths);
        Assert.Equal(2, (await Numbers()).Length);
        Assert.False((await Stored("Case-1")).Complete);
        await Done();
    }

    // The stored combinations. A version without listed_amount reads only the first two columns.
    [Theory]
    [InlineData(true, "total", null, null, false)]
    [InlineData(true, "subtotal", null, null, false)]
    [InlineData(false, null, null, null, false)]
    [InlineData(false, null, 11, 1, true)]
    [InlineData(false, "total", 11, 1, true)]
    [InlineData(false, "subtotal", 11, 1, true)]
    [InlineData(false, "total", null, null, true)]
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
        Assert.Equal(difference?.ToString(), (await Stored("COMBINATION")).Difference);
        var admin = await host.AddPartnerAsync();
        var sync = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal(mismatch ? 1 : 0, sync.GetProperty("mismatches").GetArrayLength());
        // The API names a matched amount only for a verified invoice, so no reader takes kept lines for verified ones.
        var row = Assert.Single((await admin.GetFromJsonAsync<JsonElement>(Root, Token)).EnumerateArray());
        Assert.Equal((complete ? matched : null, !complete && matched != null),
            (row.GetProperty("matchedAmount").GetString(), row.GetProperty("wasVerified").GetBoolean()));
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
                ("OUT-ALONE", later, "EUR", 1m, 7000m), ("OUT-DOLLAR", later, "USD", 1m, 8000m),
                ("OUT-KEPT", later, "EUR", 9000m, 9000m)
            })
            {
                db.ChangeTracker.Clear();
                await new PartnerInvoiceImport(db, new AuditService(db)).Publish(
                    [new MemoryStream(File(number, customer.TenantId, currency, Plain(amount)))], partner, new PartnerInvoiceSync
                    { InvoiceNumber = number, InvoiceDate = day, Currency = currency, Revision = sync.Revision, ExpectedTotal = listed }, Token);
            }
            db.ChangeTracker.Clear();
            await db.Set<PartnerInvoice>().Where(x => x.InvoiceNumber == "OUT-KEPT").ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.Complete, false).SetProperty(x => x.ListedAmount, 1m), Token);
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
        Assert.Equal(("unverified", 3), (month.GetProperty("state").GetString(), month.GetProperty("unverified").GetInt32()));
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

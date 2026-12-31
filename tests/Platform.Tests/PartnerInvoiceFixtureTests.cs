using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed partial class PartnerInvoiceTests
{
    // Microsoft Learn: Partner Center "Reconciliation file fields for CSP new commerce invoice"
    // and "Reconciliation file charge types". All identities and monetary amounts are synthetic.
    private sealed record Charge(decimal Subtotal, decimal Tax, decimal Total, string ChargeType = "cycleCharge",
        string CreditReason = "", string PricingCurrency = "EUR", decimal Rate = 1, bool Adjusted = false);

    private string Line(string number, string tenant, string currency, Charge charge) => JsonSerializer.Serialize(new
    {
        PartnerId = partner, InvoiceNumber = number, CustomerId = tenant, SubscriptionId = "sub",
        Currency = currency, charge.PricingCurrency, PCToBCExchangeRate = charge.Rate, charge.ChargeType,
        charge.Subtotal, TaxTotal = charge.Tax, charge.Total, CreditReasonCode = charge.CreditReason,
        PriceAdjustmentDescription = charge.Adjusted ? new[] { "Partner earned credit" } : [],
        ReferenceId = new { id = "synthetic", v = 2, extra = new { version = 3 } },
        FutureAttribute = new[] { "discard-marker" }
    }) + "\n";

    private Task ConfigureImport(bool enabled, params string[] failed) => host.UseDatabaseAsync(async db =>
    {
        var state = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
        PartnerInvoiceJob.Reset(state);
        state.Enabled = enabled;
        state.FailedInvoices = failed;
        state.LastMaintenance = DateOnly.FromDateTime(DateTime.UtcNow);
        state.LastAttemptAt = state.NextAttemptAt = state.PollAt = null;
        return await db.SaveChangesAsync(Token);
    });

    private Task<PartnerInvoiceSync> ImportState() => host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().SingleAsync(Token));

    private async Task Tick(Fake fake, IPartnerCenterAdapter adapter)
    {
        await Due();
        await Run(fake, adapter);
    }

    private static PartnerCenterAdapter Listed(string number, DateOnly day, string currency, decimal amount,
        string document = "invoice") => PartnerCenterAdapterTests.CreateWithHandler(request =>
        request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
            ? Json(new { access_token = "fake", expires_in = 3600 })
            : Json(new { totalCount = 1, items = new[] { new { id = number, invoiceDate = day, totalCharges = amount,
                currencyCode = currency, documentType = document, invoiceType = "OneTime" } } }));

    // Graph billedReconciliation export, followed by a compressedJSONLines manifest and its ordered files.
    private Fake ExportFiles(string number, int count, Func<int, HttpContent> file) => new(async request =>
    {
        if (request.Method == HttpMethod.Post)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal(number, body.GetProperty("invoiceId").GetString());
            Assert.Equal("full", body.GetProperty("attributeSet").GetString());
            return new(HttpStatusCode.Accepted)
                { Headers = { Location = new Uri("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/op") } };
        }
        if (request.RequestUri!.Host == "graph.microsoft.com")
            return Json(new { status = "succeeded", resourceLocation = new { partnerTenantId = partner,
                rootDirectory = "https://example.blob.core.windows.net/test", sasToken = "sig=discard-marker",
                dataFormat = "compressedJSONLines", blobCount = count,
                blobs = Enumerable.Range(0, count).Select(i => new { name = $"{i}.gz" }) } });
        Assert.Null(request.Headers.Authorization);
        return new(HttpStatusCode.OK) { Content = file(int.Parse(Path.GetFileNameWithoutExtension(request.RequestUri.AbsolutePath))) };
    });

    private Task AssertAbsent(string number) => host.UseDatabaseAsync(async db =>
    {
        Assert.False(await db.Set<PartnerInvoice>().AnyAsync(x => x.InvoiceNumber == number, Token));
        Assert.False(await db.Set<PartnerInvoiceLine>().AnyAsync(x => x.InvoiceNumber == number, Token));
        return true;
    });

    private Task AssertStored(string number, DateOnly day, string currency, Customer customer, Charge[] lines,
        string reason, string? matched = "total") => host.UseDatabaseAsync(async db =>
    {
        var invoice = await db.Set<PartnerInvoice>().SingleAsync(x => x.InvoiceNumber == number, Token);
        Assert.Equal((day, currency, lines.Length, matched != null, matched),
            (invoice.InvoiceDate, invoice.Currency, invoice.LineCount, invoice.Complete, invoice.MatchedAmount));
        var subtotal = lines.Sum(x => x.Subtotal);
        var tax = lines.Sum(x => x.Tax);
        Assert.Equal((subtotal, tax, lines.Sum(x => x.Total)), (invoice.Subtotal, invoice.Tax, invoice.Total));
        var rows = await db.Set<PartnerInvoiceLine>().Where(x => x.InvoiceNumber == number).OrderBy(x => x.LineNumber).ToArrayAsync(Token);
        Assert.Equal(lines.Length, rows.Length);
        var tenant = Guid.Parse(customer.TenantId);
        for (var i = 0; i < lines.Length; i++)
        {
            var row = rows[i];
            Assert.Equal((i + 1, tenant, (Guid?)customer.Id, "sub"), (row.LineNumber, row.TenantId, row.CustomerId, row.SubscriptionId));
            Assert.Equal(lines[i], new Charge(row.Subtotal, row.Tax, row.Total, row.ChargeType, row.CreditReason,
                row.PricingCurrency, row.ExchangeRate!.Value, row.Adjustment == "adjusted"));
        }
        var report = JsonSerializer.SerializeToElement(await new PartnerInvoiceReport(db).Reconcile(invoice, Token), JsonSerializerOptions.Web);
        Assert.Equal(currency, report.GetProperty("currency").GetString());
        var owner = Assert.Single(report.GetProperty("customers").EnumerateArray());
        Assert.Equal(tenant, owner.GetProperty("tenantId").GetGuid());
        var check = Assert.Single(owner.GetProperty("subscriptions").EnumerateArray());
        Assert.Equal("sub", check.GetProperty("subscriptionId").GetString());
        Assert.Equal(reason, check.GetProperty("reason").GetString());
        foreach (var level in new[] { report, owner, check }) Assert.Equal("cannotCheck", level.GetProperty("result").GetString());
        Assert.Equal(subtotal, check.GetProperty("billed").GetDecimal());
        Assert.Equal(tax, check.GetProperty("tax").GetDecimal());
        Assert.Equal(lines.Length * .01m, check.GetProperty("tolerance").GetDecimal());
        Assert.Equal(JsonValueKind.Null, check.GetProperty("expected").ValueKind);
        Assert.Equal(JsonValueKind.Null, check.GetProperty("delta").ValueKind);
        return true;
    });

    [Theory]
    [InlineData("RECHECK", 2, 837, "match")]
    [InlineData("RECHECK-DIFFERENCE", 5, 835, "difference")]
    public async Task Verified_manual_retry_restores_comparison_for_only_the_recovered_invoice(
        string number, int monthsAgo, int priceCents, string comparison)
    {
        var day = Regions.Month.AddMonths(-monthsAgo);
        var price = priceCents / 100m;
        var end = day.AddMonths(1).AddDays(-1);
        var customer = (await host.AddCustomerAsync(configure: c => c.BillingMarket = "AT")).Customer;
        await host.UseDatabaseAsync(async db =>
        {
            var upload = new PriceListUpload { Month = day, Market = "AT", Active = true, RowCount = 1,
                Status = "completed", FileName = "synthetic.csv", Sha256 = new string('b', 64) };
            db.Add(upload);
            db.Add(new PriceListItem { UploadId = upload.Id, RowNumber = 1, Market = "AT", Currency = "EUR",
                ProductId = "SKU", SkuId = "1", BillingPlan = "MONTHLY", TermDuration = "P1M", Segment = "COMMERCIAL",
                EffectiveStart = day, UnitPrice = price });
            db.Add(new LicenseSubscription { Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = "sub",
                OfferId = "SKU:0001", TermDuration = "P1M", BillingCycle = "Monthly", Quantity = 1,
                CommitmentEndAt = end.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) });
            db.Add(new LicenseSeatObservation { CustomerId = customer.Id, Month = day, FormatVersion = 1,
                ReadAt = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                Rows = JsonSerializer.Serialize(new[] { new StoredSeat("sub", "SKU:1", "Item", 1) }) });
            return await db.SaveChangesAsync(Token);
        });
        var row = JsonNode.Parse(Row(customer.TenantId))!;
        row["InvoiceNumber"] = number;
        row["SubscriptionStartDate"] = day.ToString("yyyy-MM-dd");
        row["ChargeStartDate"] = day.ToString("yyyy-MM-dd");
        row["SubscriptionEndDate"] = end.ToString("yyyy-MM-dd");
        row["ChargeEndDate"] = end.ToString("yyyy-MM-dd");
        row["TaxTotal"] = 1.68m;
        row["Total"] = 10.05m;
        var valid = row.ToJsonString();
        var body = valid;
        using var fake = ExportFiles(number, 1, _ => new ByteArrayContent(Zip(body)));
        using var adapter = Listed(number, end, "EUR", 10.05m);
        await ConfigureImport(true, "OTHER-FAILURE");
        using var original = await host.AddPartnerAsync();
        await using var api = host.Factory.WithWebHostBuilder(_ => { });
        api.Services.GetRequiredService<IConfiguration>()["Hangfire:ServerEnabled"] = "true";
        using var admin = api.CreateClient();
        admin.DefaultRequestHeaders.Authorization = original.DefaultRequestHeaders.Authorization;
        async Task Retry(string file)
        {
            body = file;
            await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-2)), Token));
            var revision = (await ImportState()).Revision;
            Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsJsonAsync(Root + "/sync/run",
                new { revision, invoiceNumber = number, invoiceDate = end }, Token)).StatusCode);
            await Tick(fake, adapter);
            await Tick(fake, adapter);
        }
        async Task Check(bool verified)
        {
            var detail = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{number}", Token);
            Assert.True(detail.GetProperty("invoice").GetProperty("complete").GetBoolean());
            Assert.Equal(10.05m, Assert.Single(detail.GetProperty("lines").EnumerateArray()).GetProperty("total").GetDecimal());
            var report = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{number}/reconciliation", Token);
            var check = report.GetProperty("customers")[0].GetProperty("subscriptions")[0];
            Assert.Equal(verified ? comparison : "cannotCheck", report.GetProperty("result").GetString());
            Assert.Equal(verified ? comparison : "cannotCheck", check.GetProperty("result").GetString());
            Assert.Equal(8.37m, check.GetProperty("billed").GetDecimal());
            Assert.Equal(1.68m, check.GetProperty("tax").GetDecimal());
            if (verified)
            {
                Assert.Equal(price, check.GetProperty("expected").GetDecimal());
                Assert.Equal(8.37m - price, check.GetProperty("delta").GetDecimal());
            }
            else Assert.Equal("The comparison is waiting for a verified import of this invoice.", check.GetProperty("reason").GetString());
        }
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        await Check(true);
        await Retry(valid + "\n{");
        Assert.Equal("invalid:row-json", (await ImportState()).Problem);
        await Check(false);
        await Retry(valid);
        await Check(true);
        Assert.Equal("OTHER-FAILURE", Assert.Single((await ImportState()).FailedInvoices));
        await ConfigureImport(false);
    }

    private const string Multiple = "Multiple charges cannot be mapped to a single regular seat cycle.";
    private const string Adjustment = "Credits, adjustments and mid-cycle changes require the original billing events.";

    // Requeue the same verified invoice as the single-invoice action does. A plain list check
    // skips current invoices and would not exercise replacement of the stored lines.
    private Task Requeue(string number) => host.UseDatabaseAsync(async db =>
    {
        var invoice = await db.Set<PartnerInvoice>().SingleAsync(x => x.InvoiceNumber == number, Token);
        Assert.True(invoice.Complete);
        var state = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
        state.InvoiceNumber = number;
        state.InvoiceDate = invoice.InvoiceDate;
        state.Currency = invoice.Currency;
        state.ExpectedTotal = invoice.MatchedAmount == "subtotal" ? invoice.Subtotal : invoice.Total;
        return await db.SaveChangesAsync(Token);
    });

    [Fact]
    public async Task Signed_amounts_identical_lines_and_optional_fields_survive_reimport_in_each_currency()
    {
        var account = await host.AddCustomerAsync();
        var customer = account.Customer;
        var day = Regions.Month;
        await ConfigureImport(true);
        async Task Verify(string number, string currency, decimal header, Charge[] lines, string reason,
            string matched = "total", string document = "invoice")
        {
            using var adapter = Listed(number, day, currency, header, document);
            var bytes = Zip(string.Concat(lines.Select(x => Line(number, customer.TenantId, currency, x))));
            using var fake = ExportFiles(number, 1, _ => new ByteArrayContent(bytes));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) await Requeue(number);
                await Tick(fake, adapter);
                await Tick(fake, adapter);
                Assert.Null((await ImportState()).Problem);
                await AssertStored(number, day, currency, customer, lines, reason, matched);
            }
        }

        // See Microsoft Learn "Understand your bill", invoice-only tax and line rounding example.
        await Verify("PRETAX", "EUR", 20m, [new(9.75m, .98m, 10.73m), new(10.25m, 1.03m, 11.28m)], Multiple, "subtotal");
        await Verify("CREDIT-NOTE", "USD", -3.60m,
            [new(-3, -.60m, -3.60m, "customerCredit", "Azure Credit", "USD")], Adjustment, document: "credit_note");
        await Verify("REFUND", "GBP", -2m,
            [new(-2, 0, -2, "removeQuantity", PricingCurrency: "USD", Rate: .8m)], Adjustment, document: "adjustment_note");
        await Verify("DISCOUNT", "EUR", 7.50m, [new(7.5m, 0, 7.5m, Adjusted: true)], Adjustment);
        await Verify("FREE", "EUR", 0m, [new(0, 0, 0)], "A single charge period could not be established.");
        var same = new Charge(5, 1, 6);
        await Verify("DUPLICATES", "EUR", 12m, [same, same], Multiple);
        await Verify("NET-ZERO", "EUR", 0m, [same, new(-5, -1, -6, "removeQuantity"), new(0, 0, 0)],
            "Credits require the original billing events.");
        using var operatorClient = await host.AddPartnerAsync("Partner.DeviceOperator");
        using var otherCustomer = (await host.AddCustomerAsync("Customer.BillingReader")).Client;
        foreach (var client in new[] { account.Client, otherCustomer, operatorClient })
            foreach (var path in new[] { "/CREDIT-NOTE", "/CREDIT-NOTE/reconciliation" })
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Root + path, Token)).StatusCode);
        await ConfigureImport(false);
    }

    [Theory]
    [InlineData("rounding", "invoice", "invoice-total.small.several")]
    [InlineData("invoice-tax", "invoice", "invoice-total.large.several")]
    [InlineData("invoice-adjustment", "invoice", "invoice-total.medium.several")]
    [InlineData("currency", "rows", "currency-mismatch.Currency")]
    [InlineData("missing-tax", "rows", "amount.TaxTotal")]
    [InlineData("malformed", "rows", "row-json")]
    [InlineData("empty", "file", "file-empty")]
    [InlineData("no-files", "manifest", "no-files")]
    [InlineData("mapping", "storing", "tenant-duplicate")]
    public async Task Rejected_export_publishes_nothing_and_a_corrected_retry_stores_each_line_once(
        string fault, string stage, string reason)
    {
        var number = "REJECT-" + fault;
        var day = Regions.Month;
        var customer = (await host.AddCustomerAsync()).Customer;
        string Encode(Charge item, string currency = "EUR") => Line(number, customer.TenantId, currency, item);
        Charge[] valid = [new(9.75m, 0, 9.75m), new(10.25m, 0, 10.25m)];
        var good = new[] { Encode(valid[0]), Encode(valid[1]) };
        // Hypothetical listed amounts. The invoice resource gives no rule to infer missing tax or adjustments.
        var listed = fault switch
        {
            "rounding" or "invoice-tax" => 22m, "invoice-adjustment" => 19.50m,
            "no-files" or "empty" => 0m, _ => 20m
        };
        var missingTax = JsonNode.Parse(good[1])!.AsObject();
        missingTax.Remove("TaxTotal");
        string[] files = fault switch
        {
            "rounding" => [Encode(new(9.75m, .98m, 10.73m)), Encode(new(10.25m, 1.03m, 11.28m))],
            "currency" => [good[0], Encode(valid[1], "USD")],
            "missing-tax" => [good[0], missingTax.ToJsonString()],
            "malformed" => [good[0], "{\n" + good[1]],
            "empty" => [" \n"],
            "no-files" => [],
            _ => good
        };
        var duplicate = new Customer { Id = Guid.NewGuid(), TenantId = Guid.Parse(customer.TenantId).ToString("N"),
            PartnerCenterId = Guid.NewGuid().ToString() };
        if (fault == "mapping")
            await host.UseDatabaseAsync(db => { db.Add(duplicate); return db.SaveChangesAsync(Token); });
        using var adapter = Listed(number, day, "EUR", listed);
        using var fake = ExportFiles(number, files.Length, i => new ByteArrayContent(Zip(files[i])));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await ConfigureImport(true);
            await Tick(fake, adapter);
            await Tick(fake, adapter);
            var state = await ImportState();
            Assert.Equal(number, Assert.Single(state.FailedInvoices));
            Assert.Equal("invalid:" + reason, state.Problem);
            Assert.Equal(stage, PartnerInvoiceFailure.Read(state.Problem!).Stage);
            await AssertAbsent(number);
        }
        if (fault == "mapping")
            await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == duplicate.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.TenantId, Guid.NewGuid().ToString()), Token));
        await ConfigureImport(true);
        using var corrected = Listed(number, day, "EUR", 20m);
        using var retry = ExportFiles(number, good.Length, i => new ByteArrayContent(Zip(good[i])));
        await Tick(retry, corrected);
        await Tick(retry, corrected);
        await AssertStored(number, day, "EUR", customer, valid, Multiple);
        await ConfigureImport(false);
    }

    private sealed class Interrupted(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            Position == 0 ? base.ReadAsync(buffer[..((int)Length / 2)], token) : throw new IOException("discard-marker");
    }

    [Fact]
    public async Task Interrupted_part_resumes_one_export_and_every_page_and_file_is_accounted_for()
    {
        const string number = "MULTIPART";
        const int fileCount = 12, perFile = 25;
        var day = Regions.Month;
        var customer = (await host.AddCustomerAsync()).Customer;
        var charges = Enumerable.Range(1, fileCount * perFile).Select(i => new Charge(i, 0, i)).ToArray();
        var files = charges.Chunk(perFile).Select(chunk =>
            Zip(string.Concat(chunk.Select(x => Line(number, customer.TenantId, "EUR", x))))).ToArray();
        var offsets = new List<int>();
        // "Get a collection of invoices": follow links.next on legacy pages. Modern invoices
        // ignore size/offset, so only one one-time invoice appears, on the last page.
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
                return Json(new { access_token = "fake", expires_in = 3600 });
            var query = request.RequestUri.Query;
            var offset = query == "" ? 0 : int.Parse(query.Split('=').Last());
            offsets.Add(offset);
            var last = offset == 11;
            return Json(new { totalCount = 1, items = new[] { new { id = last ? number : $"LEGACY-{offset}",
                documentType = "invoice", invoiceType = last ? "OneTime" : "Recurring", invoiceDate = day,
                currencyCode = "EUR", totalCharges = last ? 45150 : 1 } },
                links = new { next = last ? null : new { uri = $"/invoices?size=1&offset={offset + 1}", method = "GET" } } });
        });
        var downloads = new List<int>();
        using var fake = ExportFiles(number, fileCount, i =>
        {
            downloads.Add(i);
            return downloads.Count == 7 ? new StreamContent(new Interrupted(files[i])) : new ByteArrayContent(files[i]);
        });
        await ConfigureImport(true);
        await Tick(fake, adapter);
        Assert.Equal(Enumerable.Range(0, 12), offsets);
        await Tick(fake, adapter);
        var failure = await ImportState();
        Assert.Equal("temporary:download-interrupted", failure.Problem);
        Assert.Equal("op", failure.OperationId);
        Assert.Empty(failure.FailedInvoices);
        Assert.Equal(Enumerable.Range(0, 7), downloads);
        await AssertAbsent(number);
        await Tick(fake, adapter);
        Assert.Equal(Enumerable.Range(0, 7).Concat(Enumerable.Range(0, fileCount)), downloads);
        Assert.Null((await ImportState()).OperationId);
        await AssertStored(number, day, "EUR", customer, charges, Multiple);
        await Requeue(number);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.Equal(7 + 2 * fileCount, downloads.Count);
        await AssertStored(number, day, "EUR", customer, charges, Multiple);

        using var admin = await host.AddPartnerAsync();
        for (var page = 1; page <= 7; page++)
        {
            var result = await admin.GetFromJsonAsync<JsonElement>($"{Root}/{number}?page={page}", Token);
            Assert.Equal(300, result.GetProperty("total").GetInt32());
            Assert.Equal(Enumerable.Range(1, 300).Skip((page - 1) * 50).Take(50),
                result.GetProperty("lines").EnumerateArray().Select(x => x.GetProperty("lineNumber").GetInt32()));
        }
        await ConfigureImport(false);
    }

    [Fact]
    public async Task Changed_listing_keeps_the_old_lines_unverified_until_a_complete_correction_arrives()
    {
        const string number = "CORRECTION";
        var customer = (await host.AddCustomerAsync()).Customer;
        var oldDate = Regions.Month.AddMonths(-2);
        var newDate = Regions.Month;
        Charge[] previous = [new(4, 1, 5), new(6, 1, 7)];
        Charge credit = new(-5, 0, -5, "customerCredit", PricingCurrency: "USD");
        using var original = Listed(number, oldDate, "EUR", 12);
        using var initial = ExportFiles(number, 2, i =>
            new ByteArrayContent(Zip(Line(number, customer.TenantId, "EUR", previous[i]))));
        await ConfigureImport(true);
        await Tick(initial, original);
        await Tick(initial, original);
        await AssertStored(number, oldDate, "EUR", customer, previous, Multiple);

        using var updated = Listed(number, newDate, "USD", -5);
        var amount = -4m;
        using var correction = ExportFiles(number, 1, _ => new ByteArrayContent(Zip(Line(number, customer.TenantId, "USD",
            credit with { Subtotal = amount, Total = amount }))));
        await Tick(correction, updated);
        await AssertStored(number, oldDate, "EUR", customer, previous, "The comparison is waiting for a verified import of this invoice.", null);
        await Tick(correction, updated);
        Assert.Equal("invalid:invoice-total.medium.one", (await ImportState()).Problem);
        await AssertStored(number, oldDate, "EUR", customer, previous, "The comparison is waiting for a verified import of this invoice.", null);

        amount = -5m;
        await ConfigureImport(true);
        await Tick(correction, updated);
        await Tick(correction, updated);
        await AssertStored(number, newDate, "USD", customer, [credit], Adjustment);
        await Requeue(number);
        await Tick(correction, updated);
        await Tick(correction, updated);
        await AssertStored(number, newDate, "USD", customer, [credit], Adjustment);
        await ConfigureImport(false);
    }

    [Fact]
    public async Task Daily_reset_during_a_download_is_not_undone_by_the_verified_import()
    {
        const string number = "RACE";
        var day = Regions.Month;
        var customer = (await host.AddCustomerAsync()).Customer;
        Charge[] lines = [new(5, 1, 6)];
        var bytes = Zip(Line(number, customer.TenantId, "EUR", lines[0]));
        using var adapter = Listed(number, day, "EUR", 6);
        var reset = false;
        Fake? holder = null;
        using var fake = new Fake(async request =>
        {
            if (request.Method == HttpMethod.Post) return new(HttpStatusCode.Accepted)
                { Headers = { Location = new Uri("https://graph.microsoft.com/v1.0/reports/partners/billing/operations/op") } };
            if (request.RequestUri!.Host == "graph.microsoft.com")
                return Json(new { status = "succeeded", resourceLocation = new { partnerTenantId = partner,
                    rootDirectory = "https://example.blob.core.windows.net/test", sasToken = "sig=x", dataFormat = "compressedJSONLines",
                    blobCount = 1, blobs = new[] { new { name = "0.gz" } } } });
            if (reset)
            {
                await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
                    s.SetProperty(x => x.LastMaintenance, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)), Token));
                await Run(holder!, adapter);
                Assert.Empty((await ImportState()).FailedInvoices);
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        });
        holder = fake;
        await ConfigureImport(true);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        await Requeue(number);
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.FailedInvoices, new[] { number, "OTHER" }), Token));
        await Tick(fake, adapter);
        reset = true;
        await Tick(fake, adapter);
        var state = await ImportState();
        await ConfigureImport(false);
        Assert.Null(state.InvoiceNumber);
        Assert.Empty(state.FailedInvoices);
    }

    /// <summary>Runs something once, right after the job has read its sync row to record a failure.</summary>
    private sealed class AfterFailureRead(Func<Task> run) : DbCommandInterceptor
    {
        public bool Armed;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("FROM partner_invoice_sync") && !command.CommandText.Contains("EXISTS"))
            {
                Armed = false;
                await run();
            }
            return result;
        }
    }

    [Fact]
    public async Task Daily_reset_while_a_failed_import_is_recorded_is_not_undone()
    {
        const string number = "RESET-RACE";
        await ConfigureImport(true, "OTHER");
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s => s
            .SetProperty(x => x.InvoiceNumber, number).SetProperty(x => x.InvoiceDate, Regions.Month)
            .SetProperty(x => x.Currency, "EUR"), Token));
        var connection = await host.UseDatabaseAsync(db => Task.FromResult(db.Database.GetConnectionString()!));

        Task? reset = null;
        var hook = new AfterFailureRead(async () =>
        {
            reset = host.UseDatabaseAsync(async other =>
            {
                await new PartnerInvoiceJob(other, null!, null!, null!, new AuditService(other),
                    NullLogger<PartnerInvoiceJob>.Instance).Retain(DateTimeOffset.UtcNow, Token);
                return true;
            });
            // Go on only once the reset is committed or visibly waits for the row. No timing decides the order.
            var limit = DateTime.UtcNow.AddSeconds(10);
            while (!reset.IsCompleted && !await host.UseDatabaseAsync(db => db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock') AS "Value"
                """).SingleAsync(Token)))
            {
                Assert.True(DateTime.UtcNow < limit, "The daily reset neither finished nor waited for the row.");
                await Task.Delay(10, Token);
            }
        });
        using var fake = new Fake(async _ =>
        {
            await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.LastMaintenance, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)), Token));
            hook.Armed = true;
            return new(HttpStatusCode.BadRequest);
        });
        using var adapter = Listed(number, Regions.Month, "EUR", 1);
        await using (var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(connection).AddInterceptors(hook).Options))
        {
            using var http = new HttpClient(fake, false);
            using var cache = new PartnerCenterTokenCache();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["PartnerCenter:TenantId"] = partner.ToString(), ["PartnerCenter:ClientId"] = Guid.NewGuid().ToString() }).Build();
            await Due();
            await new PartnerInvoiceJob(db, new(http, config, fake, cache), new(() => adapter), config, new AuditService(db),
                NullLogger<PartnerInvoiceJob>.Instance).RunAsync(Token);
        }

        Assert.NotNull(reset);
        await reset;
        var state = await ImportState();
        await ConfigureImport(false);
        Assert.NotNull(state.Problem);
        Assert.Null(state.InvoiceNumber);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), state.LastMaintenance);
        Assert.Empty(state.FailedInvoices);
    }

    [Fact]
    public async Task Unverified_single_import_keeps_the_failure_and_is_not_exported_again_that_day()
    {
        const string number = "WORKAROUND";
        var day = Regions.Month;
        var customer = (await host.AddCustomerAsync()).Customer;
        using var adapter = Listed(number, day, "EUR", 22m);
        using var fake = ExportFiles(number, 1, _ => new ByteArrayContent(Zip(Line(number, customer.TenantId, "EUR", new(20, 0, 20)))));
        await ConfigureImport(true);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.Equal("invalid:invoice-total.large.one", (await ImportState()).Problem);
        await AssertAbsent(number);
        using var original = await host.AddPartnerAsync();
        await using var api = host.Factory.WithWebHostBuilder(_ => { });
        api.Services.GetRequiredService<IConfiguration>()["Hangfire:ServerEnabled"] = "true";
        using var admin = api.CreateClient();
        admin.DefaultRequestHeaders.Authorization = original.DefaultRequestHeaders.Authorization;
        await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceSync>().ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-2)), Token));
        Assert.Equal(HttpStatusCode.Accepted, (await admin.PostAsJsonAsync(Root + "/sync/run",
            new { revision = (await ImportState()).Revision, invoiceNumber = number, invoiceDate = day }, Token)).StatusCode);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        var state = await ImportState();
        Assert.Null(state.Problem);
        Assert.Equal(number, Assert.Single(state.FailedInvoices));
        var stored = await host.UseDatabaseAsync(db => db.Set<PartnerInvoice>().SingleAsync(x => x.InvoiceNumber == number, Token));
        Assert.False(stored.Complete);
        await Tick(fake, adapter);
        Assert.Equal("incomplete", (await ImportState()).Problem);
        await ConfigureImport(true);
        await Tick(fake, adapter);
        await Tick(fake, adapter);
        Assert.Equal("invalid:invoice-total.large.one", (await ImportState()).Problem);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.Set<PartnerInvoiceLine>().CountAsync(x => x.InvoiceNumber == number, Token)));
        await ConfigureImport(false);
    }
}

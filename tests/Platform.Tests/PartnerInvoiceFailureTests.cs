using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed partial class PartnerInvoiceTests
{
    [Theory]
    [InlineData("permission")]
    [InlineData("signin")]
    [InlineData("expired")]
    [InlineData("temporary")]
    [InlineData("failed")]
    [InlineData("rejected")]
    public void Single_invoice_codes_remain_readable_after_a_rollback(string code)
    {
        var failure = PartnerInvoiceFailure.From(new SyncProblem(code), false);
        Assert.Equal(code, failure.Stored);
        Assert.Equal(failure, PartnerInvoiceFailure.Read(code + ":" + code));
        Assert.Equal(failure, PartnerInvoiceFailure.Read(failure.Stored));
    }

    [Fact]
    public async Task Failed_database_check_during_sign_in_is_a_storage_failure()
    {
        using var fake = new Fake(_ => throw new InvalidOperationException());
        using var http = new HttpClient(fake, false);
        using var cache = new PartnerCenterTokenCache();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["PartnerCenter:TenantId"] = partner.ToString() }).Build();
        var error = new InvalidOperationException("discard-marker", new Npgsql.PostgresException("discard-marker", "ERROR", "ERROR", "08006"));
        var client = new AzureBillingClient(http, config, fake, cache) { CheckEnabled = () => throw error };
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => client.Step("", "", null, Token, "TEST1"));
        Assert.Same(error, actual);
        Assert.Equal("storage", PartnerInvoiceFailure.From(actual, false).Reason);
    }

    [Theory]
    [InlineData("InvoiceNumber", "\"other\"", "identity.InvoiceNumber")]
    [InlineData("PartnerId", "\"\"", "identity.PartnerId")]
    [InlineData("CustomerId", "null", "identity.CustomerId")]
    [InlineData("CustomerId", "\"00000000-0000-0000-0000-000000000000\"", "identity.CustomerId")]
    [InlineData("Currency", "\"usd\"", "currency.Currency")]
    [InlineData("Currency", "\"USD\"", "currency-mismatch.Currency")]
    [InlineData("PricingCurrency", "\"US\"", "currency.PricingCurrency")]
    [InlineData("ChargeType", "null", "text.ChargeType")]
    [InlineData("ProductName", "\"https://marker\"", "text.ProductName")]
    [InlineData("SkuName", "\"discard\\nmarker\"", "text.SkuName")]
    [InlineData("Quantity", "true", "type.Quantity")]
    [InlineData("BillingFrequency", "[]", "type.BillingFrequency")]
    [InlineData("TaxTotal", "{}", "type.TaxTotal")]
    [InlineData("Total", "8.390000000001", "row-amounts")]
    [InlineData("Total", "null", "amount.Total")]
    [InlineData("Subtotal", "1e-13", "amount.Subtotal")]
    [InlineData("TaxTotal", "1e10", "amount.TaxTotal")]
    [InlineData("BillableQuantity", "\"1e-29\"", "amount.BillableQuantity")]
    [InlineData("PCToBCExchangeRate", "\"marker\"", "amount.PCToBCExchangeRate")]
    [InlineData("OrderDate", "\"31.03.2026\"", "date.OrderDate")]
    [InlineData("ChargeStartDate", "\"2026-04-01\"", "charge-period")]
    [InlineData("SubscriptionEndDate", "\"0001-01-01\"", "subscription-period")]
    public void Refused_fields_identify_only_the_fixed_field_and_category(string field, string json, string reason)
    {
        var row = JsonNode.Parse(Row(Guid.NewGuid().ToString(), "customerCredit"))!;
        row[field] = JsonNode.Parse(json);
        var invoice = new PartnerInvoice { InvoiceNumber = "TEST1", Currency = "EUR" };
        var error = Assert.Throws<SyncProblem>(() => PartnerInvoiceImport.Parse(JsonSerializer.SerializeToUtf8Bytes(row), invoice, partner));
        var failure = PartnerInvoiceFailure.From(error, false);
        Assert.Equal(("invalid", "rows", reason), (failure.Problem, failure.Stage, failure.Reason));
        Assert.DoesNotContain("marker", failure.ToString());
        Assert.False(string.IsNullOrWhiteSpace(failure.NextStep));
    }

    [Fact]
    public void Documented_reconciliation_fields_differ_from_billed_usage_and_are_case_sensitive()
    {
        var row = JsonNode.Parse(Row(Guid.NewGuid().ToString()))!.AsObject();
        PartnerInvoiceLine Parse() => PartnerInvoiceImport.Parse(JsonSerializer.SerializeToUtf8Bytes(row),
            new PartnerInvoice { InvoiceNumber = "TEST1" }, partner);
        // Full includes structured adjustments. ReferenceId is not used for matching.
        row["PriceBenefits"] = JsonNode.Parse("""[{"type":"product","upn":"marker"}]""");
        row["ProductQualifiers"] = JsonNode.Parse("""["Add-on"]""");
        row["ReferenceId"] = JsonNode.Parse("""{"id":"marker","v":2}""");
        row["PricingCurrency"] = "USD";
        row["Subtotal"] = JsonNode.Parse("837E-2");
        row["Total"] = "8.39000000000000000000";
        row["PCToBCExchangeRate"] = "1.00000000000000000000000000000000";
        row["EffectiveUnitPrice"] = "0.123456789012345";
        row["SubscriptionEndDate"] = "";
        row["SubscriptionStartDate"] = "0001-01-01";
        var line = Parse();
        Assert.Equal(("adjusted", 8.37m, 0m, 8.39m), (line.Adjustment, line.Subtotal, line.Tax, line.Total));
        Assert.Equal(DateOnly.MinValue, line.SubscriptionStart);
        Assert.Null(line.SubscriptionEnd);
        // Basic omits some descriptive fields. All fields required by the importer remain.
        row.Remove("BillingFrequency");
        row.Remove("ProductQualifiers");
        Assert.Equal("", Parse().BillingFrequency);
        row["subtotal"] = row["Subtotal"]!.DeepClone();
        row.Remove("Subtotal");
        Assert.Equal("amount.Subtotal", Assert.Throws<SyncProblem>(() => Parse()).Reason);
        row.Remove("subtotal");
        row.Remove("Currency");
        row.Remove("Total");
        row.Remove("TaxTotal");
        row["BillingCurrency"] = "EUR";
        row["BillingPreTaxTotal"] = 8.37m;
        Assert.Equal("currency.Currency", Assert.Throws<SyncProblem>(() => Parse()).Reason);
    }

    [Fact]
    public void The_last_allowed_row_passes_and_the_next_one_hits_the_file_limit()
    {
        var invoice = new PartnerInvoice { InvoiceNumber = "TEST1", LineCount = PriceListReader.MaxRows - 1 };
        var bytes = Encoding.UTF8.GetBytes(Row(Guid.NewGuid().ToString()));
        Assert.Equal(PriceListReader.MaxRows, PartnerInvoiceImport.Parse(bytes, invoice, partner).LineNumber);
        Assert.Equal("file-limit", Assert.Throws<SyncProblem>(() => PartnerInvoiceImport.Parse(bytes, invoice, partner)).Reason);
    }

    [Theory]
    [InlineData("8.374", "8.37", 1, "small.one")]
    [InlineData("4.185", "8.42", 2, "small.several")]
    [InlineData("8.37", "8.420001", 1, "medium.one")]
    [InlineData("10", "21", 2, "medium.several")]
    [InlineData("-1", "-2.01", 1, "large.one")]
    [InlineData("10", "22", 2, "large.several")]
    public async Task A_refused_mismatch_leaves_only_the_size_band_and_line_class(
        string value, string header, int count, string suffix)
    {
        var rows = string.Concat(Enumerable.Repeat(Row(Guid.NewGuid().ToString(), amount: value), count));
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            var prior = sync.Enabled;
            sync.Enabled = true;
            // A mismatch is stored, except over verified lines. That import stays refused.
            await db.Set<PartnerInvoiceLine>().Where(x => x.InvoiceNumber == "TEST1").ExecuteDeleteAsync(Token);
            await db.Set<PartnerInvoice>().Where(x => x.InvoiceNumber == "TEST1").ExecuteDeleteAsync(Token);
            db.Add(new PartnerInvoice { InvoiceNumber = "TEST1", InvoiceDate = Regions.Month, Currency = "EUR", Complete = true });
            await db.SaveChangesAsync(Token);
            var request = new PartnerInvoiceSync { InvoiceNumber = "TEST1", InvoiceDate = Regions.Month, Revision = sync.Revision,
                ExpectedTotal = InvoiceHeader.NumberValue(header) };
            var error = await Assert.ThrowsAsync<SyncProblem>(() => new PartnerInvoiceImport(db, new AuditService(db))
                .Publish([new MemoryStream(Zip(rows))], partner, request, Token));
            var failure = PartnerInvoiceFailure.From(error, false);
            Assert.Equal(("invoice", "invoice-total." + suffix), (failure.Stage, failure.Reason));
            Assert.DoesNotContain(header, failure.Diagnostic);
            Assert.DoesNotContain("TEST1", failure.Diagnostic);
            await db.Set<PartnerInvoice>().Where(x => x.InvoiceNumber == "TEST1").ExecuteDeleteAsync(Token);
            sync.Enabled = prior;
            return await db.SaveChangesAsync(Token);
        });
    }

    [Theory]
    [InlineData("signin", "signin", "signin-answer")]
    [InlineData("missing", "manifest", "manifest-missing")]
    [InlineData("no data", "operation", "no-data")]
    [InlineData("bad link", "manifest", "manifest-link")]
    [InlineData("missing count", "manifest", "manifest-answer")]
    [InlineData("missing tenant", "manifest", "manifest-answer")]
    [InlineData("missing format", "manifest", "manifest-answer")]
    [InlineData("missing blobs", "manifest", "manifest-answer")]
    [InlineData("missing address", "manifest", "manifest-address")]
    [InlineData("missing key", "manifest", "manifest-access")]
    [InlineData("no files", "manifest", "no-files")]
    [InlineData("short", "download", "file-size")]
    [InlineData("gzip", "file", "file-damaged")]
    [InlineData("large", "file", "file-limit")]
    [InlineData("empty", "file", "file-empty")]
    [InlineData("second empty", "file", "file-empty")]
    [InlineData("json", "rows", "row-json")]
    [InlineData("array", "rows", "row-json")]
    [InlineData("duplicate", "rows", "row-json")]
    [InlineData("field", "rows", "type.ProductName")]
    [InlineData("expired month", "invoice", "invoice-old")]
    [InlineData("storage", "storing", "storage")]
    [InlineData("database", "storing", "storage")]
    [InlineData("unexpected", "unknown", "unexpected")]
    [InlineData("connection", "connection", "connection")]
    public async Task Failed_invoice_has_one_safe_reason_and_waits_fifteen_minutes(string shape, string stage, string reason)
    {
        var admin = await host.AddPartnerAsync();
        var number = "TEST-MARKER-" + Guid.NewGuid().ToString("N");
        var tenant = Guid.NewGuid().ToString();
        string Charge(string value) => Row(tenant, amount: value).Replace("TEST1", number);
        var row = Charge("8.37");
        var file = shape switch
        {
            "short" => new byte[] { 1, 2 },
            "gzip" => Zip(row)[..^3],
            "large" => Zip(new string(' ', 256 * 1024 + 1)),
            "empty" => Zip("\uFEFF \r\n"),
            "json" => Zip(row + "discard-marker"),
            "array" => Zip("[]"),
            "duplicate" => Zip(row.Replace("{", """{"Total":0,""")),
            "field" => Zip(row.Replace(JsonSerializer.Serialize("=1+2"), """{"discard-marker":true}""")),
            _ => Zip(row)
        };
        // An empty gzip member has a header, an empty DEFLATE block, CRC and size. Zero wire bytes fail earlier.
        byte[] emptyMember = [31, 139, 8, 0, 0, 0, 0, 0, 0, 255, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var count = shape switch { "no files" => 0, "second empty" => 2, _ => 1 };
        var manifest = new Dictionary<string, object>
        {
            ["partnerTenantId"] = partner, ["dataFormat"] = "compressedJSONLines",
            ["rootDirectory"] = "https://discardmarker.blob.core.windows.net/test", ["sasToken"] = "sig=discard-marker",
            ["blobCount"] = count, ["blobs"] = Enumerable.Range(1, count).Select(i => new { name = $"part-{i}.json.gz" })
        };
        manifest.Remove(shape switch
        {
            "missing count" => "blobCount", "missing tenant" => "partnerTenantId", "missing format" => "dataFormat",
            "missing blobs" => "blobs", "missing address" => "rootDirectory", "missing key" => "sasToken", _ => ""
        });
        using var fake = new Fake(request =>
        {
            if (request.RequestUri!.Host != "graph.microsoft.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(request.RequestUri.AbsolutePath.EndsWith("2.json.gz") ? emptyMember : file) });
            return Task.FromResult(shape switch
            {
                "missing" => Json(new { status = "succeeded" }),
                "no data" => Json(new { error = new { code = 5000, message = "discard-marker" } }),
                "bad link" => Json(new { status = "succeeded", resourceLocation = "https://discard-marker.example" }),
                "storage" => throw new UnauthorizedAccessException("discard-marker"),
                "database" => throw new DbUpdateException("discard-marker", new Npgsql.PostgresException("discard-marker", "ERROR", "ERROR", "23505")),
                "unexpected" => throw new InvalidOperationException("discard-marker"),
                "connection" => throw new HttpRequestException("discard-marker"),
                _ => Json(new { status = "succeeded", resourceLocation = manifest })
            });
        }, malformedSignIn: shape == "signin");
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(_ => throw new InvalidOperationException());
        await host.UseDatabaseAsync(async db =>
        {
            // The status also names stored mismatches of other tests. This test reads only its own failure.
            await db.Set<PartnerInvoice>().Where(x => !x.Complete).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ListedAmount, (decimal?)null).SetProperty(x => x.MatchedAmount, (string?)null), Token);
            var sync = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            sync.Enabled = true;
            sync.FailedInvoices = [];
            (sync.InvoiceNumber, sync.Currency, sync.ExpectedTotal) = (number, "EUR", 8.37m);
            sync.InvoiceDate = Regions.Month.AddMonths(shape == "expired month" ? -24 : -1);
            (sync.OperationId, sync.StartedAt) = ("op", DateTimeOffset.UtcNow);
            return await db.SaveChangesAsync(Token);
        });
        await Due();
        var before = DateTimeOffset.UtcNow;
        var start = host.Logs.Count;
        await Run(fake, adapter);
        await Run(fake, adapter);
        var status = await admin.GetFromJsonAsync<JsonElement>(Root + "/sync", Token);
        Assert.Equal(("invalid", stage, reason), (status.GetProperty("problem").GetString(),
            status.GetProperty("stage").GetString(), status.GetProperty("reason").GetString()));
        Assert.Equal($"STYRIMP partner-invoice stage={stage} code=invalid:{reason}", status.GetProperty("diagnostic").GetString());
        Assert.False(string.IsNullOrWhiteSpace(status.GetProperty("nextStep").GetString()));
        Assert.InRange(status.GetProperty("nextAttemptAt").GetDateTimeOffset(), before.AddMinutes(15).AddSeconds(-1), DateTimeOffset.UtcNow.AddMinutes(15));
        var log = Assert.Single(host.Logs.Skip(start), x => x.Contains("Microsoft invoice import stopped"));
        Assert.Contains($"Stage {stage}, problem invalid, reason {reason},", log);
        var audit = await host.UseDatabaseAsync(async db =>
        {
            var state = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            Assert.Equal(number, Assert.Single(state.FailedInvoices));
            Assert.Equal("invalid:" + reason, state.Problem);
            Assert.False(await db.Set<PartnerInvoice>().AnyAsync(x => x.InvoiceNumber == number, Token));
            state.FailedInvoices = [];
            state.Enabled = false;
            PartnerInvoiceJob.Reset(state);
            await db.SaveChangesAsync(Token);
            return await db.AuditEvents.Where(x => x.Action == "billing.partner_invoice.failed" && x.CreatedAt >= before)
                .Select(x => x.Detail!).SingleAsync(Token);
        });
        using var detail = JsonDocument.Parse(audit);
        Assert.Equal("invalid", detail.RootElement.GetProperty("Problem").GetString());
        Assert.Equal(stage, detail.RootElement.GetProperty("stage").GetString());
        Assert.Equal(reason, detail.RootElement.GetProperty("reason").GetString());
        // Fractional seconds can contain the test amount, for example 22:48:38.375.
        var values = status.EnumerateObject().Select(p => p.Value)
            .Where(value => value.ValueKind != JsonValueKind.String || !value.TryGetDateTimeOffset(out _));
        Assert.DoesNotContain("8.37", log + audit + string.Join(" ", values));
        foreach (var secret in new[] { number, tenant, partner.ToString(), "discard-marker", "discardmarker", "=1+2", "EUR" })
            Assert.DoesNotContain(secret, log + audit + status.GetRawText());
    }

    [Fact]
    public async Task Duplicate_local_tenant_keys_are_not_reported_as_bad_invoice_data()
    {
        await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var id = Guid.NewGuid();
            foreach (var format in new[] { "D", "N" })
                db.Customers.Add(new Customer { Id = Guid.NewGuid(), TenantId = id.ToString(format), PartnerCenterId = Guid.NewGuid().ToString() });
            await db.SaveChangesAsync(Token);
            var state = new PartnerInvoiceSync { InvoiceNumber = "TEST1", InvoiceDate = Regions.Month };
            var error = await Assert.ThrowsAsync<SyncProblem>(() => new PartnerInvoiceImport(db, new AuditService(db))
                .Publish([], partner, state, Token));
            Assert.Equal("tenant-duplicate", error.Reason);
            Assert.Equal("storing", PartnerInvoiceFailure.From(error, false).Stage);
            return true;
        });
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("invalid:type.discard-marker")]
    [InlineData("invalid:invoice-total.small.discard-marker")]
    [InlineData("discard-marker:manifest-answer")]
    [InlineData("invalid:manifest-storage-discard-marker")]
    public void Old_or_unknown_stored_problems_cannot_inject_diagnostics(string stored)
    {
        var failure = PartnerInvoiceFailure.Read(stored);
        Assert.DoesNotContain("discard-marker", failure.ToString() + failure.Diagnostic);
        Assert.Equal("unknown", failure.Stage);
    }
}

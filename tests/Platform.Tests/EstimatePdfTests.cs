using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class EstimatePdfTests
{
    private static EstimateDocument Sample() => new("Fictional Grünwald & Söhne GmbH", new(2026, 12, 29), 14,
        new(2026, 12, 1), "EUR", Enumerable.Range(1, 34).Select(i =>
            new EstimateLine($"Fictional Nimbus Studio {i:00}", "P1Y", i % 3 == 0 ? "ANNUAL" : "MONTHLY",
                i + 2, i % 3 == 0 ? 135m : 11.25m)).ToArray(), "Includes the München office. All amounts are in euros (€).");

    [Fact]
    public void Vienna_day_boundary_sets_creation_and_expiry_across_a_month_end()
    {
        var local = SubscriptionDates.LocalDate(DateTimeOffset.Parse("2026-07-31T22:01:00Z"));
        var doc = Sample() with { Created = local };
        var pdf = Encoding.Latin1.GetString(EstimatePdf.Render(doc));
        Assert.Contains("Created  01.08.2026", pdf);
        Assert.Contains("Valid until  15.08.2026", pdf);
        Assert.Contains("Price list  12.2026", pdf);
    }

    [Fact]
    public void Note_without_printable_text_leaves_no_heading()
    {
        Assert.Contains("(Note)", Encoding.Latin1.GetString(EstimatePdf.Render(Sample())));
        Assert.DoesNotContain("(Note)", Encoding.Latin1.GetString(EstimatePdf.Render(Sample() with { Note = "\u0001\u0002" })));
    }

    [Fact]
    public void Literal_text_cannot_terminate_streams_and_long_words_wrap()
    {
        var sample = Sample();
        var doc = sample with
        {
            Note = "€ Ω )\\(\r\nendstream\nendobj",
            Lines = [sample.Lines[0] with { Name = new string('W', 400) }]
        };
        var pdf = Encoding.Latin1.GetString(EstimatePdf.Render(doc));
        Assert.Contains("Grünwald & Söhne", pdf);
        Assert.Contains("\u0080 ? \\)\\\\\\(  endstream endobj", pdf);
        Assert.DoesNotContain(new string('W', 20), pdf);
        Assert.Equal(400, pdf.Count(c => c == 'W') - Regex.Count(pdf, "WinAnsiEncoding"));
        Assert.Single(Streams(pdf));
    }

    [Fact]
    public void A_very_long_customer_name_keeps_everything_on_the_page()
    {
        var pdf = Encoding.Latin1.GetString(EstimatePdf.Render(Sample() with { Customer = new string('W', 2250) }));
        var heights = Regex.Matches(pdf, @" Tf [\d.]+ (-?\d+) Td").Select(m => int.Parse(m.Groups[1].Value)).ToArray();
        Assert.NotEmpty(heights);
        Assert.All(heights, y => Assert.InRange(y, 40, 810));
        Assert.Equal(34, Regex.Count(pdf, "Fictional Nimbus Studio"));
        Assert.Contains("W\u0085)", pdf);
    }

    [Fact]
    public void Letters_missing_from_the_font_print_as_their_base_letter()
    {
        var pdf = Encoding.Latin1.GetString(EstimatePdf.Render(Sample() with { Customer = "Dvořák Őrség Łódź Đuro Škoda" }));
        Assert.Contains("(Dvorák Orség Lódz Duro \u008akoda)", pdf);
    }

    [Fact]
    public void Every_page_has_valid_offsets_lengths_headers_and_disclaimer()
    {
        var bytes = EstimatePdf.Render(Sample());
        var pdf = Encoding.Latin1.GetString(bytes);
        var streams = Streams(pdf);
        Assert.Equal(2, streams.Count);
        Assert.Contains("/Count 2 /Kids [5 0 R 7 0 R]", pdf);
        Assert.All(streams, page =>
        {
            Assert.Contains("(Product)", page);
            Assert.Contains("non-binding", page);
            Assert.Contains("not an offer or an invoice", page);
        });
        Assert.Equal(34, Regex.Count(pdf, "Fictional Nimbus Studio"));
        Assert.Contains("Totals excluding VAT", streams[1]);
        Assert.Contains("EUR  4,983.75", streams[1]);
        Assert.Contains("EUR  29,700.00", streams[1]);
    }

    private static List<string> Streams(string pdf)
    {
        var xref = int.Parse(Regex.Match(pdf, @"startxref\n(\d+)\n%%EOF\n\z").Groups[1].Value);
        var table = pdf[xref..].Split('\n');
        Assert.Equal("xref", table[0]);
        var count = int.Parse(table[1].Split(' ')[1]);
        var streams = new List<string>();
        for (var id = 1; id < count; id++)
        {
            var offset = int.Parse(table[id + 2][..10]);
            var obj = pdf[offset..];
            Assert.StartsWith($"{id} 0 obj\n", obj);
            if (id < 6 || id % 2 != 0) continue;
            var header = Regex.Match(obj, @"^\d+ 0 obj\n<< /Length (\d+) >>\nstream\n");
            var length = int.Parse(header.Groups[1].Value);
            streams.Add(obj.Substring(header.Length, length));
            Assert.StartsWith("endstream\nendobj\n", obj[(header.Length + length)..]);
            Assert.Contains($"/Contents {id} 0 R", pdf);
        }
        return streams;
    }
}

public sealed class EstimatePdfDatabaseTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string PathFor(Guid id) => $"/api/v1/admin/billing/customers/{id}/estimate-pdf";
    private static readonly EstimateItem Item = new("FICT-1", "0001", "P1Y", "Monthly", 12);
    private static readonly object Input = new { items = new[] { Item }, note = "Only on paper" };

    private async Task<(HttpClient Admin, SignedInCustomer Customer)> Setup()
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c =>
        {
            c.BillingMarket = "AT";
            c.BillingMarkupPercent = 25.25m;
            c.AzureMarkupPercent = 0;
            c.AllowedModules = ["prices"];
        });
        await BillingDatabaseTests.Import(admin, BillingTests.Header.Replace("Extra", "SkuTitle,PricingTierRangeMin") +
            BillingTests.Row.Replace("132,Fictional product", "987.65,Fictional product,10"));
        return (admin, customer);
    }

    [Fact]
    public async Task Only_exact_partner_admin_can_generate_or_search()
    {
        var customer = await host.AddCustomerAsync();
        var path = PathFor(customer.Customer.Id);
        foreach (var client in new[] { customer.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, Input, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path.Replace("-pdf", "-options?quantity=12"), Token)).StatusCode);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("?quantity=abc")]
    [InlineData("?quantity=0")]
    [InlineData("?quantity=9999999999")]
    [InlineData("?quantity=1&search=long")]
    public async Task Invalid_searches_are_refused_after_the_role_check(string query)
    {
        var customer = await host.AddCustomerAsync();
        var path = PathFor(customer.Customer.Id).Replace("-pdf", "-options" + query.Replace("long", new string('a', 101)));
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(path, Token)).StatusCode);
        var response = await (await host.AddPartnerAsync()).GetAsync(path, Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("positive quantity", (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Missing_suspended_and_unconfigured_customers_are_refused()
    {
        var admin = await host.AddPartnerAsync();
        var suspended = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var missing = await host.AddCustomerAsync(configure: c => c.BillingMarket = "");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync(PathFor(Guid.NewGuid()), Input, Token)).StatusCode);
        var response = await admin.PostAsJsonAsync(PathFor(suspended.Customer.Id), Input, Token);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("suspended", await response.Content.ReadAsStringAsync(Token));
        response = await admin.PostAsJsonAsync(PathFor(missing.Customer.Id), Input, Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("billing country", await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Invalid_limits_reject_the_request_before_pricing()
    {
        var (admin, customer) = await Setup();
        var path = PathFor(customer.Customer.Id);
        foreach (var (invalid, message) in new (EstimateInput, string)[] {
            (new([]), "1 to 50 products"), (new(Enumerable.Repeat(Item, 51).ToArray()), "1 to 50 products"),
            (new([Item], 0), "1 to 30 days"), (new([Item], 31), "1 to 30 days"),
            (new([Item], 14, new string('a', 501)), "at most 500 characters"), (new([Item with { Quantity = 0 }]), "positive quantity") })
        {
            var response = await admin.PostAsJsonAsync(path, invalid, Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains(message, await response.Content.ReadAsStringAsync(Token));
        }
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(path, new EstimateInput([Item], Currency: "XXX"), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await admin.PostAsJsonAsync(path, new EstimateInput([Item], 14, new string('a', 128 * 1024)), Token)).StatusCode);
    }

    [Theory]
    [InlineData("12", "0001", 1)]
    [InlineData("12", "fict-1:0001", 1)]
    [InlineData("12", "OTHER:0001", 0)]
    [InlineData("12", "FICT-1:0002:0001", 0)]
    [InlineData("9", "Fictional", 0)]
    public async Task Search_accepts_padded_skus_and_respects_the_quantity_tier(string quantity, string search, int count)
    {
        var (admin, customer) = await Setup();
        var options = await admin.GetFromJsonAsync<JsonElement>(PathFor(customer.Customer.Id).Replace("-pdf",
            $"-options?quantity={quantity}&search={Uri.EscapeDataString(search)}"), Token);
        Assert.Equal(count, options.GetProperty("options").GetArrayLength());
    }

    [Fact]
    public async Task Catalogue_and_pdf_use_store_tier_and_rounding()
    {
        var (admin, customer) = await Setup();
        var id = customer.Customer.Id;
        var store = await customer.Client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/customers/{id}/billing/prices?product=FICT-1:0001&quantity=12", Token);
        var price = store.GetProperty("items")[0].GetProperty("unitPrice").GetDecimal();
        var path = PathFor(id);
        var options = await admin.GetFromJsonAsync<JsonElement>(path.Replace("-pdf", "-options?quantity=12&search=Fictional"), Token);
        Assert.Equal(price, options.GetProperty("options")[0].GetProperty("unitPrice").GetDecimal());
        var response = await admin.PostAsJsonAsync(path, Input, Token);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        var pdf = Encoding.Latin1.GetString(await response.Content.ReadAsByteArrayAsync(Token));
        Assert.Contains(FormattableString.Invariant($"({price:F2})"), pdf);
        Assert.Contains(FormattableString.Invariant($"(EUR  {12 * price:F2})"), pdf);
        Assert.Contains("Fictional product", pdf);
    }

    [Fact]
    public async Task Pdf_contains_no_internal_prices_or_comparisons()
    {
        var (admin, customer) = await Setup();
        var response = await admin.PostAsJsonAsync(PathFor(customer.Customer.Id), Input, Token);
        var pdf = Encoding.Latin1.GetString(await response.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync(Token));
        foreach (var secret in new[] { "120.06", "10.01", "25.25", "987.65", "82.30", "markup", "cost", "erp" })
            Assert.DoesNotContain(secret, pdf, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unpriced_line_rejects_the_whole_document_without_audit()
    {
        var (admin, customer) = await Setup();
        var id = customer.Customer.Id;
        var response = await admin.PostAsJsonAsync(PathFor(id), new EstimateInput([Item, Item with { ProductId = "MISSING" }]), Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("MISSING", await response.Content.ReadAsStringAsync(Token));
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.CustomerId == id && e.Action == "billing.estimate.generated", Token)));
    }

    [Fact]
    public async Task Only_summary_is_audited_and_regeneration_reprices()
    {
        var (admin, customer) = await Setup();
        var id = customer.Customer.Id;
        var path = PathFor(id);
        var response = await admin.PostAsJsonAsync(path, Input, Token);
        response.EnsureSuccessStatusCode();
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.CustomerId == id && e.Action == "billing.estimate.generated", Token));
        Assert.DoesNotContain("Only on paper", audit.Detail!);
        var detail = JsonSerializer.Deserialize<JsonElement>(audit.Detail!);
        Assert.Equal(1, detail.GetProperty("lines").GetInt32());
        Assert.Equal("EUR", detail.GetProperty("currency").GetString());
        Assert.Equal(150.36m, detail.GetProperty("totals")[0].GetProperty("amount").GetDecimal());
        Assert.Equal(SubscriptionDates.LocalDate(audit.CreatedAt).AddDays(14), detail.GetProperty("validUntil").Deserialize<DateOnly>());
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(x => x.CustomerId == id, Token)));
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.BillingMarkupPercent, 50m), Token));
        var updated = await admin.PostAsJsonAsync(path, Input, Token);
        Assert.Contains("(15.01)", Encoding.Latin1.GetString(await updated.Content.ReadAsByteArrayAsync(Token)));
    }
}

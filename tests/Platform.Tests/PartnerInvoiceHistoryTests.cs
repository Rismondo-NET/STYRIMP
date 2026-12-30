using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Platform.API.Services.Billing;
using Platform.Core.Entities;

namespace Platform.Tests;

/// <summary>The billed cost history of one customer, read from stored partner invoice lines. All data is synthetic.</summary>
public sealed class PartnerInvoiceHistoryTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Root = "/api/v1/admin/billing/partner-invoices";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Every test uses its own pair of months, because which currencies a month has is a property of the whole partner account.
    private static DateOnly Month(int ago) => Regions.Month.AddMonths(-ago);
    private static string Label(DateOnly month) => month.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static PartnerInvoice Invoice(string number, DateOnly month, string currency = "EUR", bool complete = true) =>
        new() { InvoiceNumber = number, Currency = currency, InvoiceDate = month.AddDays(4), Complete = complete, ImportedAt = DateTimeOffset.UtcNow };

    private static PartnerInvoiceLine Line(string number, int line, Customer? customer, string product, decimal amount, string type = "cycleCharge",
        decimal? quantity = 1, string frequency = "Monthly", string sku = "1", string credit = "") => new()
    {
        InvoiceNumber = number, LineNumber = line, TenantId = customer == null ? Guid.NewGuid() : Guid.Parse(customer.TenantId), CustomerId = customer?.Id,
        ProductId = product, SkuId = sku, ProductName = "Fictional " + product, SkuName = "Plan " + sku, ChargeType = type, Quantity = quantity,
        BillableQuantity = quantity, Subtotal = amount, Total = amount, BillingFrequency = frequency, CreditReason = credit
    };

    private Task Store(params object[] rows) => host.UseDatabaseAsync(async db =>
    {
        db.AddRange(rows);
        await db.SaveChangesAsync(Token);
        return true;
    });

    private async Task<(HttpStatusCode Status, JsonElement Body)> Get(HttpClient client, Guid customer, DateOnly? from = null, DateOnly? to = null)
    {
        var query = from == null ? "" : $"?from={Label(from.Value)}&to={Label(to!.Value)}";
        using var response = await client.GetAsync($"{Root}/customers/{customer}/history{query}", Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private static JsonElement Row(JsonElement body, string currency, string frequency, string product) => body.GetProperty("rows").EnumerateArray()
        .Single(r => r.GetProperty("currency").GetString() == currency && r.GetProperty("frequency").GetString() == frequency &&
            r.GetProperty("productId").GetString() == product);

    [Theory]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("Customer.Viewer")]
    [InlineData("Customer.Admin")]
    [InlineData("Customer.DeviceOperator")]
    [InlineData("Customer.LicenseManager")]
    [InlineData("Customer.BillingReader")]
    public async Task Only_partner_administrators_can_read_the_history(string role)
    {
        var owner = await host.AddCustomerAsync();
        var client = role.StartsWith("Partner.", StringComparison.Ordinal) ? await host.AddPartnerAsync(role) : (await host.AddCustomerAsync(role)).Client;
        foreach (var path in new[] { $"{Root}/customers/{owner.Customer.Id}/history", $"{Root}/customers/{owner.Customer.Id}/history?from=2026-01&to=2026-02" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Token)).StatusCode);
    }

    [Theory]
    [InlineData("2026-01", null)]
    [InlineData(null, "2026-02")]
    [InlineData("2026-02", "2026-02")]
    [InlineData("2026-03", "2026-02")]
    [InlineData("2026-1", "2026-02")]
    [InlineData("soon", "later")]
    [InlineData("2020-01", "2020-02")]
    public async Task Months_must_be_two_different_months_of_the_kept_period_earlier_first(string? from, string? to)
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var query = string.Join('&', new[] { from == null ? null : "from=" + from, to == null ? null : "to=" + to }.Where(x => x != null));
        var response = await admin.GetAsync($"{Root}/customers/{customer.Id}/history?{query}", Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("two different months", await response.Content.ReadAsStringAsync(Token));
        var future = await admin.GetAsync($"{Root}/customers/{customer.Id}/history?from={Label(Month(0))}&to={Label(Regions.Month.AddMonths(1))}", Token);
        Assert.Equal(HttpStatusCode.BadRequest, future.StatusCode);
    }

    [Fact]
    public async Task Unknown_customer_is_not_found_and_the_answer_is_not_cached()
    {
        var admin = await host.AddPartnerAsync();
        var response = await admin.GetAsync($"{Root}/customers/{Guid.NewGuid()}/history", Token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var known = await admin.GetAsync($"{Root}/customers/{(await host.AddCustomerAsync()).Customer.Id}/history", Token);
        Assert.Equal("no-store", known.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Compares_amount_quantity_and_difference_and_says_how_credits_and_mid_term_changes_count()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(11), Month(10));
        await Store(Invoice("HIST-A1", a), Invoice("HIST-B1", b),
            Line("HIST-A1", 1, customer, "P1", 100, quantity: 10), Line("HIST-B1", 1, customer, "P1", 120, quantity: 12),
            // A prorated seat addition and a credit in the later month, both part of the amount. Neither adds to the quantity.
            Line("HIST-B1", 2, customer, "P1", 15.5m, "addQuantity", quantity: 3),
            Line("HIST-B1", 3, customer, "P1", -20, "cycleCharge", quantity: 2),
            Line("HIST-B1", 4, customer, "P1", -4, "removeQuantity", quantity: 1, credit: "Cancelled in the grace period"),
            // Only in the earlier month, only in the later month.
            Line("HIST-A1", 2, customer, "GONE", 40, quantity: 4), Line("HIST-B1", 5, customer, "NEW", 9.99m, "new", quantity: 1));
        var (status, body) = await Get(admin, customer.Id, a, b);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(Label(a), body.GetProperty("from").GetString());
        var p1 = Row(body, "EUR", "monthly", "P1");
        Assert.Equal(100m, p1.GetProperty("from").GetProperty("amount").GetDecimal());
        Assert.Equal(10m, p1.GetProperty("from").GetProperty("quantity").GetDecimal());
        var later = p1.GetProperty("to");
        Assert.Equal(120m + 15.5m - 20 - 4, later.GetProperty("amount").GetDecimal());
        Assert.Equal(4, later.GetProperty("lines").GetInt32());
        Assert.Equal(-24m, later.GetProperty("credit").GetDecimal());
        Assert.Equal(2, later.GetProperty("creditLines").GetInt32());
        Assert.Equal(15.5m, later.GetProperty("change").GetDecimal());
        // The quantity is the seats of regular charges: the 12 of the first line plus the 2 of the negative cycle charge are not counted twice.
        Assert.Equal(12m, later.GetProperty("quantity").GetDecimal());
        Assert.Equal(111.5m - 100m, p1.GetProperty("difference").GetDecimal());
        var gone = Row(body, "EUR", "monthly", "GONE");
        Assert.Equal(0, gone.GetProperty("to").GetProperty("lines").GetInt32());
        Assert.Equal(-40m, gone.GetProperty("difference").GetDecimal());
        Assert.Equal(JsonValueKind.Null, gone.GetProperty("to").GetProperty("quantity").ValueKind);
        Assert.Equal(9.99m, Row(body, "EUR", "monthly", "NEW").GetProperty("difference").GetDecimal());
        var total = Assert.Single(body.GetProperty("totals").EnumerateArray());
        Assert.Equal(140m, total.GetProperty("from").GetDecimal());
        Assert.Equal(111.5m + 9.99m, total.GetProperty("to").GetDecimal());
        Assert.Equal(111.5m + 9.99m - 140m, total.GetProperty("difference").GetDecimal());
    }

    [Fact]
    public async Task Currencies_are_never_added_or_compared()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(9), Month(8));
        await Store(Invoice("CUR-A1", a), Invoice("CUR-B1", b), Invoice("CUR-B2", b, "USD"),
            Line("CUR-A1", 1, customer, "P1", 50), Line("CUR-B1", 1, customer, "P1", 60),
            Line("CUR-B2", 1, customer, "P1", 70), Line("CUR-B2", 2, customer, "USDONLY", 30));
        var (_, body) = await Get(admin, customer.Id, a, b);
        Assert.Equal(10m, Row(body, "EUR", "monthly", "P1").GetProperty("difference").GetDecimal());
        // The same product in a second currency is a second row. The earlier month has no USD invoice: no data, not zero.
        var usd = Row(body, "USD", "monthly", "P1");
        Assert.Equal(JsonValueKind.Null, usd.GetProperty("from").ValueKind);
        Assert.Equal(70m, usd.GetProperty("to").GetProperty("amount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, usd.GetProperty("difference").ValueKind);
        var totals = body.GetProperty("totals").EnumerateArray().ToDictionary(t => t.GetProperty("currency").GetString()!);
        Assert.Equal(2, totals.Count);
        Assert.Equal(60m, totals["EUR"].GetProperty("to").GetDecimal());
        Assert.Equal(100m, totals["USD"].GetProperty("to").GetDecimal());
        Assert.Equal(JsonValueKind.Null, totals["USD"].GetProperty("from").ValueKind);
        Assert.Equal(JsonValueKind.Null, totals["USD"].GetProperty("difference").ValueKind);
        Assert.Equal("USD", body.GetProperty("months").EnumerateArray().Single(m => m.GetProperty("month").GetString() == Label(b))
            .GetProperty("currencies")[1].GetString());
    }

    [Fact]
    public async Task Charges_billed_once_stay_apart_from_monthly_charges()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(7), Month(6));
        await Store(Invoice("FRQ-A1", a), Invoice("FRQ-B1", b),
            Line("FRQ-A1", 1, customer, "P1", 10), Line("FRQ-B1", 1, customer, "P1", 10),
            // One yearly charge in the later month. It must not turn into a jump of the monthly row.
            Line("FRQ-B1", 2, customer, "P1", 1200, "renew", frequency: "Annual"),
            Line("FRQ-B1", 3, customer, "P2", 3000, "new", frequency: "Triennial"),
            Line("FRQ-B1", 4, customer, "P3", 5, "new", frequency: "OneTime"), Line("FRQ-B1", 5, customer, "P4", 8, "new", frequency: ""));
        var (_, body) = await Get(admin, customer.Id, a, b);
        Assert.Equal(0m, Row(body, "EUR", "monthly", "P1").GetProperty("difference").GetDecimal());
        Assert.Equal(1200m, Row(body, "EUR", "once", "P1").GetProperty("difference").GetDecimal());
        Assert.Equal(3000m, Row(body, "EUR", "once", "P2").GetProperty("difference").GetDecimal());
        Assert.Equal(5m, Row(body, "EUR", "other", "P3").GetProperty("difference").GetDecimal());
        Assert.Equal(8m, Row(body, "EUR", "other", "P4").GetProperty("difference").GetDecimal());
        var totals = body.GetProperty("totals").EnumerateArray().ToDictionary(t => t.GetProperty("frequency").GetString()!);
        Assert.Equal(0m, totals["monthly"].GetProperty("difference").GetDecimal());
        Assert.Equal(4200m, totals["once"].GetProperty("difference").GetDecimal());
        Assert.Equal(13m, totals["other"].GetProperty("difference").GetDecimal());
    }

    [Fact]
    public async Task A_month_without_an_invoice_is_no_data_and_an_unverified_invoice_is_left_out()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, gap, unverified, b) = (Month(22), Month(21), Month(20), Month(19));
        await Store(Invoice("GAP-A1", a), Invoice("GAP-C1", unverified, complete: false), Invoice("GAP-B1", b), Invoice("GAP-B2", b, complete: false),
            Line("GAP-A1", 1, customer, "P1", 10), Line("GAP-C1", 1, customer, "P1", 999),
            Line("GAP-B1", 1, customer, "P1", 12), Line("GAP-B2", 1, customer, "P1", 888));
        var (_, missing) = await Get(admin, customer.Id, a, gap);
        Assert.Empty(missing.GetProperty("rows").EnumerateArray());
        Assert.Empty(missing.GetProperty("totals").EnumerateArray());
        string State(JsonElement body, DateOnly month) => body.GetProperty("months").EnumerateArray().Single(m => m.GetProperty("month").GetString() == Label(month)).GetProperty("state").GetString()!;
        Assert.Equal("none", State(missing, gap));
        Assert.Equal("data", State(missing, a));
        var (_, onlyUnverified) = await Get(admin, customer.Id, a, unverified);
        Assert.Equal("unverified", State(onlyUnverified, unverified));
        Assert.Empty(onlyUnverified.GetProperty("rows").EnumerateArray());
        // A month with a verified and an unverified invoice counts the verified one only and reports the other.
        var (_, mixed) = await Get(admin, customer.Id, a, b);
        Assert.Equal(2m, Row(mixed, "EUR", "monthly", "P1").GetProperty("difference").GetDecimal());
        var month = mixed.GetProperty("months").EnumerateArray().Single(m => m.GetProperty("month").GetString() == Label(b));
        Assert.Equal(2, month.GetProperty("invoices").GetInt32());
        Assert.Equal(1, month.GetProperty("unverified").GetInt32());
    }

    [Fact]
    public async Task Lines_without_a_customer_are_counted_and_named_but_never_assigned()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(17), Month(16));
        await Store(Invoice("ORP-A1", a), Invoice("ORP-B1", b),
            Line("ORP-A1", 1, customer, "P1", 10), Line("ORP-B1", 1, customer, "P1", 10),
            Line("ORP-B1", 2, null, "P1", 500), Line("ORP-B1", 3, null, "P9", 7), Line("ORP-A1", 2, null, "P1", 1));
        var (_, body) = await Get(admin, customer.Id, a, b);
        Assert.Equal(0m, Row(body, "EUR", "monthly", "P1").GetProperty("difference").GetDecimal());
        Assert.DoesNotContain(body.GetProperty("rows").EnumerateArray(), r => r.GetProperty("productId").GetString() == "P9");
        var later = body.GetProperty("unassigned").EnumerateArray().Single(u => u.GetProperty("month").GetString() == Label(b));
        Assert.Equal(2, later.GetProperty("lines").GetInt32());
        Assert.Equal("ORP-B1", Assert.Single(later.GetProperty("numbers").EnumerateArray()).GetString());
        Assert.Equal(1, body.GetProperty("unassigned").EnumerateArray().Single(u => u.GetProperty("month").GetString() == Label(a)).GetProperty("lines").GetInt32());
    }

    [Fact]
    public async Task Two_customers_are_kept_apart()
    {
        var admin = await host.AddPartnerAsync();
        var one = (await host.AddCustomerAsync()).Customer;
        var two = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(15), Month(14));
        await Store(Invoice("TWO-A1", a), Invoice("TWO-B1", b),
            Line("TWO-A1", 1, one, "P1", 10), Line("TWO-B1", 1, one, "P1", 20),
            Line("TWO-A1", 2, two, "P1", 1000), Line("TWO-B1", 2, two, "P1", 3000), Line("TWO-B1", 3, two, "SECRET", 5));
        var (_, first) = await Get(admin, one.Id, a, b);
        Assert.Equal(10m, Row(first, "EUR", "monthly", "P1").GetProperty("difference").GetDecimal());
        Assert.DoesNotContain("SECRET", first.GetRawText());
        Assert.Equal(20m, Assert.Single(first.GetProperty("totals").EnumerateArray()).GetProperty("to").GetDecimal());
        var (_, second) = await Get(admin, two.Id, a, b);
        Assert.Equal(2000m, Row(second, "EUR", "monthly", "P1").GetProperty("difference").GetDecimal());
        Assert.Equal(3005m, Assert.Single(second.GetProperty("totals").EnumerateArray()).GetProperty("to").GetDecimal());
    }

    [Fact]
    public async Task Without_a_choice_the_two_latest_months_with_verified_invoices_are_compared()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        // The current month has only an unverified invoice, so the two months before it are the latest.
        await Store(Invoice("DEF-A1", Month(2)), Invoice("DEF-B1", Month(1)), Invoice("DEF-C1", Month(0), complete: false));
        var (_, now) = await Get(admin, customer.Id);
        Assert.Equal(Label(Month(2)), now.GetProperty("from").GetString());
        Assert.Equal(Label(Month(1)), now.GetProperty("to").GetString());
        Assert.Equal(24, now.GetProperty("months").GetArrayLength());
    }

    [Fact]
    public async Task Products_without_an_id_are_told_apart_by_name()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(13), Month(12));
        PartnerInvoiceLine Unnamed(string number, int line, string name, decimal amount)
        {
            var row = Line(number, line, customer, "", amount, sku: "");
            row.ProductName = name;
            return row;
        }
        await Store(Invoice("NOID-A1", a), Invoice("NOID-B1", b), Unnamed("NOID-A1", 1, "Fictional Lark", 10), Unnamed("NOID-B1", 1, "Fictional Lark", 13),
            Unnamed("NOID-A1", 2, "Fictional Wren", 100), Unnamed("NOID-B1", 2, "Fictional Wren", 90));
        var (_, body) = await Get(admin, customer.Id, a, b);
        Assert.Equal([("Fictional Wren", -10m), ("Fictional Lark", 3m)], body.GetProperty("rows").EnumerateArray()
            .Select(r => (r.GetProperty("productName").GetString()!, r.GetProperty("difference").GetDecimal())));
    }

    [Fact]
    public async Task Rows_without_a_difference_never_push_out_a_real_one()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(3), Month(2));
        var rows = new List<object> { Invoice("MIX-A1", a), Invoice("MIX-B1", b), Invoice("MIX-B2", b, "USD"),
            Line("MIX-A1", 1, customer, "P1", 10), Line("MIX-B1", 1, customer, "P1", 11) };
        for (var p = 0; p < PartnerInvoiceHistory.MaxRows; p++) rows.Add(Line("MIX-B2", p + 1, customer, "USD" + p, 1000));
        await Store(rows.ToArray());
        var (_, body) = await Get(admin, customer.Id, a, b);
        Assert.Equal(PartnerInvoiceHistory.MaxRows, body.GetProperty("rows").GetArrayLength());
        Assert.Equal(1, body.GetProperty("omitted").GetInt32());
        Assert.Equal(1m, body.GetProperty("rows")[0].GetProperty("difference").GetDecimal());
    }

    [Fact]
    public async Task A_large_month_is_summed_in_the_database_and_the_list_is_bounded()
    {
        var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync()).Customer;
        var (a, b) = (Month(5), Month(4));
        var rows = new List<object> { Invoice("BIG-A1", a), Invoice("BIG-B1", b) };
        // 650 products with four lines each in the later month, one line each in the earlier month: 3,250 lines.
        for (var p = 0; p < 650; p++)
        {
            rows.Add(Line("BIG-A1", p + 1, customer, "BIG" + p.ToString("D3"), 1));
            for (var n = 0; n < 4; n++) rows.Add(Line("BIG-B1", p * 4 + n + 1, customer, "BIG" + p.ToString("D3"), 2 + p));
        }
        await Store(rows.ToArray());
        var (_, body) = await Get(admin, customer.Id, a, b);
        Assert.Equal(PartnerInvoiceHistory.MaxRows, body.GetProperty("rows").GetArrayLength());
        Assert.True(body.GetProperty("truncated").GetBoolean());
        Assert.Equal(150, body.GetProperty("omitted").GetInt32());
        // The largest differences come first. The totals cover all 650 products, not only the rows shown.
        Assert.Equal("BIG649", body.GetProperty("rows")[0].GetProperty("productId").GetString());
        var total = Assert.Single(body.GetProperty("totals").EnumerateArray());
        Assert.Equal(650m, total.GetProperty("from").GetDecimal());
        Assert.Equal(4m * Enumerable.Range(0, 650).Sum(p => 2 + p), total.GetProperty("to").GetDecimal());
        Assert.Equal(650, total.GetProperty("fromLines").GetInt32());
        Assert.Equal(2600, total.GetProperty("toLines").GetInt32());
    }
}

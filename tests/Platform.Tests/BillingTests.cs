using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.Files;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class BillingTests
{
    [Fact]
    public void Damaged_zip_with_still_valid_price_is_rejected()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("prices.csv", CompressionLevel.NoCompression).Open());
            writer.Write(Header + Row);
        }
        var bytes = buffer.ToArray();
        bytes[bytes.AsSpan().IndexOf("120.06"u8)] = (byte)'9';
        using var damaged = new MemoryStream(bytes);
        Assert.Throws<BillingError>(() => PriceListReader.Read(damaged, Upload("prices.zip"), _ => { }, TestContext.Current.CancellationToken));
    }

    internal const string Header = "ProductId,SkuId,TermDuration,BillingPlan,Market,Currency,UnitPrice,EffectiveStartDate,EffectiveEndDate,Segment,ERP Price,Extra\n";
    internal const string Row = "FICT-1,1,P1Y,Monthly,AT,EUR,120.06,2021-01-01,,Commercial,132,Fictional product\n";
    private static PriceListUpload Upload(string name = "fiction.csv") => new() { Market = "AT", Month = Regions.Month, FileName = name, Sha256 = "" };
    private static List<PriceListItem> Parse(string content)
    {
        var rows = new List<PriceListItem>();
        PriceListReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(content)), Upload(), rows.Add, TestContext.Current.CancellationToken);
        return rows;
    }

    [Theory]
    [InlineData("P1M", "Monthly", 120.06)]
    [InlineData("P1Y", "Monthly", 10.01)]
    [InlineData("P1Y", "Annual", 120.06)]
    [InlineData("P3Y", "Monthly", 3.34)]
    [InlineData("P3Y", "Annual", 40.02)]
    [InlineData("P3Y", "Triennial", 120.06)]
    public void Whole_term_is_rounded_per_unit_before_quantity(string term, string plan, decimal expected)
    {
        var row = Parse(Header + Row.Replace("P1Y", term).Replace("Monthly", plan)).Single();
        var result = Pricing.Calculate(row, 0, 7)!;
        Assert.Equal(expected, result.SellingPrice);
        Assert.Equal(expected * 7, result.Total);
        Assert.Null(Pricing.Calculate(row, null, 3)!.SellingPrice);
        Assert.True(Pricing.Calculate(row, 1000, 1)!.AboveErp);
        Assert.Null(Pricing.Calculate(row, -1, 1));
        Assert.Null(Pricing.Calculate(row, 1000.01m, 1));
        Assert.Null(Pricing.Calculate(row, 0.001m, 1));
        Assert.True(Pricing.ValidMarkup(10.01m));
        Assert.Null(Pricing.Calculate(row, 0, 0));
        row.BillingPlan = "NONE";
        Assert.Null(Pricing.Calculate(row, 0, 1));
    }

    [Fact]
    public void Normalises_numeric_SKUs_only_and_separates_periods_and_currencies()
    {
        Assert.Equal("1", Pricing.Sku("0001"));
        Assert.Equal("0", Pricing.Sku("0000"));
        Assert.Equal("00A", Pricing.Sku("00a"));
        var rows = Parse("\uFEFF" + Header + Row + Row);
        Assert.Equal(120.06m, Pricing.Match(rows, 1, Regions.Month)!.UnitPrice);
        rows[1].TierMin = 2;
        Assert.Equal(2, Pricing.Match(rows, 1, Regions.Month)!.RowNumber);
        var line = new CustomerLine(Guid.NewGuid(), "Fictional", 1, "ANNUAL", null, true, 12m, 12m, "EUR");
        var totals = Pricing.Totals([line, line, line with { Currency = "GBP" }, line with { BillingCycle = "MONTHLY" }, line with { Total = null }]);
        Assert.Equal(3, totals.Length);
        Assert.Equal(24m, totals[0].Amount);
    }

    private const string ApiHeader = """
        "ProductTitle","ProductId","SkuId","SkuTitle","Publisher","SkuDescription","UnitOfMeasure","TermDuration","BillingPlan","Market","Currency","UnitPrice","PricingTierRangeMin","PricingTierRangeMax","EffectiveStartDate","EffectiveEndDate","Tags","ERP Price"
        """;
    private const string ApiRow = """
        "Fictional Nimbus","FICT-1","0001","Nimbus","Fictional Labs","Fictional license","Seat","P1Y","Annual","AT","EUR","116.4","","","2/1/2019 12:00:00 AM","2/4/2021 8:35:31 PM","License","146"
        """;

    [Fact]
    public void Documented_18_column_header_accepts_US_timestamps_and_defaults_absent_segment()
    {
        var row = Assert.Single(Parse($"\uFEFF{ApiHeader}\n{ApiRow}\n"));
        Assert.Equal(new DateOnly(2019, 2, 1), row.EffectiveStart);
        Assert.Equal(new DateOnly(2021, 2, 4), row.EffectiveEnd);
        Assert.Equal("COMMERCIAL", row.Segment);
        Assert.Equal("1", row.SkuId);
        Assert.Equal(116.4m, row.UnitPrice);
    }

    [Fact]
    public void Dashboard_22_columns_ignore_quoted_changes_and_allow_empty_plan_or_term()
    {
        var header = "\"ChangeIndicator\"," + ApiHeader.Replace("\"Tags\"", "\"EndofSaleDate\",\"Tags\"") +
            ",\"Previous Value\",\"LastUpdatedDate\"";
        var sample = """
            "Change","Fictional Nimbus","FICT-1","0001","Nimbus","Fictional Labs","Fictional license","Seat","","","AT","EUR","116.4","","","2/1/2023 0:00","11/30/9999 23:59","","License","146","{""Old"": ""23"", ""Other"": ""29""}","2021-11-03T06:57:30.0682597Z"
            """;
        var row = Assert.Single(Parse(header + "\n" + sample));
        Assert.Equal(new DateOnly(2023, 2, 1), row.EffectiveStart);
        Assert.Equal(new DateOnly(9999, 11, 30), row.EffectiveEnd);
        Assert.Null(Pricing.Calculate(row, 10m, 1));
        Assert.Equal(new DateOnly(1753, 2, 1), Parse(header + "\n" + sample.Replace("2023", "1753")).Single().EffectiveStart);
    }

    [Fact]
    public void Overlap_uses_earliest_expiry_then_latest_start_and_conflicting_duplicates_are_unpriced()
    {
        var first = Row.Replace("2021-01-01,", "2021-10-01,2021-11-03T06:57:30.0682597Z");
        var second = Row.Replace("2021-01-01,", "2021-11-01,9999-12-31").Replace("120.06", "140");
        var rows = Parse(Header + first + second + second);
        Assert.Equal(120.06m, Pricing.Match(rows, 1, new DateOnly(2021, 11, 2))!.UnitPrice);
        Assert.Equal(140m, Pricing.Match(rows, 1, new DateOnly(2021, 11, 4))!.UnitPrice);
        Assert.Null(Pricing.Match(rows, 1, new DateOnly(2021, 9, 30)));
        rows[2].UnitPrice = 141;
        Assert.Null(Pricing.Match(rows, 1, new DateOnly(2021, 11, 4)));
    }

    [Fact]
    public void Invalid_files_have_safe_messages_and_named_columns()
    {
        Assert.Contains("UnitPrice", Assert.Throws<BillingError>(() => Parse(Header.Replace("UnitPrice", "Unit") + Row)).Message);
        foreach (var bad in new[] { Row.Replace("120.06", "-42"), Row.Replace("120.06", "private-row-text"), Row.Replace("AT,", "DE,"),
            Row.Replace("2021-01-01", "never"), Row.Replace(",,", ",2020-01-01,"), Row.Replace("EUR", "E"), "a,b\n", "\"broken", Row + new string(',', 300000) })
        {
            var error = Assert.Throws<BillingError>(() => Parse(Header + bad));
            Assert.Contains("row", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-row-text", error.Message);
        }
        Assert.Throws<BillingError>(() => Parse(Header));
        Assert.Throws<BillingError>(() => Parse(Header.Replace("Extra", "SKUID") + Row));
        Assert.Throws<BillingError>(() => PriceListReader.Read(new MemoryStream([0xff, 0xfe, 0]), Upload(), _ => { }, CancellationToken.None));
        Assert.False(PriceListReader.ValidName("../bad.csv"));
        Assert.False(PriceListReader.ValidName("bad.txt"));
        Assert.False(PriceListReader.ValidName("prices.xlsx"));
    }

    [Theory]
    [InlineData("list.csv", 1, false, true)]
    [InlineData("../list.csv", 1, false, false)]
    [InlineData("folder/list.csv", 1, false, false)]
    [InlineData("list.csv", 2, false, false)]
    [InlineData("list.csv", 1, true, false)]
    [InlineData("list.exe", 1, false, false)]
    [InlineData("list.csv", 0, false, false)]
    public void Zip_only_accepts_a_single_safe_csv(string name, int count, bool bomb, bool valid)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            for (var i = 0; i < count; i++)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(bomb ? new string('X', 1_000_000) : Header + Row);
            }
        }
        buffer.Position = 0;
        int Read() => PriceListReader.Read(buffer, Upload("fiction.zip"), _ => { }, TestContext.Current.CancellationToken);
        if (valid) Assert.Equal(1, Read());
        else Assert.Throws<BillingError>(() => Read());
    }
}

public sealed class BillingDatabaseTests(DatabaseFactory host, ITestOutputHelper output) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Admin = "/api/v1/admin/billing";
    private static string Own(SignedInCustomer c) => $"/api/v1/customers/{c.Customer.Id}/billing";
    private const string Price = "/price?productId=FICT-1&skuId=0001";
    private static async Task<JsonElement> Get(HttpClient client, string path) => await client.GetFromJsonAsync<JsonElement>(path, Token);
    private static async Task<JsonElement> Post(HttpClient client, string path, object payload)
    {
        using var response = await client.PostAsJsonAsync(Admin + path, payload, Token);
        return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
    }
    internal static async Task<Guid> Import(HttpClient client, string body, string market = "AT")
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{Admin}/uploads?market={market}&month={Regions.Month:yyyy-MM}")
        {
            Content = new StringContent(body)
        };
        message.Headers.Add("X-File-Name", "fiction.csv");
        using var response = await client.SendAsync(message, Token);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Admin_only_changes_and_customer_scope_are_enforced_before_parsing()
    {
        var customer = await host.AddCustomerAsync();
        var other = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["costs"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(Own(customer) + Price, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync(Own(customer) + "/estimate", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(Admin + "/lists", Token)).StatusCode);
        foreach (var client in new[] { customer.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        foreach (var path in new[] { "/markup", "/uploads", $"/lists/{Guid.NewGuid()}/activate", "/region", "/customers/" + customer.Customer.Id })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Admin + path, new { }, Token)).StatusCode);
    }

    [Theory]
    [InlineData("Customer.Viewer", false, false, "autopilot,licenses,azure,prices")]
    [InlineData("Customer.DeviceOperator", true, false, "autopilot")]
    [InlineData("Customer.LicenseManager", false, true, "licenses,azure,prices")]
    [InlineData("Customer.BillingReader", false, false, "costs,azure-costs")]
    [InlineData("Customer.Admin", true, true, "autopilot,licenses,azure,costs,azure-costs,prices")]
    public async Task Each_customer_role_opens_only_its_own_areas(string role, bool devices, bool licenses, string areas)
    {
        var customer = await host.AddCustomerAsync(role, c =>
        {
            c.AllowedModules = ["autopilot", "licenses", "azure", "costs", "azure-costs", "prices"];
            c.LicensesCommerceMode = "approval_required";
            c.LicensesSyncEnabled = true;
            c.LicensesLastSyncAttemptAt = DateTimeOffset.UtcNow;
            c.LicensesLastSyncStatus = "failed";
            c.LicensesLastSyncError = "Sync text";
        });
        var root = $"/api/v1/customers/{customer.Customer.Id}";
        async Task<HttpStatusCode> Status(string path) => (await customer.Client.GetAsync(root + path, Token)).StatusCode;

        // Reading an operation or starting one takes the same right.
        Assert.Equal(devices ? HttpStatusCode.OK : HttpStatusCode.Forbidden, await Status("/devices/autopilot/operations"));
        var request = await customer.Client.PostAsJsonAsync(root + "/licenses/actions",
            new { actionType = "buy", targetOfferId = "FICT-1:0001", requestedQuantity = 5 }, Token);
        Assert.Equal(licenses ? HttpStatusCode.OK : HttpStatusCode.Forbidden, request.StatusCode);
        var open = areas.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (open.Contains("licenses"))
            Assert.Equal(licenses, (await Get(customer.Client, root + "/licenses/capabilities")).GetProperty("canManageActions").GetBoolean());
        foreach (var (path, module) in new[]
        {
            ("/devices/autopilot/capabilities", "autopilot"), ("/licenses/subscriptions", "licenses"), ("/licenses/actions", "licenses"),
            ("/licenses/catalog", "licenses"), ("/azure/actions", "azure"), ("/billing/prices?product=FICT:1", "prices"), ("/billing/estimate", "costs"), ("/azure/costs", "azure-costs"),
        })
        {
            var response = await customer.Client.GetAsync(root + path, Token);
            Assert.True(response.StatusCode == (open.Contains(module) ? HttpStatusCode.OK : HttpStatusCode.Forbidden), $"{path}: {(int)response.StatusCode}");
            if (!open.Contains(module)) Assert.Contains("Your role does not include this area.", await response.Content.ReadAsStringAsync(Token));
        }
        foreach (var path in new[] { "/api/me", "/api/v1/me" })
        {
            var me = (await Get(customer.Client, path)).GetProperty("customer");
            Assert.Equal(open.Contains("licenses"), me.GetProperty("licensesSyncEnabled").GetBoolean());
            Assert.Equal(open.Contains("licenses") ? "failed" : null, me.GetProperty("licensesLastSyncStatus").GetString());
            Assert.Equal(open.Contains("licenses") ? "Sync text" : null, me.GetProperty("licensesLastSyncError").GetString());
            Assert.Equal(open.Contains("licenses"), me.GetProperty("licensesLastSyncAttemptAt").ValueKind != JsonValueKind.Null);
            Assert.Equal(open.Contains("azure") ? "approval_required" : "view_only", me.GetProperty("licensesCommerceMode").GetString());
        }
        // Reading devices is not enough to upload any. The refusal comes before the file is looked at.
        var upload = await customer.Client.PostAsync(root + "/devices/autopilot/batches", new MultipartFormDataContent { { new StringContent("x"), "note" } }, Token);
        Assert.Equal(devices ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden, upload.StatusCode);
        var manifest = await Get(customer.Client, "/api/v1/modules");
        Assert.Equal(open.Order(), manifest.EnumerateArray().Where(m => m.GetProperty("enabled").GetBoolean()).Select(m => m.GetProperty("key").GetString()!).Order());
        var alerts = (await Get(customer.Client, root + "/attention")).GetProperty("customers")[0];
        Assert.Equal(open.Contains("autopilot"), alerts.GetProperty("devices").ValueKind != JsonValueKind.Null);
        Assert.Equal(open.Contains("licenses"), alerts.GetProperty("licenses").ValueKind != JsonValueKind.Null);
        // No customer role opens the partner console.
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(Admin + "/settings", Token)).StatusCode);

        // With every module off, a role still learns only about its own areas.
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.AllowedModules, Array.Empty<string>()), Token));
        foreach (var (path, module) in new[] { ("/devices/autopilot/capabilities", "autopilot"), ("/licenses/actions", "licenses"), ("/billing/estimate", "costs") })
        {
            var response = await customer.Client.GetAsync(root + path, Token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains(open.Contains(module) ? "This module is not enabled for your customer." : "Your role does not include this area.",
                await response.Content.ReadAsStringAsync(Token));
        }
        var closed = (await Get(customer.Client, "/api/me")).GetProperty("customer");
        Assert.False(closed.GetProperty("licensesSyncEnabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("licensesLastSyncError").ValueKind);
        Assert.Equal("view_only", closed.GetProperty("licensesCommerceMode").GetString());
    }

    [Theory]
    [InlineData("Customer.LicenseManager+Customer.BillingReader")]
    [InlineData("Customer.DeviceOperator+Customer.LicenseManager")]
    [InlineData("Customer.Unknown")]
    public async Task Old_customer_role_claims_cannot_open_any_area(string role)
    {
        var customer = await host.AddLegacyCustomerAsync(role);
        foreach (var path in new[] { "/api/me", "/api/v1/modules", $"/api/v1/customers/{customer.Customer.Id}/licenses/actions" })
            Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(path, Token)).StatusCode);
    }

    [Fact]
    public async Task An_unknown_partner_role_opens_no_area()
    {
        var customer = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["autopilot", "licenses", "azure", "costs", "prices"]);
        var unknown = await host.AddPartnerAsync("Partner.Unknown");
        foreach (var path in new[] { "/ping", "/attention", "/activity", "/devices/autopilot/capabilities", "/licenses/actions", "/azure/actions", "/billing/estimate" })
            Assert.Equal(HttpStatusCode.Forbidden, (await unknown.GetAsync($"/api/v1/customers/{customer.Customer.Id}{path}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await (await host.AddPartnerAsync("Partner.DeviceOperator")).GetAsync($"/api/v1/customers/{customer.Customer.Id}/attention", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await unknown.GetAsync("/api/v1/modules", Token)).StatusCode);

        ResolvedRequestContext With(params string[] roles) => new() { IsPartnerUser = true, Roles = roles, AllowedModules = ["licenses"] };
        Assert.False(With("Partner.Unknown", "Customer.Admin").CanOpen("licenses"));
        Assert.False(With("Partner.Unknown", "Partner.DeviceOperator").CanOpen("licenses"));
        Assert.True(With("Partner.DeviceOperator").CanOpen("autopilot"));
        Assert.True(With("Partner.DeviceOperator", "Partner.Admin").CanOpen("licenses"));
    }

    [Fact]
    public async Task A_partner_device_operator_reaches_devices_and_nothing_else()
    {
        var customer = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["autopilot", "licenses", "azure", "costs", "prices"];
            c.LicensesLastSyncError = "Sync text";
        });
        var client = await host.AddPartnerAsync("Partner.DeviceOperator");
        var id = customer.Customer.Id;
        foreach (var path in new[] { $"/api/v1/customers/{id}/licenses/actions", $"/api/v1/customers/{id}/azure/actions", $"/api/v1/customers/{id}/billing/estimate",
            $"/api/v1/customers/{id}/licenses/catalog", $"/api/v1/admin/customers/{id}/licenses/catalog", $"/api/v1/admin/customers/{id}/licenses/actions",
            $"/api/v1/admin/customers/{id}/licenses/subscriptions", $"/api/v1/admin/customers/{id}/azure/actions", $"/api/v1/admin/customers/{id}/azure/subscriptions",
            "/api/v1/admin/licenses/export", "/api/v1/admin/licenses/sync/schedule", Admin + "/lists", Admin + "/settings", Admin + "/customers",
            Admin + $"/customers/{id}/estimate", $"/api/admin/customers/{id}", "/api/v1/admin/notifications", "/api/v1/admin/general", "/api/v1/admin/updates" })
            Assert.True((await client.GetAsync(path, Token)).StatusCode == HttpStatusCode.Forbidden, path);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchAsJsonAsync($"/api/admin/customers/{id}/modules", new { allowedModules = Array.Empty<string>() }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/admin/customers/{id}/suspend", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/admin/customers", new { name = "New", tenantId = Guid.NewGuid().ToString() }, Token)).StatusCode);

        foreach (var path in new[] { $"/api/v1/admin/customers/{id}/devices/autopilot/capabilities", $"/api/v1/customers/{id}/devices/autopilot/capabilities",
            $"/api/v1/admin/customers/{id}/devices/autopilot/operations", "/api/v1/admin/attention", "/api/v1/admin/activity", "/api/me" })
            Assert.True((await client.GetAsync(path, Token)).StatusCode == HttpStatusCode.OK, path);
        var row = (await Get(client, "/api/admin/customers")).EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == id);
        Assert.Equal(["autopilot"], row.GetProperty("allowedModules").EnumerateArray().Select(m => m.GetString()));
        Assert.DoesNotContain("Sync text", row.GetRawText());
    }

    [Fact]
    public async Task A_recorded_role_keeps_its_exact_name()
    {
        var customer = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var user = await host.UseDatabaseAsync(db => db.Users.Where(u => u.CustomerId == customer.Customer.Id).Select(u => u.Id).SingleAsync(Token));
        var root = $"/api/admin/customers/{customer.Customer.Id}";
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"{root}/users/{user}/role", new { role = "customer.billingreader" }, Token)).StatusCode);
        using var saved = await admin.PostAsJsonAsync($"{root}/users/{user}/role", new { role = "Customer.BillingReader" }, Token);
        saved.EnsureSuccessStatusCode();
        Assert.Equal("Customer.BillingReader", (await Get(admin, root)).GetProperty("users")[0].GetProperty("role").GetString());
        Assert.False((await admin.PostAsJsonAsync($"{root}/users/{user}/role", new { role = "Partner.Admin" }, Token)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Azure_markup_inherits_only_when_cleared_and_old_clients_preserve_it()
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["azure", "costs"]);
        var id = customer.Customer.Id;
        var path = "/customers/" + id;
        var report = $"/api/v1/customers/{id}/azure/costs";
        async Task<decimal?> Effective() => (await Get(admin, Admin + "/customers")).EnumerateArray()
            .Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("effectiveAzureMarkup").Deserialize<decimal?>();
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(report, Token)).StatusCode);
        Assert.False((await Get(admin, $"/api/v1/admin/customers/{id}/azure/costs")).GetProperty("portalVisible").GetBoolean());
        await Post(admin, "/markup", new { markupPercent = 10, azureMarkupPercent = 25.75m });
        await Post(admin, "/markup", new { markupPercent = 12 });
        await Post(admin, path, new { markupPercent = 15, market = "AT", azureEnabled = true, enabled = false });
        Assert.Equal(25.75m, await Effective());
        Assert.Equal(HttpStatusCode.OK, (await customer.Client.GetAsync(report, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(Own(customer) + "/estimate", Token)).StatusCode);
        await Post(admin, path, new { markupPercent = 15, market = "AT", azureMarkupPercent = 0 });
        await Post(admin, path, new { markupPercent = 18, market = "AT" });
        Assert.Equal(0m, await Effective());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Admin + path,
            new { markupPercent = 1, market = "AT", azureMarkupPercent = 1.001m }, Token)).StatusCode);
        await Post(admin, path, new { markupPercent = 18, market = "AT", azureMarkupPercent = (decimal?)null });
        Assert.Equal(25.75m, await Effective());
        await Post(admin, "/markup", new { markupPercent = 12, azureMarkupPercent = (decimal?)null });
        Assert.Equal(18m, await Effective());
        await Post(admin, path, new { markupPercent = (decimal?)null, market = "AT" });
        Assert.Equal(12m, await Effective());
        await Post(admin, "/markup", new { markupPercent = (decimal?)null });
        Assert.Null(await Effective());
    }

    [Fact]
    public async Task A_form_opened_before_another_price_change_cannot_overwrite_it()
    {
        var admin = await host.AddPartnerAsync();
        var id = (await host.AddCustomerAsync()).Customer.Id;
        async Task<HttpStatusCode> Send(string path, object body) => (await admin.PostAsJsonAsync(Admin + path, body, Token)).StatusCode;
        await Post(admin, "/markup", new { markupPercent = 10, azureMarkupPercent = 20 });
        var opened = new { markupPercent = 10.00m, azureMarkupPercent = 20m };
        Assert.Equal(HttpStatusCode.OK, await Send("/markup", new { markupPercent = 10, azureMarkupPercent = 30, original = opened }));
        Assert.Equal(HttpStatusCode.Conflict, await Send("/markup", new { markupPercent = 15, azureMarkupPercent = 20, original = opened }));
        Assert.Equal(HttpStatusCode.OK, await Send("/markup", new { markupPercent = 15, azureMarkupPercent = 30, original = new { markupPercent = 10, azureMarkupPercent = 30 } }));
        Assert.Equal(HttpStatusCode.Conflict, await Send("/markup", new { markupPercent = 10, azureMarkupPercent = 35, original = new { markupPercent = 10, azureMarkupPercent = 30 } }));
        var settings = await Get(admin, Admin + "/settings");
        Assert.Equal(15m, settings.GetProperty("markupPercent").GetDecimal());
        Assert.Equal(30m, settings.GetProperty("azureMarkupPercent").GetDecimal());

        var path = "/customers/" + id;
        var empty = new { market = (string?)null, markupPercent = (decimal?)null, azureMarkupPercent = (decimal?)null };
        Assert.Equal(HttpStatusCode.OK, await Send(path, new { market = "AT", markupPercent = (decimal?)null, azureMarkupPercent = 5, original = empty }));
        Assert.Equal(HttpStatusCode.Conflict, await Send(path, new { market = (string?)null, markupPercent = 7, azureMarkupPercent = (decimal?)null, original = empty }));
        Assert.Equal(HttpStatusCode.Conflict, await Send(path, new { market = "DE", markupPercent = 7, azureMarkupPercent = 5,
            original = new { market = "DE", markupPercent = (decimal?)null, azureMarkupPercent = 5 } }));
        var saved = (await Get(admin, Admin + "/customers")).EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == id);
        Assert.Equal("AT", saved.GetProperty("market").GetString());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("markupPercent").ValueKind);
        Assert.Equal(5m, saved.GetProperty("azureMarkupPercent").GetDecimal());
    }

    [Fact]
    public async Task Store_prices_have_their_own_switch()
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["licenses", "costs"]);
        var offers = Own(customer) + "/prices?product=FICT-1:0001";
        async Task<HttpStatusCode> Status(HttpClient client, string path) => (await client.GetAsync(path, Token)).StatusCode;
        async Task<bool> Listed() => (await Get(customer.Client, "/api/v1/modules")).EnumerateArray()
            .Single(m => m.GetProperty("key").GetString() == "prices").GetProperty("enabled").GetBoolean();
        Task<JsonElement> Save(object body) => Post(admin, "/customers/" + customer.Customer.Id, body);

        Assert.Equal(HttpStatusCode.Forbidden, await Status(customer.Client, offers));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(customer.Client, Own(customer) + Price));
        Assert.Equal(HttpStatusCode.OK, await Status(customer.Client, Own(customer) + "/estimate"));
        Assert.Equal(HttpStatusCode.OK, await Status(admin, offers));
        Assert.False(await Listed());

        await Save(new { markupPercent = (decimal?)null, market = (string?)null, enabled = false, showPrices = true });
        Assert.Equal(HttpStatusCode.OK, await Status(customer.Client, offers));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(customer.Client, Own(customer) + "/estimate"));
        Assert.True(await Listed());

        // A request without the switch leaves it alone.
        await Save(new { markupPercent = 5m, market = (string?)null });
        Assert.Equal(HttpStatusCode.OK, await Status(customer.Client, offers));

        await Save(new { markupPercent = 5m, market = (string?)null, showPrices = false });
        Assert.Equal(HttpStatusCode.Forbidden, await Status(customer.Client, offers));
        Assert.Equal(["licenses"], await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == customer.Customer.Id)
            .Select(c => c.AllowedModules).SingleAsync(Token)));
    }

    [Fact]
    public async Task Batch_prices_resolve_duplicate_products_at_each_requested_tier()
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["prices"];
            c.BillingMarket = "AT";
            c.BillingMarkupPercent = 0;
        });
        var header = BillingTests.Header.Replace("Extra", "PricingTierRangeMin,PricingTierRangeMax");
        var first = BillingTests.Row.Replace("Fictional product", "1,9").Replace("120.06", "120");
        var next = BillingTests.Row.Replace("Fictional product", "10,20").Replace("120.06", "96");
        await Import(admin, header + first + next);
        var path = Own(customer) + "/prices?product=FICT-1:1";
        var legacy = (await Get(customer.Client, path)).GetProperty("items")[0];
        Assert.Equal(10, legacy.GetProperty("unitPrice").GetDecimal());
        var pairs = await Get(customer.Client, path + "&quantity=9&product=FICT-1:1&quantity=10&product=FICT-1:1&quantity=21");
        Safe(pairs);
        var rows = pairs.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal([9, 10, 21], rows.Select(r => r.GetProperty("quantity").GetInt32()));
        Assert.Equal([10m, 8m, null], rows.Select(r => r.GetProperty("unitPrice").Deserialize<decimal?>()));
        foreach (var invalid in new[] { "&quantity=0", "&quantity=-1", "&quantity=1&quantity=2", "&quantity=1&product=FICT-1:1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await customer.Client.GetAsync(path + invalid, Token)).StatusCode);
    }

    [Fact]
    public async Task Estimates_follow_regions_and_overrides_and_keep_the_old_list_on_failure()
    {
        var admin = await host.AddPartnerAsync();
        var a = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["costs", "prices", "catalog"]);
        var b = await host.AddCustomerAsync(configure: c => { c.BillingMarket = "DE"; c.AllowedModules = ["costs", "prices"]; });
        var aPath = Own(a);
        async Task<decimal?> Unit(SignedInCustomer customer)
        {
            var result = await Get(customer.Client, Own(customer) + Price);
            Safe(result);
            return result.GetProperty("unitPrice").Deserialize<decimal?>();
        }
        Task<JsonElement> Override(decimal? markup, string? market = null) =>
            Post(admin, "/customers/" + a.Customer.Id, new { markupPercent = markup, market });
        await Post(admin, "/markup", new { markupPercent = (decimal?)null });
        var six = new[] { "EUR", "GBP", "CHF", "SEK", "NOK", "DKK" };
        var body = BillingTests.Header + BillingTests.Row.Replace("120.06", "24") +
            string.Concat(six.Select(c => BillingTests.Row.Replace("2021", "2022").Replace("EUR", c))) +
            BillingTests.Row.Replace("2021", "2023").Replace(",,", ",2023-02-01,") +
            BillingTests.Row.Replace("Commercial", "Charity");
        var id = await Import(admin, body);
        Assert.Equal(9, await host.UseDatabaseAsync(db => db.PriceListItems.CountAsync(i => i.UploadId == id, Token)));
        Assert.Null(await Unit(a));
        await Post(admin, "/markup", new { markupPercent = 20m });
        Assert.Equal(12.01m, await Unit(a));
        await Post(admin, "/markup", new { markupPercent = 20m, azureMarkupPercent = 65m });
        Assert.Equal(12.01m, await Unit(a));
        await Post(admin, "/markup", new { markupPercent = 20m, azureMarkupPercent = (decimal?)null });
        Assert.Null(await Unit(b));
        foreach (var client in new[] { a.Client, admin })
        {
            var offers = await Get(client, aPath + "/prices?product=FICT-1:0001&product=FICT-1:0002");
            Safe(offers);
            Assert.Equal([12.01m, null], offers.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("unitPrice").Deserialize<decimal?>()));
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Client.GetAsync(aPath + "/prices?product=FICT-1:0001", Token)).StatusCode);
        foreach (var bad in new[] { "", "?product=FICT-1", "?product=:1", "?product=A:1:P1Y", "?product=A:1::annual",
            "?product=A:1:P1M:Monthly:extra", "?" + string.Join("&", Enumerable.Range(1, 101).Select(i => $"product=A:{i}")) })
            Assert.Equal(HttpStatusCode.BadRequest, (await a.Client.GetAsync(aPath + "/prices" + bad, Token)).StatusCode);
        var manifest = await Get(a.Client, "/api/v1/modules");
        Assert.True(manifest.EnumerateArray().Single(m => m.GetProperty("key").GetString() == "costs").GetProperty("enabled").GetBoolean());
        var german = BillingTests.Row.Replace(",AT,", ",DE,");
        string German(string currency, string term, string cycle, string price) => german.Replace("EUR", currency)
            .Replace("P1Y", term).Replace("Monthly", cycle).Replace("120.06", price);
        await Import(admin, BillingTests.Header + German("EUR", "P1Y", "Monthly", "240") +
            German("EUR", "P1Y", "Annual", "239") + German("EUR", "P1M", "Monthly", "27") +
            German("GBP", "P1Y", "Monthly", "180") + German("GBP", "P1Y", "Annual", "178") +
            German("GBP", "P1M", "Monthly", "16") + German("EUR", "P1Y", "Monthly", "12").Replace("2021", "9998"), "DE");
        Assert.Equal(24m, await Unit(b));
        await Override(0);
        Assert.Equal(10.01m, await Unit(a));
        await Override(10);
        Assert.Equal(11.01m, await Unit(a));
        async Task<decimal?> GermanPrice(string term, string plan, string segment = "Commercial")
        {
            var result = await Get(b.Client, Own(b) + Price + $"&termDuration={term}&billingPlan={plan}&segment={segment}");
            Safe(result);
            return result.GetProperty("unitPrice").Deserialize<decimal?>();
        }
        async Task PartnerCurrency(string currency)
        {
            var counts = await Post(admin, "/region/impact", new { market = "AT", currency });
            await Post(admin, "/region", new { market = "AT", currency, customers = counts.GetProperty("customers"), products = counts.GetProperty("products") });
        }
        Assert.Equal(24m, await GermanPrice("P1Y", "Monthly"));
        Assert.Equal(286.80m, await GermanPrice("P1Y", "Annual"));
        Assert.Equal(32.4m, await GermanPrice("P1M", "Monthly"));
        var choices = await Get(b.Client, Own(b) + "/prices?product=FICT-1:1&product=FICT-1:0001:p1y:Annual&product=FICT-1:1:P1M:Monthly");
        Safe(choices);
        Assert.Equal([24m, 286.80m, 32.4m], choices.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("unitPrice").GetDecimal()));
        Assert.Equal("FICT-1:0001:p1y:Annual", choices.GetProperty("items")[1].GetProperty("product").GetString());
        Assert.Null(await GermanPrice("P3Y", "Monthly"));
        Assert.Null(await GermanPrice("P1M", "Annual"));
        Assert.Null(await GermanPrice("P1Y", "Monthly", "Education"));
        await PartnerCurrency("GBP");
        Assert.Equal(18m, await GermanPrice("P1Y", "Monthly"));
        Assert.Equal(213.60m, await GermanPrice("P1Y", "Annual"));
        Assert.Equal(19.2m, await GermanPrice("P1M", "Monthly"));
        await PartnerCurrency("CHF");
        Assert.Null(await Unit(b));
        await Override(null, "DE");
        Assert.Null(await Unit(a));
        await Override(null);
        foreach (var currency in six)
        {
            await PartnerCurrency(currency);
            Assert.Equal(12.01m, await Unit(a));
            Assert.Equal(currency, (await Get(a.Client, aPath + Price)).GetProperty("currency").GetString());
        }
        await PartnerCurrency("EUR");
        await Override(null);
        Assert.Equal(12.01m, await Unit(a));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Admin + "/markup", new { markupPercent = 2.123m }, Token)).StatusCode);
        var failed = await Import(admin, body + "broken,row\n");
        Assert.Equal("failed", await host.UseDatabaseAsync(async db => (await db.PriceListUploads.SingleAsync(x => x.Id == failed, Token)).Status));
        Assert.True(await host.UseDatabaseAsync(db => db.PriceListUploads.AnyAsync(x => x.Id == id && x.Active, Token)));
        Assert.False(await host.UseDatabaseAsync(db => db.PriceListItems.AnyAsync(x => x.UploadId == failed, Token)));
        Assert.Equal(12.01m, await Unit(a));
        var lists = await Get(admin, Admin + "/lists");
        Assert.Equal(6, lists.GetProperty("countries").EnumerateArray().Single(c => c.GetProperty("market").GetString() == "AT").GetProperty("available").GetArrayLength());
        var impact = await Post(admin, "/region/impact", new { market = "DE", currency = "EUR" });
        Assert.True(impact.GetProperty("customers").GetInt32() >= 1);
        Assert.Equal(1, impact.GetProperty("products").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(Admin + "/region", new { market = "DE", currency = "EUR" }, Token)).StatusCode);
        await Post(admin, "/region", new { market = "DE", currency = "EUR", customers = impact.GetProperty("customers"), products = 1 });
        Assert.Equal(24m, await Unit(a));
        await Override(20, "AT");
        Assert.Equal(12.01m, await Unit(a));
        await host.UseDatabaseAsync(async db =>
        {
            db.LicenseSubscriptions.Add(new LicenseSubscription { Id = Guid.NewGuid(), CustomerId = a.Customer.Id,
                PartnerCenterSubscriptionId = "fiction", RawPayload = """{"commitmentEndDate":"2027-01-12T10:00:00Z"}""" });
            return await db.SaveChangesAsync(Token);
        });
        host.PartnerCenter.Subscriptions[a.Customer.PartnerCenterId] =
        [
            new() { Id = "fiction", OfferId = "FICT-1:0001:AV", BillingCycle = "monthly", TermDuration = "P1Y", Status = "active",
                Quantity = 3, FriendlyName = "Fictional Signals", AutoRenewEnabled = true, RawPayload = "{}" },
            new() { Id = "unmatched", FriendlyName = "Fictional Signals", Status = "active", Quantity = 3,
                RawPayload = """{"commitmentEndDate":"2027-01-23T23:59:59Z","commitmentEndDateTime":"2027-01-23T23:59:59Z"}""" },
            new() { Id = "unlimited", Status = "active", AutoRenewEnabled = true,
                RawPayload = """{"commitmentEndDate":"9999-12-10T00:00:00Z"}""" }
        ];
        (await admin.PostAsync($"/api/v1/admin/customers/{a.Customer.Id}/licenses/sync/run", null, Token)).EnsureSuccessStatusCode();
        var estimate = await Get(a.Client, aPath + "/estimate");
        Safe(estimate);
        Assert.Equal(36.03m, estimate.GetProperty("totals")[0].GetProperty("amount").GetDecimal());
        Assert.Equal(12, estimate.GetProperty("subscriptions")[0].GetProperty("termEnd").GetDateTimeOffset().Day);
        Assert.True(estimate.GetProperty("subscriptions")[2].GetProperty("noEndDate").GetBoolean());
        Assert.Equal(JsonValueKind.Null, estimate.GetProperty("subscriptions")[2].GetProperty("termEnd").ValueKind);
        Assert.Equal(23, estimate.GetProperty("subscriptions")[1].GetProperty("termEnd").GetDateTimeOffset().Day);
        Assert.Equal(JsonValueKind.Null, estimate.GetProperty("subscriptions")[1].GetProperty("unitPrice").ValueKind);
        // Sync keeps Microsoft's exact value, which the integration API returns.
        var ends = await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == a.Customer.Id)
            .ToDictionaryAsync(s => s.PartnerCenterSubscriptionId, s => s.CommitmentEndAt, Token));
        Assert.Equal(new DateTimeOffset(2027, 1, 12, 10, 0, 0, TimeSpan.Zero), ends["fiction"]);
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 23, 59, 59, TimeSpan.Zero), ends["unmatched"]);
        Assert.Equal(9999, ends["unlimited"]!.Value.Year);
        var never = await Get(b.Client, Own(b) + "/estimate");
        Assert.Empty(never.GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, never.GetProperty("subscriptionsReadAt").ValueKind);
        Assert.Equal("success", estimate.GetProperty("lastSyncStatus").GetString());
        Assert.True(estimate.GetProperty("subscriptionsReadAt").GetDateTimeOffset() <= estimate.GetProperty("asOf").GetDateTimeOffset());
        var partner = await Get(admin, Admin + "/customers/" + a.Customer.Id + "/estimate");
        Assert.Equal(estimate.GetProperty("subscriptionsReadAt").GetString(), partner.GetProperty("subscriptionsReadAt").GetString());
        Assert.True(partner.GetProperty("subscriptions")[0].GetProperty("pricing").GetProperty("aboveErp").GetBoolean());
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == id).ToListAsync(Token));
        Assert.Equal(2, audit.Count);
        Assert.All(audit, e => { Assert.NotNull(e.UserId); Assert.Contains("fiction.csv", e.Detail); Assert.DoesNotContain("FICT-1", e.Detail); });
        var replacement = await Import(admin, BillingTests.Header + BillingTests.Row.Replace("120.06", "360"));
        Assert.Equal(12.01m, await Unit(a));
        var review = await Get(admin, $"{Admin}/lists/{replacement}/review");
        Assert.Equal(id, review.GetProperty("activeId").GetGuid());
        var warning = review.GetProperty("warning").GetString();
        Assert.Contains("half", warning);
        Assert.Contains("GBP", warning);
        await Post(admin, $"/lists/{replacement}/activate", new { activeId = id });
        Assert.Equal(36m, await Unit(a));
        Assert.Equal(replacement, await host.UseDatabaseAsync(async db => (await db.PriceListUploads.SingleAsync(x => x.Active && x.Market == "AT", Token)).Id));
    }

    [Fact]
    public async Task Currency_loss_requires_confirmation_and_restore_cannot_replace_a_different_list()
    {
        var admin = await host.AddPartnerAsync();
        var reviewer = await host.AddPartnerAsync();
        var row = BillingTests.Row.Replace(",AT,", ",IT,");
        var first = await Import(admin, BillingTests.Header + row + row.Replace("EUR", "GBP"), "IT");
        var next = await Import(admin, BillingTests.Header + row + row, "IT");
        async Task<Guid> Active() => await host.UseDatabaseAsync(db => db.PriceListUploads
            .Where(x => x.Market == "IT" && x.Active).Select(x => x.Id).SingleAsync(Token));
        Assert.Equal(first, await Active());
        var review = await Get(reviewer, $"{Admin}/lists/{next}/review");
        Assert.Contains("GBP", review.GetProperty("warning").GetString());
        Assert.DoesNotContain("half", review.GetProperty("warning").GetString());
        var path = $"/lists/{next}/activate";
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsJsonAsync(Admin + path, new { activeId = Guid.NewGuid() }, Token)).StatusCode);
        await Post(reviewer, path, new { activeId = first });
        Assert.Equal(next, await Active());
        var newer = await Import(admin, BillingTests.Header + row, "IT");
        Assert.Equal(newer, await Active());
        var restore = $"/lists/{first}/activate";
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsJsonAsync(Admin + restore, new { activeId = next }, Token)).StatusCode);
        var failed = await Import(admin, "broken", "IT");
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsJsonAsync($"{Admin}/lists/{failed}/activate", new { activeId = newer }, Token)).StatusCode);
        await Post(reviewer, restore, new { activeId = newer });
        Assert.Equal(first, await Active());
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == first || e.TargetId == next).ToListAsync(Token));
        var confirmed = Assert.Single(events, e => e.Action == "billing.price_list.confirmed");
        var restored = Assert.Single(events, e => e.Action == "billing.price_list.restored");
        Assert.Equal(confirmed.UserId, restored.UserId);
        Assert.NotEqual(confirmed.UserId, Assert.Single(events, e => e.Action == "billing.price_list.review").UserId);
        Assert.Contains(newer.ToString(), restored.Detail);
    }

    private static void Safe(JsonElement result)
    {
        var wire = JsonSerializer.Serialize(result).ToLowerInvariant();
        foreach (var forbidden in new[] { "cost", "markup", "margin", "erp", "rawpayload", "120.06", "partnercenter", "unitcost", "sha256" })
            Assert.DoesNotContain(forbidden, wire);
    }

    [Fact]
    public async Task Realistic_streaming_import()
    {
        const int rows = 160000;
        var root = Path.Combine(Path.GetTempPath(), "billing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var storage = new FileSystemObjectStorageService(Options.Create(new FileStorageOptions { RootPath = root }));
            var admin = await host.AddPartnerAsync();
            var actor = (await Get(admin, "/api/v1/me")).GetProperty("userId").GetGuid();
            var path = Path.Combine(root, "large.csv");
            await using (var writer = File.CreateText(path))
            {
                await writer.WriteAsync(BillingTests.Header);
                var description = new string('x', 195);
                for (var i = 0; i < rows; i++) writer.Write($"FICT-{i},0001,P1Y,Monthly,FR,EUR,99.99,2020-01-01,,Commercial,125,Fictional {description}\n");
            }
            await using var file = File.OpenRead(path);
            var timer = Stopwatch.StartNew();
            var process = Process.GetCurrentProcess();
            var start = process.WorkingSet64;
            await host.UseDatabaseAsync(async db =>
            {
                var catalog = new LicenseCatalog(storage, host.Factory.Services.GetRequiredService<IMemoryCache>(), NullLogger<LicenseCatalog>.Instance);
                var job = new PriceListImport(db, storage, new AuditService(db), NullLogger<PriceListImport>.Instance, catalog);
                var upload = await job.StageAsync(file, "FR", Regions.Month.AddMonths(-1), "large.csv", actor, Token);
                await job.RunAsync(upload.Id, Token);
                Assert.Equal(rows, await db.PriceListItems.CountAsync(x => x.UploadId == upload.Id, Token));
                return true;
            });
            process.Refresh();
            output.WriteLine($"{rows} rows, {file.Length} bytes, {timer.Elapsed.TotalSeconds:F2}s, RSS before {start}, after {process.WorkingSet64}, process peak {process.PeakWorkingSet64} bytes");
        }
        finally { Directory.Delete(root, true); }
    }
}

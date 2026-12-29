using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Platform.Tests;

public sealed class AzureCostTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Uploads = "/api/v1/admin/billing/azure-costs/uploads";
    private const string Header = "CustomerId,EntitlementId,ChargeStartDate,UsageDate,BillingCurrency,BillingPreTaxTotal,SkuName,InvoiceNumber\n";
    private static string Row(string tenant, int month, string amount, int day = 1, string invoice = "") =>
        $"{tenant},00000000-0000-0000-0000-{day:D12},{month}/1/2026T00:00:00.000Z,2026-{month:D2}-{day:D2},EUR,{amount},Service {day},{invoice}\n";

    private static async Task<HttpResponseMessage> Send(HttpClient client, string rows)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Uploads) { Content = new StringContent(Header + rows) };
        request.Headers.Add("X-File-Name", "private.csv");
        return await client.SendAsync(request, Token);
    }

    private static async Task<Guid> Upload(HttpClient client, string rows)
    {
        using var response = await Send(client, rows);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Isolated_prices_keep_credits_balance_cents_and_compare_matching_days()
    {
        var admin = await host.AddPartnerAsync();
        var own = await host.AddCustomerAsync(configure: c => { c.AllowedModules = ["azure", "costs"]; c.BillingMarkupPercent = 10; });
        var other = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["azure", "costs"]);
        var tenant = own.Customer.TenantId;
        await Upload(admin, Row(tenant, 1, "10") + Row(tenant, 1, "0E-20") + Row(tenant, 1, "100", 3)
            + Row(tenant, 1, "50", 31));
        var unknown = Guid.NewGuid().ToString();
        var id = await Upload(admin, Row(tenant, 2, "1.00500000000000000001") + Row(tenant, 2, "-1") + Row(tenant, 2, "0.005", 2)
            + Row(other.Customer.TenantId, 2, "500") + Row(unknown, 2, "300") + Row(unknown, 2, "200"));
        Assert.Equal(3, await host.UseDatabaseAsync(db => db.AzureCosts.CountAsync(x => x.UploadId == id)));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AzureCostUploads.Where(x => x.Id == id).Select(x => x.UnmatchedCustomers).SingleAsync()));
        var path = $"/customers/{own.Customer.Id}/azure/costs";
        using var response = await own.Client.GetAsync("/api/v1" + path, Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.DoesNotMatch("(?i)cost|markup|margin|fileName|private.csv|500", body);
        var data = JsonDocument.Parse(body).RootElement;
        Assert.Equal(11, data.GetProperty("previousTotal").GetDecimal());
        Assert.Equal(.01m, data.GetProperty("total").GetDecimal());
        foreach (var key in new[] { "days", "subscriptions", "services" })
            Assert.Equal(.01m, data.GetProperty(key).EnumerateArray().Sum(x => x.GetProperty("total").GetDecimal()));
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync("/api/v1" + path, Token)).StatusCode);
        var partner = await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin" + path, Token);
        Assert.Equal(.01m, partner.GetProperty("cost").GetDecimal());
        Assert.Equal(10, partner.GetProperty("markupPercent").GetDecimal());
        var unpriced = await other.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{other.Customer.Id}/azure/costs", Token);
        Assert.Equal(JsonValueKind.Null, unpriced.GetProperty("total").ValueKind);
    }

    [Fact]
    public async Task Basic_export_uses_only_the_customers_own_known_subscription_name()
    {
        var admin = await host.AddPartnerAsync();
        var own = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["azure", "costs"]);
        var tenant = own.Customer.TenantId;
        using var request = new HttpRequestMessage(HttpMethod.Post, Uploads);
        request.Headers.Add("X-File-Name", "rated.zip");
        using var stream = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            await using var writer = new StreamWriter(zip.CreateEntry("rated.csv").Open());
            await writer.WriteAsync(Header.Replace("SkuName", "MeterCategory,EntitlementDescription") +
                Row(tenant, 7, "8", invoice: "paid").Replace("Service 1", "Compute,Contoso Production"));
        }
        request.Content = new ByteArrayContent(stream.ToArray());
        (await admin.SendAsync(request, Token)).EnsureSuccessStatusCode();
        await Upload(admin, Row(tenant, 8, "-3"));
        var report = await own.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{own.Customer.Id}/azure/costs", Token);
        Assert.Equal("Contoso Production", report.GetProperty("subscriptions")[0].GetProperty("name").GetString());
        Assert.Equal("Service 1", report.GetProperty("services")[0].GetProperty("name").GetString());
        var uploads = await admin.GetFromJsonAsync<JsonElement[]>(Uploads, Token);
        Assert.True(uploads!.Single(x => x.GetProperty("month").GetString() == "2026-07").GetProperty("billed").GetBoolean());
    }

    [Theory]
    [InlineData("Customer.Viewer", "azure,costs")]
    [InlineData("Customer.BillingReader", "azure,costs")]
    [InlineData("Customer.Admin", "azure")]
    [InlineData("Customer.Admin", "costs")]
    public async Task Both_modules_and_rights_are_required(string role, string modules)
    {
        var own = await host.AddCustomerAsync(role, c => c.AllowedModules = modules.Split(','));
        Assert.Equal(HttpStatusCode.Forbidden, (await own.Client.GetAsync($"/api/v1/customers/{own.Customer.Id}/azure/costs", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await own.Client.GetAsync(Uploads, Token)).StatusCode);
    }

    [Fact]
    public async Task Invalid_replacements_leave_the_active_file_untouched()
    {
        var admin = await host.AddPartnerAsync();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var line = Row(tenant, 4, "20");
        var id = await Upload(admin, line);
        foreach (var invalid in new[] { Row(tenant, 5, "1"), line.Replace("EUR", "USD"), Row(tenant, 4, "1", invoice: "paid"),
            line.Replace("2026-04-01", "private"), Row(tenant, 4, "private"), "broken" })
        {
            using var response = await Send(admin, line + invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await response.Content.ReadAsStringAsync(Token);
            Assert.Contains("row 3", error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private", error);
        }
        using (var hidden = new HttpRequestMessage(HttpMethod.Post, Uploads)
        {
            Content = new StringContent(Header.Replace("\n", ",ResourceName\n") + line.Replace("\n", ",\"open\n") + line.Replace("\n", ",\n"))
        })
        {
            hidden.Headers.Add("X-File-Name", "hidden.csv");
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(hidden, Token)).StatusCode);
        }
        using var zipped = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(zipped, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            await using var writer = new StreamWriter(zip.CreateEntry("rated.csv", System.IO.Compression.CompressionLevel.NoCompression).Open());
            await writer.WriteAsync(Header + Row(tenant, 4, "1234"));
        }
        var bytes = zipped.ToArray();
        bytes[bytes.AsSpan().IndexOf("1234"u8)] = (byte)'9';
        using (var damaged = new HttpRequestMessage(HttpMethod.Post, Uploads) { Content = new ByteArrayContent(bytes) })
        {
            damaged.Headers.Add("X-File-Name", "damaged.zip");
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(damaged, Token)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Conflict, (await Send(admin, line)).StatusCode);
        Assert.True(await host.UseDatabaseAsync(db => db.AzureCostUploads.AnyAsync(x => x.Id == id && x.Active)));
    }

    [Fact]
    public async Task Concurrent_replacements_keep_one_previous_and_delete_restores_it()
    {
        var admin = await host.AddPartnerAsync();
        var tenant = (await host.AddCustomerAsync()).Customer.TenantId;
        var original = await Upload(admin, Row(tenant, 6, "1"));
        var ids = await Task.WhenAll(Upload(admin, Row(tenant, 6, "2")), Upload(admin, Row(tenant, 6, "3")));
        Assert.False(await host.UseDatabaseAsync(db => db.AzureCosts.AnyAsync(x => x.UploadId == original)));
        Task<Guid> Active() => host.UseDatabaseAsync(db => db.AzureCostUploads.Where(x => x.Month.Month == 6 && x.Active).Select(x => x.Id).SingleAsync());
        var active = await Active();
        var previous = ids.Single(x => x != active);
        (await admin.PostAsync($"{Uploads}/{previous}/activate", null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(previous, await Active());
        (await admin.DeleteAsync($"{Uploads}/{previous}", Token)).EnsureSuccessStatusCode();
        Assert.Equal(active, await Active());
        (await admin.DeleteAsync($"{Uploads}/{active}", Token)).EnsureSuccessStatusCode();
        Assert.False(await host.UseDatabaseAsync(db => db.AzureCostUploads.AnyAsync(x => x.Month.Month == 6)));
    }
}

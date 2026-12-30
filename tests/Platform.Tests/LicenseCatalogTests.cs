using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.Files;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class LicenseCatalogTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static PriceListUpload Upload(byte[] bytes) => new()
    {
        Market = "AT", Month = Regions.Month, FileName = "fiction.csv", Sha256 = Convert.ToHexString(SHA256.HashData(bytes))
    };

    [Fact]
    public void Commercial_rows_are_normalized_deduplicated_and_rechecked_each_day()
    {
        var csv = BillingTests.Header.Replace("Extra", "ProductTitle,SkuTitle,SkuDescription,Tags");
        var row = BillingTests.Row.Replace("Fictional product", "Microsoft Teams,Fict\titious,\"Text\n" + new string('x', 1500) + "\",License;IncludeOverage");
        csv += row + row.Replace(",1,", ",0001,").Replace("EUR", "USD") + row.Replace("Monthly", "Yearly")
            + row.Replace(",1,", ",2,").Replace("Commercial", "Education")
            + row.Replace(",1,", ",3,").Replace("Commercial", "Charity")
            + row.Replace(",1,", ",4,").Replace("IncludeOverage", "Trial").Replace("2021-01-01,,", "2021-01-02,2021-01-02,")
            + row.Replace(",1,", ",5,").Replace("Monthly", "None").Replace("2021-01-01", "2021-01-03");
        var bytes = Encoding.UTF8.GetBytes(csv);
        var rows = LicenseCatalog.Derive(new MemoryStream(bytes), Upload(bytes), Token);
        var day = new DateOnly(2021, 1, 1);
        var item = Assert.Single(LicenseCatalog.Effective(rows, day));
        Assert.Equal("1", item.SkuId);
        Assert.Equal("Fictitious", item.Title);
        Assert.Equal("Teams & voice", item.Category);
        Assert.False(item.Trial);
        Assert.Equal(1024, item.Description.Length);
        Assert.DoesNotContain(item.Description, char.IsControl);
        Assert.Equal([new CatalogTerm("P1Y", "Monthly"), new CatalogTerm("P1Y", "Annual")], item.Terms);
        Assert.Equal("4", Assert.Single(LicenseCatalog.Effective(rows, day.AddDays(1)), x => x.Trial).SkuId);
        Assert.Equal("5", Assert.Single(LicenseCatalog.Effective(rows, day.AddDays(2)), x => x.Trial).SkuId);
    }

    [Theory]
    [InlineData("Microsoft 365 Business Basic (no Teams)", "Microsoft 365 & Office")]
    [InlineData("Microsoft Defender for Office 365 (Plan 1)", "Security & identity")]
    [InlineData("Microsoft 365 E5 eDiscovery and Audit", "Security & identity")]
    [InlineData("Microsoft 365 Copilot", "Copilot & AI")]
    [InlineData("Microsoft 365 Audio Conferencing", "Teams & voice")]
    [InlineData("Power Automate", "Power Platform")]
    [InlineData("Dynamics 365 Project Operations", "Dynamics 365")]
    [InlineData("Windows 365 Business", "Windows & devices")]
    [InlineData("Azure Virtual Desktop Hybrid", "Windows & devices")]
    [InlineData("Agent 365", "Copilot & AI")]
    [InlineData("Unknown Product", "Other")]
    public void Category_uses_the_specific_product_before_a_broader_suite(string name, string category) =>
        Assert.Equal(category, LicenseCatalog.Category(name));

    [Fact]
    public async Task Concurrent_first_reads_derive_once_and_a_cold_cache_can_read_the_saved_projection()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("fiction.csv").Open());
            writer.Write(BillingTests.Header + BillingTests.Row);
        }
        var bytes = buffer.ToArray();
        var upload = Upload(bytes);
        upload.FileName = "fiction.zip";
        var storage = new CatalogStorage(bytes);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var catalog = new LicenseCatalog(storage, cache, NullLogger<LicenseCatalog>.Instance);
        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => catalog.RowsAsync(upload, Token)));
        Assert.All(answers, rows => Assert.Same(answers[0], rows));
        var product = Assert.Single(answers[0]);
        Assert.Equal("FICT-1", product.ProductTitle);
        Assert.Equal("1", product.Title);
        var saved = Encoding.UTF8.GetString(storage.Saved!).ToLowerInvariant();
        foreach (var forbidden in new[] { "price", "erp", "cost", "margin", "currency", "eur", "120.06", "132" })
            Assert.DoesNotContain(forbidden, saved);
        using var cold = new MemoryCache(new MemoryCacheOptions());
        var reopened = new LicenseCatalog(storage, cold, NullLogger<LicenseCatalog>.Instance);
        Assert.Equal(product, Assert.Single(await reopened.RowsAsync(upload, Token)));
        Assert.Equal(1, storage.Reads);
        Assert.Equal(1, storage.Writes);
    }

    private sealed class CatalogStorage(byte[] source) : IObjectStorageService
    {
        public byte[]? Saved;
        public int Reads, Writes;

        public async Task<Stream> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (!objectKey.EndsWith("/source")) return new MemoryStream(Saved ?? throw new FileNotFoundException());
            Interlocked.Increment(ref Reads);
            return new MemoryStream(source);
        }

        public async Task UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            Saved = buffer.ToArray();
        }
    }
}

public sealed class CatalogDatabaseTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Customers_discover_products_of_their_own_market_only()
    {
        var viewer = await host.AddCustomerAsync("Customer.Viewer", c => { c.AllowedModules = ["licenses"]; c.BillingMarket = "DE"; });
        var product = $"/api/v1/customers/{viewer.Customer.Id}/licenses/catalog/products/OWN-MARKET/skus";
        bool Called() => host.PartnerCenter.Calls.Any(c => c.Method is nameof(IPartnerCenterAdapter.GetCatalogSkusAsync) or nameof(IPartnerCenterAdapter.GetCatalogAvailabilitiesAsync));

        foreach (var path in new[] { product, product + "/0001/availabilities" })
        {
            var refused = await viewer.Client.GetAsync(path + "?country=US", Token);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("your market only (DE)", await refused.Content.ReadAsStringAsync(Token));
        }
        Assert.False(Called());
        await viewer.Client.GetAsync(product + "?country=de", Token);
        Assert.True(Called());
    }

    [Fact]
    public async Task The_module_manifest_lists_every_module_a_partner_can_enable_and_none_as_coming_soon()
    {
        var viewer = await host.AddCustomerAsync("Customer.Admin", c => c.AllowedModules = []);
        using var partner = await host.AddPartnerAsync();
        async Task<JsonElement[]> Manifest() => (await viewer.Client.GetFromJsonAsync<JsonElement[]>("/api/v1/modules", Token))!;

        var modules = await Manifest();
        Assert.All(modules, m => Assert.False(m.GetProperty("comingSoon").GetBoolean() || m.GetProperty("enabled").GetBoolean()));
        var saved = await partner.PatchAsJsonAsync($"/api/admin/customers/{viewer.Customer.Id}/modules",
            new { allowedModules = modules.Select(m => m.GetProperty("key").GetString()) }, Token);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        // This guest has Customer.Admin. Only a separate customer sign-in grant opens change requests.
        var enabled = await Manifest();
        Assert.Single(enabled, m => m.GetProperty("key").GetString() == "change-requests");
        Assert.All(enabled, m => Assert.Equal(m.GetProperty("key").GetString() != "change-requests",
            m.GetProperty("enabled").GetBoolean()));
    }

    [Fact]
    public async Task A_failed_catalogue_read_after_publication_leaves_the_import_active()
    {
        var storage = host.Factory.Services.GetRequiredService<IObjectStorageService>();
        var unavailable = new UnavailableStorage();
        var catalog = new LicenseCatalog(unavailable, host.Factory.Services.GetRequiredService<IMemoryCache>(), NullLogger<LicenseCatalog>.Instance);
        var upload = await host.UseDatabaseAsync(async db =>
        {
            var importer = new PriceListImport(db, storage, new AuditService(db), NullLogger<PriceListImport>.Instance, catalog);
            var csv = BillingTests.Header + BillingTests.Row.Replace(",AT,", ",FR,");
            var source = new ArrivingStream(Encoding.UTF8.GetBytes(csv));
            var staged = await importer.StageAsync(source, "FR", Regions.Month, "fiction.csv", null, Token);
            // A list restored while the file arrives must count as newer than this upload.
            Assert.True(staged.UploadedAt <= source.FirstRead);
            await importer.RunAsync(staged.Id, Token);
            return await db.PriceListUploads.AsNoTracking().SingleAsync(x => x.Id == staged.Id, Token);
        });
        Assert.True(unavailable.ReadAttempted);
        Assert.True(upload.Active);
        Assert.Equal("completed", upload.Status);
        var recovered = await host.Factory.Services.GetRequiredService<LicenseCatalog>().RowsAsync(upload, Token);
        Assert.Equal("FICT-1", Assert.Single(recovered).ProductId);
    }

    private sealed class UnavailableStorage : IObjectStorageService
    {
        public bool ReadAttempted;
        public Task<Stream> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            ReadAttempted = true;
            throw new IOException();
        }
        public Task UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default) =>
            throw new IOException();
    }

    [Fact]
    public async Task Existing_uploads_work_without_reimport_and_only_the_scoped_catalogue_is_returned()
    {
        var customer = await host.AddCustomerAsync("Customer.Viewer", c => c.AllowedModules = ["licenses"]);
        var other = await host.AddCustomerAsync(configure: c => c.BillingMarket = "DE");
        var disabled = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["prices"]);
        var partner = await host.AddPartnerAsync();
        static string PathFor(SignedInCustomer c) => $"/api/v1/customers/{c.Customer.Id}/licenses/catalog";
        var path = PathFor(customer);
        var admin = path.Replace("/v1/", "/v1/admin/");
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await disabled.Client.GetAsync(PathFor(disabled), Token)).StatusCode);
        var storage = host.Factory.Services.GetRequiredService<IObjectStorageService>();
        async Task<PriceListUpload> Seed(int months, string id)
        {
            var bytes = Encoding.UTF8.GetBytes(BillingTests.Header + BillingTests.Row.Replace("FICT-1", id));
            var upload = new PriceListUpload
            {
                Market = "AT", Month = Regions.Month.AddMonths(months), FileName = "fiction.csv",
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), Active = true, Status = "completed", RowCount = 1
            };
            await storage.UploadAsync(PriceListImport.Key(upload.Id), new MemoryStream(bytes), "text/csv", Token);
            await host.UseDatabaseAsync(db => { db.PriceListUploads.Add(upload); return db.SaveChangesAsync(Token); });
            return upload;
        }
        await Seed(1, "FUTURE");
        await Seed(-2, "OLDER");
        var prior = await Seed(-1, "PREVIOUS");
        foreach (var (client, route) in new[] { (customer.Client, path), (partner, admin) })
        {
            var result = await client.GetFromJsonAsync<JsonElement>(route, Token);
            Assert.Equal("AT", result.GetProperty("market").GetString());
            Assert.Equal(prior.Month, result.GetProperty("listMonth").Deserialize<DateOnly>());
            var item = Assert.Single(result.GetProperty("items").EnumerateArray());
            Assert.Equal("PREVIOUS", item.GetProperty("productId").GetString());
            Assert.Equal(["productId", "skuId", "productTitle", "title", "description", "category", "trial", "terms"],
                item.EnumerateObject().Select(p => p.Name));
            Assert.Equal(["termDuration", "billingPlan"], item.GetProperty("terms")[0].EnumerateObject().Select(p => p.Name));
            Assert.DoesNotContain("120.06", result.GetRawText());
        }
        await using var saved = await storage.OpenReadAsync($"uploads/billing/{prior.Id:N}/catalog-v1.json", Token);
        Assert.True(saved.Length > 0);
        var empty = await other.Client.GetFromJsonAsync<JsonElement>(PathFor(other), Token);
        Assert.Equal("DE", empty.GetProperty("market").GetString());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("listMonth").ValueKind);
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        await Seed(0, "CURRENT");
        var current = await customer.Client.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.Equal("CURRENT", current.GetProperty("items")[0].GetProperty("productId").GetString());
        Assert.Equal(Regions.Month, current.GetProperty("listMonth").Deserialize<DateOnly>());
    }

    private sealed class ArrivingStream(byte[] data) : MemoryStream(data)
    {
        internal DateTimeOffset? FirstRead { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            FirstRead ??= DateTimeOffset.UtcNow;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}

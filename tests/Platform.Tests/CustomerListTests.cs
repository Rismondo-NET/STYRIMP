using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class CustomerListTests(DatabaseFactory host, ITestOutputHelper output) : IClassFixture<DatabaseFactory>
{
    private const string Page = "/api/v1/admin/customers/page";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Access_and_filters_are_explicit()
    {
        foreach (var role in new[] { "Customer.Admin", "Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader" })
            Assert.Equal(HttpStatusCode.Forbidden, (await (await host.AddCustomerAsync(role)).Client.GetAsync(Page, Token)).StatusCode);
        foreach (var role in new[] { "Partner.DeviceOperator", "partner.admin" })
            Assert.Equal(HttpStatusCode.Forbidden, (await (await host.AddPartnerAsync(role)).GetAsync(Page, Token)).StatusCode);
        var admin = await host.AddPartnerAsync();
        foreach (var query in new[] { "cursor=bad", "cursor=", "sort=unknown", "direction=bad", "status=unknown", "ordering=no",
            "module=no", "sync=no", "search=%0A", "search=a&search=b", "limit=20", "search=" + new string('a', 257) })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(Page + "?" + query, Token)).StatusCode);
    }

    [Fact]
    public async Task Counts_ignore_category_but_honour_all_other_filters_and_latest_sync()
    {
        var admin = await host.AddPartnerAsync();
        var a = await host.AddCustomerAsync(configure: c => {
            c.Name = "Filter% Filter_"; c.AllowedModules = ["Costs", "change-requests"]; c.LicensesSyncEnabled = false;
            c.LicensesLastSyncStatus = " ERROR "; c.LicensesCommerceMode = "view_only";
        });
        var b = await host.AddCustomerAsync(configure: c => { c.Name = "FilterX FilterY"; c.Status = "suspended"; });
        var now = DateTimeOffset.UtcNow;
        AuditEvent Attempt(Guid id, bool ok, int offset) => new()
        {
            Id = Guid.NewGuid(), CustomerId = id, CreatedAt = now.AddSeconds(offset), Result = ok ? "success" : "failed",
            Action = "autopilot.partner_center_sync." + (ok ? "completed" : "failed")
        };
        await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.AddRange(Attempt(a.Customer.Id, false, 0), Attempt(a.Customer.Id, true, 1),
                Attempt(b.Customer.Id, true, 0), Attempt(b.Customer.Id, false, 1));
            return db.SaveChangesAsync(Token);
        });
        foreach (var filter in new[] { "%25", "_", "&ordering=view_only", "&module=costs", "&module=change-requests", "&sync=off", "&sync=failed", "&status=suspended" })
        {
            var page = await admin.GetFromJsonAsync<JsonElement>(Page + "?search=filter" + filter, Token);
            var counts = page.GetProperty("counts");
            Assert.Equal(1, counts.GetProperty("active").GetInt32());
            Assert.Equal(filter is "&sync=failed" or "&status=suspended" ? 1 : 0, counts.GetProperty("suspended").GetInt32());
            Assert.Equal(filter == "&sync=failed" ? 2 : 1, page.GetProperty("total").GetInt32());
        }
        await host.UseDatabaseAsync(db => { db.AuditEvents.Add(Attempt(b.Customer.Id, true, 2)); return db.SaveChangesAsync(Token); });
        var failed = await admin.GetFromJsonAsync<JsonElement>(Page + "?search=filter&sync=failed", Token);
        Assert.Equal(a.Customer.Id, Assert.Single(failed.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Stable_pages_include_ties_nulls_and_changes_around_the_cursor()
    {
        var admin = await host.AddPartnerAsync();
        var customers = Enumerable.Range(1, 2000).Select(n => new Customer
        {
            Id = Guid.NewGuid(), TenantId = Guid.NewGuid().ToString(), PartnerCenterId = Guid.NewGuid().ToString(),
            Name = "Inventory " + (n % 10) + (n <= 150 ? " Sample" : ""), Status = n % 2 == 0 ? "active" : "suspended",
            BillingMarkupPercent = n % 3 == 0 ? null : n % 7, AzureMarkupPercent = n % 4 == 0 ? 10 : null,
            LicensesLastSyncSuccessAt = n % 2 == 0 ? null : DateTimeOffset.UnixEpoch.AddDays(n % 5),
            AllowedModules = n % 2 == 0 ? ["autopilot"] : ["licenses"], LicensesCommerceMode = n % 2 == 0 ? "self_service" : "view_only",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        }).ToArray();
        await host.UseDatabaseAsync(db => { db.Customers.AddRange(customers); return db.SaveChangesAsync(Token); });
        async Task<JsonElement> Measure(string url)
        {
            var watch = Stopwatch.StartNew();
            var bytes = await admin.GetByteArrayAsync(url, Token);
            output.WriteLine($"{url.Split('&')[0]} {watch.ElapsedMilliseconds} ms {bytes.Length} bytes");
            return JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        const string path = Page + "?search=inventory";
        await admin.GetAsync(path, Token);
        var first = await Measure(path);
        var cursor = first.GetProperty("nextCursor").GetString();
        await Measure(path + "&cursor=" + cursor);
        await Measure(path + "%209");
        await Measure("/api/admin/customers");
        await Measure("/api/v1/admin/billing/customers");
        Assert.Equal(2000, first.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(Page + "?cursor=" + cursor, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await (await host.AddPartnerAsync()).GetAsync(path + "&cursor=" + cursor, Token)).StatusCode);
        foreach (var sort in new[] { "customer", "tenant", "status", "access", "ordering", "devices", "markup", "azureMarkup", "deviceSync", "licenseSync" })
        foreach (var direction in new[] { "asc", "desc" })
        {
            var url = Page + "?search=sample&sort=" + sort + "&direction=" + direction;
            var ids = new List<Guid>();
            string? mark = null;
            do
            {
                var page = await admin.GetFromJsonAsync<JsonElement>(url + (mark == null ? "" : "&cursor=" + mark), Token);
                var items = page.GetProperty("items");
                Assert.Equal(50, items.GetArrayLength());
                ids.AddRange(items.EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
                mark = page.GetProperty("nextCursor").GetString();
            } while (mark != null && ids.Count <= customers.Length);
            object? Key(Customer c) => sort switch
            {
                "customer" => c.Name, "tenant" => c.TenantId, "status" => c.Status, "access" => c.AllowedModules[0],
                "ordering" => c.LicensesCommerceMode, "markup" => c.BillingMarkupPercent,
                "azureMarkup" => c.AzureMarkupPercent ?? c.BillingMarkupPercent, "licenseSync" => c.LicensesLastSyncSuccessAt, _ => null
            };
            var ordered = customers.Take(150).OrderBy(c => Key(c) == null);
            Assert.Equal((direction == "asc" ? ordered.ThenBy(Key) : ordered.ThenByDescending(Key)).ThenBy(c => c.Id).Select(c => c.Id), ids);
        }
        var boundary = first.GetProperty("items")[49].GetProperty("id").GetGuid();
        await host.UseDatabaseAsync(async db =>
        {
            await db.Customers.Where(c => c.Id == boundary).ExecuteDeleteAsync(Token);
            db.Customers.Add(new Customer { Id = Guid.NewGuid(), TenantId = Guid.NewGuid().ToString(),
                PartnerCenterId = Guid.NewGuid().ToString(), Name = "Inventory 00" });
            return await db.SaveChangesAsync(Token);
        });
        var next = await admin.GetFromJsonAsync<JsonElement>(path + "&cursor=" + cursor, Token);
        Assert.Equal(customers.OrderBy(c => c.Name).ThenBy(c => c.Id).ElementAt(50).Id, next.GetProperty("items")[0].GetProperty("id").GetGuid());
    }
}

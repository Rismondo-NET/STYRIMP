using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class SubscriptionPageTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string PathFor(Customer customer, bool partner = false) =>
        $"/api/v1/{(partner ? "admin/" : "")}customers/{customer.Id}/licenses/subscriptions";
    private static async Task<JsonElement> Get(HttpClient client, string path) =>
        await client.GetFromJsonAsync<JsonElement>(path, Token);
    private static int Total(JsonElement page) => page.GetProperty("total").GetInt32();
    private static string? Cursor(JsonElement page) => page.GetProperty("nextCursor").GetString();
    private static IEnumerable<Guid> Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("id").GetGuid());

    [Fact]
    public async Task Pages_and_cart_reads_share_visibility_and_never_sync()
    {
        var owner = await host.AddCustomerAsync();
        var other = await host.AddCustomerAsync();
        var off = await host.AddCustomerAsync(configure: c => c.AllowedModules = []);
        var suspended = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var admin = await host.AddPartnerAsync();
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        var path = PathFor(owner.Customer);
        var partner = PathFor(owner.Customer, true);
        host.PartnerCenter.OnSubscriptions[owner.Customer.PartnerCenterId!] = () => throw new InvalidOperationException();
        LicenseSubscription Row(string id, string status = "active") => new()
        {
            Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, PartnerCenterSubscriptionId = id,
            Status = status, FriendlyName = "Test 100%_", Quantity = 5, TermDuration = "P1Y", BillingCycle = "monthly",
            AutoRenewEnabled = true, CommitmentEndAt = DateTimeOffset.UtcNow.AddDays(15), LastSeenAt = DateTimeOffset.UtcNow,
            RawPayload = """{"private":"not for the browser"}"""
        };
        var rows = Enumerable.Range(1, 103).Select(n => Row(n.ToString())).OrderBy(r => r.Id).ToArray();
        var foreign = Row("other");
        foreign.CustomerId = other.Customer.Id;
        var plan = Row("plan");
        plan.IsAzurePlan = true;
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.AddRange(rows);
            db.LicenseSubscriptions.AddRange(foreign, plan, Row("s", "suspended"), Row("gone", "not_returned"));
            return db.SaveChangesAsync(Token);
        });
        foreach (var suffix in new[] { "/page", "/lookup?id=1", "/ownership" })
        {
            foreach (var target in new[] { off, suspended })
                Assert.Equal(HttpStatusCode.Forbidden, (await target.Client.GetAsync(PathFor(target.Customer) + suffix, Token)).StatusCode);
            // Partner staff still read the inventory of a suspended customer, as in the full list.
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(PathFor(suspended.Customer, true) + suffix, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/admin/customers/{Guid.NewGuid()}/licenses/subscriptions" + suffix, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.GetAsync(PathFor(other.Customer) + suffix, Token)).StatusCode);
            foreach (var client in new[] { owner.Client, device })
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(partner + suffix, Token)).StatusCode);
        }
        var first = await Get(owner.Client, path + "/page");
        Assert.Equal(103, Total(first));
        foreach (var invalid in new[] { "status=open", "sort=customer", "direction=sideways", "renewal=31", "search=x%0Ay", "status=all&status=active", "unknown=1" })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.GetAsync(path + "/page?" + invalid, Token)).StatusCode);
        Assert.Equal(105, first.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.DoesNotContain("not for the browser", first.GetRawText());
        var lookup = await Get(owner.Client, path + "/lookup?id=other&id=plan&id=1");
        Assert.Equal(1, lookup.GetArrayLength());
        var old = await Get(owner.Client, path);
        Assert.Equal(old.EnumerateArray().Single(r => r.GetProperty("partnerCenterSubscriptionId").GetString() == "1").GetRawText(), lookup[0].GetRawText());
        var ownership = await Get(owner.Client, path + "/ownership");
        Assert.Equal(104, Total(ownership));
        Assert.False(ownership.GetProperty("hasAzurePlan").GetBoolean());
        Assert.Equal(520, ownership.GetProperty("items")[0].GetProperty("quantity").GetInt32());
        Assert.True((await Get(admin, partner + "/ownership")).GetProperty("hasAzurePlan").GetBoolean());
        foreach (var query in new[] { "status=all", "status=deleted", "renewal=renewing", "search=100%25_", "search=100xx", "renewal=ending" })
        {
            var url = partner + "/page?" + (query.StartsWith("status") ? "" : "status=all&") + query;
            var page = await Get(admin, url);
            Assert.Equal(105, page.GetProperty("current").GetInt32());
            if (query == "renewal=renewing") Assert.Equal(103, Total(page));
            var matches = new List<string>();
            for (var n = 0; n < 3; n++)
            {
                matches.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("partnerCenterSubscriptionId").GetString()!));
                if (Cursor(page) == null) break;
                page = await Get(admin, url + "&cursor=" + Cursor(page));
            }
            var csv = await admin.GetStringAsync($"/api/v1/admin/licenses/export?customerId={owner.Customer.Id}&{query}", Token);
            Assert.Equal(Total(page), matches.Count);
            Assert.Equal(matches.Order(), csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(line => line.Split(',')[2]).Order());
        }
        foreach (var query in new[] { "status=all", "search=x", "sort=name", "renewal=30", "direction=desc" })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.GetAsync(path + "/page?" + query + "&cursor=" + Cursor(first), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync(partner + "/page?cursor=" + Cursor(first), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await other.Client.GetAsync(PathFor(other.Customer) + "/page?cursor=" + Cursor(first), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.GetAsync(path + "/lookup?" + string.Join("&", Enumerable.Repeat("id=x", 51)), Token)).StatusCode);
        foreach (var sort in new[] { "default", "quantity", "name", "sku", "renewal", "request" })
        {
            var url = path + "/page?direction=desc&sort=" + sort;
            var page = await Get(owner.Client, url);
            var result = Ids(page).ToList();
            Assert.Equal(50, result.Count);
            for (var n = 0; n < 2; n++)
            {
                page = await Get(owner.Client, url + "&cursor=" + Cursor(page));
                result.AddRange(Ids(page));
            }
            Assert.Null(Cursor(page));
            Assert.Equal(rows.Select(r => r.Id), result);
        }
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == owner.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.AllowedModules, new[] { "licenses", "azure" }), Token));
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.GetAsync(path + "/page?cursor=" + Cursor(first), Token)).StatusCode);
        Assert.True(host.PartnerCenter.OnSubscriptions.ContainsKey(owner.Customer.PartnerCenterId!));
    }

    [Fact]
    public async Task Every_order_crosses_pages_without_gaps_and_keeps_missing_values_last()
    {
        var owner = await host.AddCustomerAsync();
        var start = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var rows = Enumerable.Range(1, 130).Select(n =>
        {
            var text = n % 5 == 0 ? n % 10 == 0 ? "  " : null : $"V{n % 40:00}";
            return new LicenseSubscription
            {
                Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, PartnerCenterSubscriptionId = $"z{n:000}",
                // A long name with escaped characters must not make the page mark too long.
                FriendlyName = text == null ? null : text.Trim() == "" ? text : text + new string('ä', 900),
                SkuPartNumber = text, OfferId = text, TermDuration = text, BillingCycle = text,
                Status = (n % 3) switch { 0 => "active", 1 => " Suspended ", _ => "" },
                Quantity = n % 6 == 0 ? null : n % 30, LastSeenAt = start.AddMinutes(n % 45),
                CommitmentEndAt = n % 4 == 0 ? null : start.AddDays(n % 35), RawPayload = "{}"
            };
        }).ToArray();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.AddRange(rows);
            return db.SaveChangesAsync(Token);
        });
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value[..3].ToLowerInvariant();
        static string State(LicenseSubscription row) => row.Status!.Trim().ToLowerInvariant();
        var orders = new Dictionary<string, Func<LicenseSubscription, string?>>
        {
            ["default"] = row => (State(row) == "suspended" ? "1" : "0") + (1000 - (row.Quantity ?? 0)).ToString("0000") + Text(row.FriendlyName),
            ["name"] = row => Text(row.FriendlyName) ?? row.PartnerCenterSubscriptionId,
            ["status"] = row => State(row) == "" ? "unknown" : State(row),
            ["request"] = row => State(row) switch { "active" => "request change", "suspended" => "request reactivation", _ => null },
            ["quantity"] = row => row.Quantity?.ToString("0000"),
            ["renewal"] = row => row.CommitmentEndAt?.ToString("yyyyMMdd"),
            ["seen"] = row => row.LastSeenAt.ToString("yyyyMMddHHmm"),
            ["id"] = row => row.PartnerCenterSubscriptionId,
            ["sku"] = row => Text(row.SkuPartNumber), ["offer"] = row => Text(row.OfferId),
            ["term"] = row => Text(row.TermDuration), ["billing"] = row => Text(row.BillingCycle)
        };
        foreach (var (sort, key) in orders)
        foreach (var descending in new[] { false, true })
        {
            var url = PathFor(owner.Customer) + $"/page?status=all&sort={sort}&direction={(descending ? "desc" : "asc")}";
            var page = await Get(owner.Client, url);
            var result = Ids(page).ToList();
            while (Cursor(page) is { } cursor && result.Count < 200)
            {
                page = await Get(owner.Client, url + "&cursor=" + cursor);
                result.AddRange(Ids(page));
            }
            var known = rows.Where(row => key(row) != null);
            known = descending ? known.OrderByDescending(key, StringComparer.Ordinal).ThenBy(row => row.Id)
                : known.OrderBy(key, StringComparer.Ordinal).ThenBy(row => row.Id);
            var expected = known.Concat(rows.Where(row => key(row) == null).OrderBy(row => row.Id)).Select(row => row.Id);
            Assert.True(expected.SequenceEqual(result), $"{sort} {(descending ? "descending" : "ascending")}");
        }
    }

    [Fact]
    public async Task Renewal_filters_use_payload_days_and_skip_unknown_and_unlimited_terms()
    {
        var owner = await host.AddCustomerAsync();
        var today = SubscriptionDates.LocalDate(DateTimeOffset.UtcNow);
        LicenseSubscription Row(string name, string? day) => new()
        {
            Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, PartnerCenterSubscriptionId = name,
            Status = "active", AutoRenewEnabled = false, LastSeenAt = DateTimeOffset.UtcNow,
            CommitmentEndAt = day == null ? null : DateTimeOffset.UtcNow.AddDays(1),
            RawPayload = JsonSerializer.Serialize(new { commitmentEndDate = day })
        };
        var dated = new[] { -1, 0, 30, 31, 60, 61, 90, 91 }.Select(n =>
            Row(n.ToString(), today.AddDays(n).ToString("yyyy-MM-dd"))).ToArray();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.AddRange(dated);
            db.LicenseSubscriptions.AddRange(Row("unknown", null), Row("unlimited", "9999-12-31"));
            return db.SaveChangesAsync(Token);
        });
        foreach (var (window, count) in new[] { ("ending", 2), ("30", 2), ("60", 4), ("90", 6) })
        {
            var page = await Get(owner.Client, PathFor(owner.Customer) + "/page?sort=renewal&renewal=" + window);
            Assert.Equal(count, Total(page));
            Assert.Equal(dated.Skip(1).Take(count).Select(row => row.Id), Ids(page));
        }
    }

    [Fact]
    public async Task First_page_cost_for_two_thousand_subscriptions()
    {
        var owner = await host.AddCustomerAsync();
        var path = PathFor(owner.Customer);
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO license_subscriptions (id, customer_id, partner_center_subscription_id, status, quantity, friendly_name,
                is_azure_plan, created_at, updated_at, last_seen_at)
            SELECT gen_random_uuid(), {owner.Customer.Id}, n::text, 'active', n, 'Inventory ' || n,
                false, now(), now(), now() FROM generate_series(1, 2000) AS n
            """, Token));
        foreach (var suffix in new[] { "/page", "", "/ownership" }) await Get(owner.Client, path + suffix);
        foreach (var suffix in new[] { "/page", "", "/ownership" })
        {
            var samples = new List<double>();
            byte[] bytes = [];
            for (var n = 0; n < 5; n++)
            {
                var clock = Stopwatch.StartNew();
                bytes = await owner.Client.GetByteArrayAsync(path + suffix, Token);
                samples.Add(clock.Elapsed.TotalMilliseconds);
            }
            TestContext.Current.TestOutputHelper!.WriteLine($"{path.Split('/').Last()}{suffix}: {samples.Order().ElementAt(2):F2} ms, {bytes.Length} bytes");
            var data = JsonSerializer.Deserialize<JsonElement>(bytes);
            Assert.Equal(2000, suffix == "" ? data.GetArrayLength() : Total(data));
            if (suffix == "/page") Assert.Equal(Enumerable.Range(1951, 50).Reverse(), data.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("quantity").GetInt32()));
        }
    }
}

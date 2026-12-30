using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class SeatHistoryTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private sealed class FastClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddYears(5);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string PathFor(Customer c, bool admin = false) =>
        $"/api/v1/{(admin ? "admin/" : "")}customers/{c.Id}/licenses/subscriptions/seat-comparison";
    private static string Sync(Customer c) => $"/api/v1/admin/customers/{c.Id}/licenses/sync/run";
    private static PartnerCenterSubscriptionResult Row(int seats) => new()
    {
        Id = "seat", OfferId = "KIT:0002:edition", SkuId = "2", FriendlyName = "Design kit",
        Quantity = seats, Status = "active", RawPayload = """{"productId":"KIT","extra":"private fixture"}"""
    };

    [Fact]
    public void Daily_evidence_preserves_first_count_breaks_gaps_and_keeps_departures_at_zero()
    {
        var day = new DateOnly(2026, 2, 12);
        var seat = new StoredSeat("seat", "ITEM:1", "Item", 3);
        var rows = StoredSeat.Merge([seat], day.AddDays(1), [seat], day);
        rows = StoredSeat.Merge([seat with { Quantity = 9 }], day.AddDays(1), rows, day.AddDays(1));
        Assert.Equal(9, rows[0].Quantity);
        Assert.Equal(new SeatRun(day, day.AddDays(1), 3, "ITEM:1"), Assert.Single(rows[0].Runs!));
        rows = StoredSeat.Merge([seat], day.AddDays(3), rows, day.AddDays(1));
        rows = StoredSeat.Merge([], day.AddDays(4), rows, day.AddDays(3));
        Assert.True(rows[0].Departed);
        Assert.Equal(2, rows[0].Runs!.Length);
        Assert.Equal(day.AddDays(3), rows[0].Runs![1].From);
        var legacy = JsonSerializer.Deserialize<LegacySeat[]>(JsonSerializer.Serialize(rows))!;
        Assert.Equal(0, Assert.Single(legacy).Quantity);
    }

    [Theory]
    [InlineData(2, "[]")]
    [InlineData(1, "null")]
    [InlineData(1, "[null]")]
    [InlineData(1, "[{}]")]
    [InlineData(1, "[{\"SubscriptionId\":\"a\",\"SkuKey\":null,\"Name\":null,\"Quantity\":1},{\"SubscriptionId\":\"A\",\"SkuKey\":null,\"Name\":null,\"Quantity\":1}]")]
    public async Task Unreadable_history_of_the_month_does_not_block_the_next_reading(short format, string stored)
    {
        var c = (await host.AddCustomerAsync()).Customer;
        var admin = await host.AddPartnerAsync();
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [Row(7)];
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(db => db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id).ExecuteUpdateAsync(set =>
            set.SetProperty(s => s.FormatVersion, format).SetProperty(s => s.Rows, stored), Token));
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        var row = await host.UseDatabaseAsync(db => db.LicenseSeatObservations.SingleAsync(s => s.CustomerId == c.Id, Token));
        Assert.Equal(1, row.FormatVersion);
        Assert.Equal(7, Assert.Single(JsonSerializer.Deserialize<StoredSeat[]>(row.Rows)!).Quantity);
    }

    private sealed record LegacySeat(string SubscriptionId, string? SkuKey, string? Name, int? Quantity);

    [Fact]
    public async Task A_departed_subscription_retains_evidence_but_disappears_from_the_current_comparison()
    {
        var owner = await host.AddCustomerAsync();
        var c = owner.Customer;
        var admin = await host.AddPartnerAsync();
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [Row(7)];
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [];
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        var rows = await host.UseDatabaseAsync(db => db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id)
            .Select(s => s.Rows).SingleAsync(Token));
        Assert.Equal(7, Assert.Single(Assert.Single(JsonSerializer.Deserialize<StoredSeat[]>(rows)!).Runs!).Quantity);
        var comparison = await admin.GetFromJsonAsync<JsonElement>(PathFor(c, true), Token);
        Assert.Empty(comparison.GetProperty("rows").EnumerateArray());
    }

    [Fact]
    public async Task Monthly_refresh_replaces_only_older_reads_prunes_and_cascades()
    {
        var owner = await host.AddCustomerAsync("Customer.Viewer");
        var c = owner.Customer;
        var admin = await host.AddPartnerAsync();
        var now = SubscriptionDates.LocalDate(DateTimeOffset.UtcNow);
        var month = new DateOnly(now.Year, now.Month, 1);
        var path = PathFor(c);
        var empty = await owner.Client.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.Equal(0, empty.GetProperty("months").GetArrayLength());
        Task<int> Seed(Customer customer, IEnumerable<int> ages) => host.UseDatabaseAsync(db =>
        {
            foreach (var age in ages)
            {
                var old = month.AddMonths(-age);
                db.LicenseSeatObservations.Add(new()
                {
                    CustomerId = customer.Id, Month = old, FormatVersion = 1, Rows = age == 2 ? "[{}]" : "[]",
                    ReadAt = new DateTimeOffset(old.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(1)
                });
            }
            return db.SaveChangesAsync(Token);
        });
        await Seed(c, Enumerable.Range(1, 24));
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [Row(3)];
        await using (var scope = host.Factory.Services.CreateAsyncScope())
        {
            var service = ActivatorUtilities.CreateInstance<LicenseCommerceService>(scope.ServiceProvider, new FastClock());
            await service.SyncSubscriptionsAsync(c.Id, null, Token);
            var db = scope.ServiceProvider.GetRequiredService<Platform.Core.Infrastructure.PlatformDbContext>();
            var saved = await db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id).ToListAsync(Token);
            Assert.Equal(24, saved.Count);
            Assert.All(saved, r => Assert.True(r.Month < month));
            Assert.NotNull((await db.Customers.SingleAsync(x => x.Id == c.Id, Token)).LicensesLastSyncError);
        }
        // Simulate both clocks advancing five years by shifting all existing readings back.
        var jumped = (await host.AddCustomerAsync()).Customer;
        await Seed(jumped, Enumerable.Range(60, 24));
        host.PartnerCenter.Subscriptions[jumped.PartnerCenterId] = [];
        (await admin.PostAsync(Sync(jumped), null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(24, await host.UseDatabaseAsync(db => db.LicenseSeatObservations
            .CountAsync(s => s.CustomerId == jumped.Id && s.Month < month, Token)));
        var visible = await admin.GetFromJsonAsync<JsonElement>(PathFor(jumped, true), Token);
        Assert.Equal(1, visible.GetProperty("months").GetArrayLength());

        // A corrected clock must leave later rows alone and ignore them when choosing the cutoff.
        await Seed(c, [-60]);
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [Row(8)];
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        var result = await owner.Client.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.Equal(23, result.GetProperty("months").GetArrayLength());
        Assert.Contains(host.Logs, line => line.Contains("A saved seat reading could not be read"));
        var retained = await host.UseDatabaseAsync(db => db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id)
            .Select(s => s.Month).OrderBy(m => m).ToListAsync(Token));
        Assert.Equal(Enumerable.Range(-23, 24).Select(month.AddMonths).Append(month.AddMonths(60)), retained);
        Assert.Equal($"{month:yyyy-MM}", result.GetProperty("after").GetProperty("month").GetString());
        var futurePair = $"?from={month:yyyy-MM}&to={month.AddMonths(60):yyyy-MM}";
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.GetAsync(path + futurePair, Token)).StatusCode);
        Assert.True(result.GetProperty("before").GetProperty("early").GetBoolean());
        Assert.True(result.GetProperty("after").GetProperty("soFar").GetBoolean());
        var row = Assert.Single(result.GetProperty("rows").EnumerateArray());
        Assert.Null(row.GetProperty("skuKey").GetString());
        var partner = await admin.GetFromJsonAsync<JsonElement>(PathFor(c, true), Token);
        Assert.Equal("KIT:0002", partner.GetProperty("rows")[0].GetProperty("skuKey").GetString());
        Assert.Equal(8, row.GetProperty("delta").GetInt32());
        Assert.DoesNotContain("private fixture", result.ToString());
        var pair = $"?from={month.AddMonths(-23):yyyy-MM}&to={month.AddMonths(-1):yyyy-MM}";
        var earlier = await admin.GetFromJsonAsync<JsonElement>(PathFor(c, true) + pair, Token);
        Assert.Empty(earlier.GetProperty("rows").EnumerateArray());
        foreach (var bad in new[] { "?from=wrong", "?from=2020-04&to=2020-02", "?from=2001-01&to=2001-02" })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.GetAsync(path + bad, Token)).StatusCode);

        var latest = await host.UseDatabaseAsync(db => db.LicenseSeatObservations.SingleAsync(s => s.CustomerId == c.Id && s.Month == month, Token));
        Assert.Equal(3, Assert.Single(JsonSerializer.Deserialize<StoredSeat[]>(latest.Rows)![0].Runs!).Quantity);
        var future = DateTimeOffset.UtcNow.AddMinutes(1);
        await host.UseDatabaseAsync(db => db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id && s.Month == month)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.ReadAt, future), Token));
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [];
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(async db =>
        {
            var current = db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id && s.Month == month);
            Assert.Contains("Design kit", (await current.SingleAsync(Token)).Rows);
            return await current.ExecuteUpdateAsync(set => set.SetProperty(s => s.ReadAt, future.AddHours(2)), Token);
        });
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(async db =>
        {
            var stored = db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id);
            var repaired = await stored.SingleAsync(s => s.Month == month, Token);
            Assert.Equal("[]", repaired.Rows);
            Assert.True(repaired.ReadAt < future.AddHours(1));
            await db.Customers.Where(x => x.Id == c.Id).ExecuteDeleteAsync(Token);
            Assert.False(await stored.AnyAsync(Token));
            return true;
        });
    }

    [Fact]
    public async Task Duplicate_and_failed_reads_keep_the_last_complete_empty_read()
    {
        var owner = await host.AddCustomerAsync();
        var c = owner.Customer;
        var admin = await host.AddPartnerAsync();
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [];
        (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [Row(3), Row(4)];
        Assert.Equal(HttpStatusCode.BadGateway, (await admin.PostAsync(Sync(c), null, Token)).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseSubscriptions.AnyAsync(s => s.CustomerId == c.Id, Token)));
        // Force a real PostgreSQL error. A catch without a savepoint would abort the inventory transaction.
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE license_seat_observations ADD CONSTRAINT empty_test CHECK (rows = '[]'::jsonb) NOT VALID", Token));
        try
        {
            host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [Row(9)];
            (await admin.PostAsync(Sync(c), null, Token)).EnsureSuccessStatusCode();
            Assert.Equal(9, await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == c.Id)
                .Select(s => s.Quantity).SingleAsync(Token)));
        }
        finally
        {
            await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE license_seat_observations DROP CONSTRAINT empty_test", Token));
        }
        var result = await owner.Client.GetFromJsonAsync<JsonElement>(PathFor(c), Token);
        Assert.EndsWith("Ask your partner to sync again.", result.GetProperty("note").GetString());
        var partner = await admin.GetFromJsonAsync<JsonElement>(PathFor(c, true), Token);
        Assert.EndsWith("Sync again.", partner.GetProperty("note").GetString());
        Assert.Contains(host.Logs, line => line.Contains("Seat history could not be saved"));
        host.PartnerCenter.Subscriptions.Remove(c.PartnerCenterId);
        Assert.Equal(HttpStatusCode.BadGateway, (await admin.PostAsync(Sync(c), null, Token)).StatusCode);
        Assert.Equal("[]", await host.UseDatabaseAsync(db => db.LicenseSeatObservations.Where(s => s.CustomerId == c.Id)
            .Select(s => s.Rows).SingleAsync(Token)));
    }

    [Fact]
    public async Task Comparison_is_scoped_to_licenses_and_the_selected_customer()
    {
        var owner = await host.AddCustomerAsync("Customer.LicenseManager");
        var other = await host.AddCustomerAsync();
        var path = PathFor(owner.Customer);
        var adminPath = PathFor(owner.Customer, true);
        var admin = await host.AddPartnerAsync();
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        host.PartnerCenter.Subscriptions[owner.Customer.PartnerCenterId] =
        [
            Row(5),
            new PartnerCenterSubscriptionResult { Id = "missing", OfferId = "TEST:2", Quantity = 10, Status = "active", RawPayload = "[]" }
        ];
        (await admin.PostAsync(Sync(owner.Customer), null, Token)).EnsureSuccessStatusCode();
        var first = await owner.Client.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.Equal(1, first.GetProperty("months").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("before").ValueKind);
        var unknown = Assert.Single(first.GetProperty("rows").EnumerateArray(), r => r.GetProperty("name").GetString() == "Unknown product");
        Assert.Equal("unknown", unknown.GetProperty("after").GetProperty("state").GetString());
        Assert.Equal(0, (await admin.GetFromJsonAsync<JsonElement>(PathFor(other.Customer, true), Token)).GetProperty("months").GetArrayLength());
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.GetAsync(adminPath, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await device.GetAsync(adminPath, Token)).StatusCode);
        foreach (var denied in new[] { await host.AddCustomerAsync("Customer.BillingReader"),
            await host.AddCustomerAsync("Customer.DeviceOperator"), await host.AddCustomerAsync(configure: c => c.AllowedModules = []) })
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.Client.GetAsync(PathFor(denied.Customer), Token)).StatusCode);
    }

    [Fact]
    public async Task Scheduled_sync_audits_a_new_history_warning_once_and_records_recovery()
    {
        var c = (await host.AddCustomerAsync()).Customer;
        host.PartnerCenter.Subscriptions[c.PartnerCenterId] = [Row(2)];
        async Task SyncRows(bool clockSkew = false)
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            ILicenseCommerceService service = clockSkew
                ? ActivatorUtilities.CreateInstance<LicenseCommerceService>(scope.ServiceProvider, new FastClock())
                : scope.ServiceProvider.GetRequiredService<ILicenseCommerceService>();
            await service.SyncSubscriptionsAsync(c.Id, null, Token);
        }
        Task<int> Events() => host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e =>
            e.CustomerId == c.Id && e.Action == "licenses.sync.completed", Token));
        await SyncRows();
        await SyncRows(clockSkew: true);
        Assert.Equal(2, await Events());
        await SyncRows(clockSkew: true);
        Assert.Equal(2, await Events());
        await SyncRows();
        Assert.Equal(3, await Events());
    }
}

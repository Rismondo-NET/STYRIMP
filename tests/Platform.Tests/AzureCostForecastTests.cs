using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services.Billing;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class AzureCostForecastTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData(2027, 2, 28)]
    [InlineData(2028, 2, 29)]
    [InlineData(2028, 4, 30)]
    [InlineData(2028, 7, 31)]
    public async Task Month_end_uses_UTC_usage_dates_even_after_midnight_in_Vienna(int year, int month, int days)
    {
        var now = new DateTimeOffset(year, month, days, 23, 30, 0, TimeSpan.Zero);
        var snapshot = new AzureCostSnapshot { Month = new(year, month, 1), SyncedAt = now, Currency = "EUR" };
        Assert.Null(AzureCostForecast.Cutoff(snapshot, now.AddMinutes(30)));
        var sub = Guid.NewGuid();
        var customer = await host.AddCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            db.AzureCostSnapshots.Add(snapshot);
            for (var day = 1; day < days; day++)
                db.AzureCosts.Add(Row(snapshot, customer.Customer.Id, sub, day, 1));
            return await db.SaveChangesAsync(Token);
        });
        var result = await Forecast(snapshot, now.ToOffset(TimeSpan.FromHours(month == 2 ? 1 : 2)));
        Assert.Equal(days, result.Report!.MonthDays);
        Assert.Equal(new DateOnly(year, month, days - 3), result.Report.Through);
        Assert.Equal(days, result.Report.Cost);
        Assert.Equal(days * 1.1m, result.Report.Total);
    }

    [Fact]
    public async Task Early_stale_kept_failed_and_disabled_reads_do_not_project()
    {
        var now = new DateTimeOffset(2028, 3, 10, 3, 0, 0, TimeSpan.Zero);
        var snapshot = new AzureCostSnapshot { Month = new(2028, 3, 1), SyncedAt = now, Currency = "EUR" };
        async Task Check(string reason, DateTimeOffset at, bool enabled = true, bool failed = false, bool partner = true)
        {
            var result = await AzureCostForecast.ReadAsync(Array.Empty<AzureCost>().AsQueryable(), [], snapshot,
                at, enabled, failed, partner, 1, Token);
            Assert.Equal(reason, result.Report!.Reason);
            Assert.Null(result.Report.Total);
            Assert.Null(result.Report.Cost);
            Assert.Empty(result.Subscriptions);
        }
        await Check("failed", now, failed: true);
        await Check("stale", now, failed: true, partner: false);
        await Check("stale", now, enabled: false, partner: false);
        snapshot.KeptEarlierData = true;
        await Check("stale", now);
        snapshot.KeptEarlierData = false;
        await Check("off", now, enabled: false);
        await Check("stale", now.AddHours(49));
        snapshot.SyncedAt = now.AddDays(-1);
        await Check("tooEarly", now);
        snapshot.SyncedAt = now.AddDays(-9);
        await Check("tooEarly", snapshot.SyncedAt);
    }

    private static AzureCost Row(AzureCostSnapshot snapshot, Guid customer, Guid sub, int day, decimal cost, string service = "Compute") =>
        new() { CustomerId = customer, SnapshotId = snapshot.Id, AzureSubscriptionId = sub, SubscriptionName = "Sample",
            UsageDate = snapshot.Month.AddDays(day - 1), Service = service, Cost = cost };

    private Task<(AzureCostForecast? Report, Dictionary<Guid, AzureCostForecast> Subscriptions)> Forecast(
        AzureCostSnapshot snapshot, DateTimeOffset now) => host.UseDatabaseAsync(async db =>
    {
        var rows = db.AzureCosts.Where(x => x.SnapshotId == snapshot.Id);
        var scope = await AzureCostForecast.SubscriptionsAsync(rows, snapshot, now, Token);
        return await AzureCostForecast.ReadAsync(rows, scope, snapshot, now, true, false, true, 1.1m, Token);
    });

    [Theory]
    [InlineData(1, 10, 90, 310)] // Daily Marketplace usage recurs like any other repeated service.
    [InlineData(3, 31, 48, 48)]
    [InlineData(5, 10, 518, 562)]
    [InlineData(6, 10, -2, 40)]
    [InlineData(4, 10, 109, 130)]
    [InlineData(8, 10, 1409, 3609)] // A spike in one service keeps the projection of the other.
    public async Task Forecast_adds_only_unreported_recurring_charges(int month, int syncDay, int soFar, int expected)
    {
        var now = new DateTimeOffset(2029, month, syncDay, 3, 0, 0, TimeSpan.Zero);
        var snapshot = new AzureCostSnapshot { Month = new(2029, month, 1), Currency = "EUR", SyncedAt = now };
        var sub = Guid.NewGuid();
        var id = (await host.AddCustomerAsync()).Customer.Id;
        var rows = Enumerable.Range(1, syncDay - 1).Select(day => Row(snapshot, id, sub, day,
            month switch { 1 => 10, 3 => day >= 29 ? 10 : 1, 4 => 1, 8 => day == 8 ? 501 : 1, _ => 2 },
            month == 1 ? "Azure Marketplace" : "Compute")).ToList();
        if (month == 5) rows.Add(Row(snapshot, id, sub, 8, 500, "Software purchase"));
        if (month == 6) rows.Add(Row(snapshot, id, sub, 9, -20, "Credit"));
        if (month == 8) rows.AddRange(Enumerable.Range(1, syncDay - 1).Select(day => Row(snapshot, id, sub, day, 100, "SQL")));
        if (month == 4) rows.Add(Row(snapshot, id, sub, 2, 100, "SendGrid Pro"));
        Assert.Equal(soFar, rows.Sum(x => x.Cost));
        await host.UseDatabaseAsync(async db =>
        {
            db.AzureCostSnapshots.Add(snapshot);
            db.AzureCosts.AddRange(rows);
            return await db.SaveChangesAsync(Token);
        });
        var result = await Forecast(snapshot, now);
        foreach (var projection in result.Subscriptions.Values.Append(result.Report!))
        {
            Assert.True(projection.Cost >= soFar);
            Assert.True(projection.Total >= soFar * 1.1m);
            Assert.Equal(expected, projection.Cost);
            Assert.Equal(expected * 1.1m, projection.Total);
        }
    }

    [Fact]
    public async Task Each_subscription_uses_its_own_start_and_idle_days_in_the_average()
    {
        var now = new DateTimeOffset(2029, 7, 20, 3, 0, 0, TimeSpan.Zero);
        var snapshot = new AzureCostSnapshot { Month = new(2029, 7, 1), Currency = "EUR", SyncedAt = now };
        var id = (await host.AddCustomerAsync()).Customer.Id;
        var midMonth = Guid.NewGuid();
        var stopped = Guid.NewGuid();
        var recent = Guid.NewGuid();
        var monthly = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            db.AzureCostSnapshots.Add(snapshot);
            for (var day = 11; day <= 19; day++) db.AzureCosts.Add(Row(snapshot, id, midMonth, day, 2));
            for (var day = 1; day <= 5; day++) db.AzureCosts.Add(Row(snapshot, id, stopped, day, .01m));
            db.AzureCosts.AddRange(Row(snapshot, id, recent, 17, 10), Row(snapshot, id, monthly, 1, 50));
            return await db.SaveChangesAsync(Token);
        });
        var (report, subs) = await Forecast(snapshot, now);
        Assert.Equal(new DateOnly(2029, 7, 11), subs[midMonth].From);
        Assert.Equal(42, subs[midMonth].Cost);
        Assert.Equal(12, subs[stopped].MissingDays);
        Assert.Equal(.09m, subs[stopped].Cost);
        Assert.Equal(10, subs[recent].Cost);
        Assert.Equal(50, subs[monthly].Cost);
        Assert.Equal(28, report!.MissingDays);
        Assert.Equal(1, report.WithoutProjection);
        Assert.Equal(102.09m, report.Cost);
    }

    private static void CheckFloor(JsonElement report)
    {
        foreach (var row in report.GetProperty("subscriptions").EnumerateArray().Append(report))
            foreach (var field in new[] { "cost", "total" })
                if (row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number)
                    Assert.True(row.GetProperty("forecast").GetProperty(field).GetDecimal() >= value.GetDecimal());
    }

    [Fact]
    public async Task Reports_isolate_prices_subscriptions_currencies_and_missing_days()
    {
        var now = new DateTimeOffset(2028, 10, 10, 3, 0, 0, TimeSpan.Zero);
        using var factory = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(new Clock(now))));
        HttpClient Client(HttpClient signedIn)
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = signedIn.DefaultRequestHeaders.Authorization;
            return client;
        }
        var own = await host.AddCustomerAsync("Customer.BillingReader", c => { c.AllowedModules = ["azure-costs"]; c.AzureMarkupPercent = 10; });
        var other = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["azure-costs"]);
        var id = own.Customer.Id;
        var sub = Guid.NewGuid();
        var second = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var month = new AzureCostSnapshot { Month = new(2028, 10, 1), Currency = "EUR", SyncedAt = now, DataThrough = new(2028, 10, 9) };
        var prior = new AzureCostSnapshot { Month = new(2028, 9, 1), Currency = "USD", SyncedAt = now, DataThrough = new(2028, 9, 30) };
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<AzureCostSync>().SingleAsync(Token);
            sync.Enabled = true;
            sync.LastSuccessAt = now;
            db.AzureCostSnapshots.AddRange(month, prior);
            db.AzureCosts.Add(Row(prior, id, sub, 1, 100000));
            for (var day = 1; day <= 7; day++)
            {
                db.AzureCosts.Add(Row(month, id, sub, day, 2));
                db.AzureCosts.Add(Row(month, id, second, day, 1));
                db.AzureCosts.Add(Row(month, other.Customer.Id, sub, day, 500));
                db.AzureCosts.Add(Row(month, other.Customer.Id, foreign, day, 100));
            }
            db.AzureCosts.AddRange(Row(month, id, sub, 3, -5, "Credit"), Row(month, id, sub, 3, 10, "Marketplace"),
                Row(month, id, sub, 3, 5, "Software purchase"),
                Row(month, id, sub, 4, 4, "RESERVATION"), Row(month, id, sub, 4, 2, "SavingsPlan"),
                Row(month, id, sub, 4, 2, "One time fee"), Row(month, id, sub, 4, 2, "One-off setup"),
                Row(month, id, sub, 9, 700), Row(month, id, sub, 0, 500));
            return await db.SaveChangesAsync(Token);
        });

        using var admin = Client(await host.AddPartnerAsync());
        using var customer = Client(own.Client);
        using var unpriced = Client(other.Client);
        var path = $"/customers/{id}/azure/costs";
        var portal = "/api/v1" + path;
        var staff = "/api/v1/admin" + path;
        var filter = "?subscriptionId=" + sub;
        Task<JsonElement> Get(HttpClient client, string path) => client.GetFromJsonAsync<JsonElement>(path, Token);
        var report = await Get(customer, portal);
        Assert.DoesNotMatch("(?i)cost|margin|markup", report.GetRawText());
        Assert.Equal("EUR", report.GetProperty("currency").GetString());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("previousTotal").ValueKind);
        Assert.Equal(1391.50m, report.GetProperty("forecast").GetProperty("total").GetDecimal());
        var partner = await Get(admin, staff);
        CheckFloor(partner);
        CheckFloor(report);
        Assert.Equal(1241, partner.GetProperty("cost").GetDecimal());
        Assert.Equal(1265, partner.GetProperty("forecast").GetProperty("cost").GetDecimal());
        Assert.Equal(1391.50m, partner.GetProperty("forecast").GetProperty("total").GetDecimal());
        Assert.Equal(1234, partner.GetProperty("subscriptions").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == sub)
            .GetProperty("forecast").GetProperty("cost").GetDecimal());
        var selected = await Get(customer, portal + filter);
        Assert.Equal(1357.40m, selected.GetProperty("forecast").GetProperty("total").GetDecimal());
        Assert.DoesNotMatch("(?i)cost|margin|markup", selected.GetRawText());
        Assert.False((await Get(customer, portal + "?month=2028-09")).TryGetProperty("forecast", out _));
        var otherPath = $"/customers/{other.Customer.Id}/azure/costs";
        var missing = await Get(unpriced, "/api/v1" + otherPath);
        Assert.DoesNotMatch("(?i)cost|margin|markup", missing.GetRawText());
        Assert.Equal("unpriced", missing.GetProperty("forecast").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("forecast").GetProperty("total").ValueKind);
        var costOnly = (await Get(admin, "/api/v1/admin" + otherPath)).GetProperty("forecast");
        Assert.Equal(18600m, costOnly.GetProperty("cost").GetDecimal());
        Assert.Equal(JsonValueKind.Null, costOnly.GetProperty("total").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await unpriced.GetAsync(portal, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await customer.GetAsync(portal + "?subscriptionId=" + foreign, Token)).StatusCode);
        foreach (var denied in new[] { customer, Client(await host.AddPartnerAsync("Partner.DeviceOperator")), Client(await host.AddPartnerAsync("partner.admin")) })
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(staff, Token)).StatusCode);
        using var viewer = Client(await host.AddPortalUserAsync(own.Customer, "Customer.Viewer"));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(portal, Token)).StatusCode);

        var late = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            db.AzureCosts.Add(Row(month, id, late, 9, 5));
            return await db.SaveChangesAsync(Token);
        });
        var partial = await Get(customer, portal);
        CheckFloor(partial);
        Assert.Equal(1, partial.GetProperty("forecast").GetProperty("withoutProjection").GetInt32());
        Assert.Equal(1397m, partial.GetProperty("forecast").GetProperty("total").GetDecimal());
        var shortHistory = (await Get(customer, portal + "?subscriptionId=" + late)).GetProperty("forecast");
        Assert.Equal(1, shortHistory.GetProperty("withoutProjection").GetInt32());
        Assert.Equal(5.5m, shortHistory.GetProperty("total").GetDecimal());
        Assert.Equal(1357.4m, (await Get(customer, portal + filter)).GetProperty("forecast").GetProperty("total").GetDecimal());
        await host.UseDatabaseAsync(async db =>
        {
            foreach (var day in new[] { 1, 2, 4, 5, 6, 7 }) db.AzureCosts.Add(Row(month, id, late, day, 5));
            return await db.SaveChangesAsync(Token);
        });
        var gap = await Get(customer, portal);
        CheckFloor(gap);
        Assert.Equal(1, gap.GetProperty("forecast").GetProperty("missingDays").GetInt32());
        Assert.Equal(1537.64m, gap.GetProperty("forecast").GetProperty("total").GetDecimal());

        // Cumulative allocation gives one of these subscriptions a cent despite independent rounding to zero.
        await host.UseDatabaseAsync(async db =>
        {
            for (var i = 0; i < 4; i++) db.AzureCosts.Add(Row(month, id, Guid.NewGuid(), 8, .004m));
            return await db.SaveChangesAsync(Token);
        });
        CheckFloor(await Get(admin, staff));
        CheckFloor(await Get(customer, portal));

        // A fresh current export is usable even after several days of failures on the previous period.
        await host.UseDatabaseAsync(async db =>
        {
            var sync = await db.Set<AzureCostSync>().SingleAsync(Token);
            sync.LastSuccessAt = now.AddDays(-4);
            sync.FailureCount = 4;
            sync.Problem = (await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == "last", Token)).Problem = "temporary";
            return await db.SaveChangesAsync(Token);
        });
        var current = await Get(customer, portal + filter);
        Assert.True(current.GetProperty("stale").GetBoolean());
        Assert.Equal(1357.4m, current.GetProperty("forecast").GetProperty("total").GetDecimal());
        await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().Where(x => x.Period == "current")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Problem, "temporary"), Token));
        var failed = await Get(customer, portal + filter);
        Assert.Equal("stale", failed.GetProperty("forecast").GetProperty("reason").GetString());
        Assert.Equal("failed", (await Get(admin, staff + filter)).GetProperty("forecast").GetProperty("reason").GetString());
        Assert.DoesNotContain("temporary", failed.GetRawText());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("forecast").GetProperty("total").ValueKind);
    }
}

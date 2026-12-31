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
            for (var day = 1; day <= days; day++)
                db.AzureCosts.Add(Row(snapshot, customer.Customer.Id, sub, day, day > days - 3 ? 500 : 1));
            return await db.SaveChangesAsync(Token);
        });
        var result = await host.UseDatabaseAsync(db => AzureCostForecast.ReadAsync(
            db.AzureCosts.Where(x => x.SnapshotId == snapshot.Id), [sub], snapshot, now.ToOffset(TimeSpan.FromHours(month == 2 ? 1 : 2)),
            true, false, false, true, 1.1m, Token));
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
        async Task Check(string reason, DateTimeOffset at, bool enabled = true, bool failed = false, bool stale = false)
        {
            var result = await AzureCostForecast.ReadAsync(Array.Empty<AzureCost>().AsQueryable(), [], snapshot,
                at, enabled, failed, stale, true, 1, Token);
            Assert.Equal(reason, result.Report!.Reason);
            Assert.Null(result.Report.Total);
            Assert.Null(result.Report.Cost);
            Assert.Empty(result.Subscriptions);
        }
        await Check("failed", now, failed: true);
        await Check("stale", now, stale: true);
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
        Assert.Equal(124.30m, report.GetProperty("forecast").GetProperty("total").GetDecimal());
        var partner = await Get(admin, staff);
        Assert.Equal(113, partner.GetProperty("forecast").GetProperty("cost").GetDecimal());
        Assert.Equal(124.30m, partner.GetProperty("forecast").GetProperty("total").GetDecimal());
        Assert.Equal(82, partner.GetProperty("subscriptions").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == sub)
            .GetProperty("forecast").GetProperty("cost").GetDecimal());
        var selected = await Get(customer, portal + filter);
        Assert.Equal(90.20m, selected.GetProperty("forecast").GetProperty("total").GetDecimal());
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
        Assert.Equal("partial", partial.GetProperty("forecast").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, partial.GetProperty("forecast").GetProperty("total").ValueKind);
        Assert.Equal(90.2m, (await Get(customer, portal + filter)).GetProperty("forecast").GetProperty("total").GetDecimal());
        await host.UseDatabaseAsync(async db =>
        {
            foreach (var day in new[] { 1, 2, 4, 5, 6, 7 }) db.AzureCosts.Add(Row(month, id, late, day, 5));
            return await db.SaveChangesAsync(Token);
        });
        Assert.Equal("gap", (await Get(customer, portal)).GetProperty("forecast").GetProperty("reason").GetString());
        await host.UseDatabaseAsync(db => db.Set<AzureCostOperation>().Where(x => x.Period == "current")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Problem, "temporary"), Token));
        var failed = await Get(customer, portal + filter);
        Assert.Equal("failed", failed.GetProperty("forecast").GetProperty("reason").GetString());
        Assert.DoesNotContain("temporary", failed.GetRawText());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("forecast").GetProperty("total").ValueKind);
    }
}

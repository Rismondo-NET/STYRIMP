using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Tests;

public sealed class RecurringSalesTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Route = "/api/v1/admin/billing/recurring-sales";

    [Fact]
    public void Totals_keep_currencies_and_cycles_separate_and_use_only_paired_lines_for_margin()
    {
        static AdminLine Line(string currency, string cycle, decimal cost, decimal? selling) =>
            new(new CustomerLine(Guid.NewGuid(), "Example", 2, cycle, null, null, selling, selling * 2, currency),
                new Breakdown(cost, null, selling, null, selling * 2, false), null);
        var totals = SalesTotal.Group([
            Line("EUR", "MONTHLY", 3, 5), Line("EUR", "MONTHLY", 15, 15), Line("EUR", "MONTHLY", 12, null),
            Line("EUR", "ANNUAL", 0, 0), Line("GBP", "MONTHLY", 8, null)]);
        Assert.Equal(3, totals.Length);
        Assert.Contains(new SalesTotal("EUR", "MONTHLY", 3, 1, 40, 36, 4, 10, 24), totals);
        Assert.Contains(new SalesTotal("EUR", "ANNUAL", 1, 0, 0, 0, 0, null, null), totals);
        Assert.Contains(new SalesTotal("GBP", "MONTHLY", 1, 1, null, null, null, null, 16), totals);
    }

    private sealed class Reads : DbCommandInterceptor
    {
        public int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Admin_report_matches_estimates_without_per_customer_reads_and_stays_out_of_the_portal()
    {
        using var admin = await host.AddPartnerAsync();
        var empty = await admin.GetFromJsonAsync<RecurringSales>(Route, Token);
        Assert.Empty(empty!.Customers);
        Assert.Empty(empty.Totals);
        var read = DateTimeOffset.UtcNow.AddHours(-2);
        var first = await host.AddCustomerAsync(configure: c =>
        {
            c.BillingMarkupPercent = 20;
            c.LicensesLastSyncSuccessAt = read;
            c.AllowedModules = ["costs"];
        });
        var second = await host.AddCustomerAsync(configure: c =>
        {
            c.BillingMarket = "DE";
            c.LicensesLastSyncStatus = "failed";
            c.LicensesLastSyncSuccessAt = read;
        });
        var third = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = read.AddDays(-3));
        var never = await host.AddCustomerAsync();
        var future = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow.AddHours(3));
        var devicesOnly = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["autopilot"]);
        await host.AddCustomerAsync(configure: c => { c.AllowedModules = ["autopilot"]; c.LicensesLastSyncSuccessAt = read; });
        var suspended = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        await BillingDatabaseTests.Import(admin, BillingTests.Header + BillingTests.Row +
            BillingTests.Row.Replace("Monthly", "Annual") + BillingTests.Row.Replace("EUR,120.06", "GBP,999"));
        await BillingDatabaseTests.Import(admin, BillingTests.Header + BillingTests.Row.Replace("AT,EUR,120.06", "DE,EUR,240"), "DE");

        static LicenseSubscription Sub(SignedInCustomer owner, string cycle = "monthly", string status = "Active", bool azure = false) =>
            new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, PartnerCenterSubscriptionId = Guid.NewGuid().ToString(),
                TermDuration = "P1Y", BillingCycle = cycle, Status = status, IsAzurePlan = azure, Quantity = 3, OfferId = "FICT-1:0001:AV" };
        var connection = await host.UseDatabaseAsync(async db =>
        {
            db.LicenseSubscriptions.AddRange(Sub(first), Sub(first, "yearly"), Sub(first, "unknown"), Sub(first, azure: true),
                Sub(first, status: "suspended"), Sub(second), Sub(suspended));
            await db.SaveChangesAsync(Token);
            return db.Database.GetConnectionString();
        });

        using var response = await admin.GetAsync(Route, Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var report = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<RecurringSales>(Token))!;
        Assert.True(report.Incomplete);
        Assert.Equal(2, report.Unpriced);
        Assert.Equal(5, report.Customers.Length);
        SalesCustomer Customer(SignedInCustomer owner) => report.Customers.Single(c => c.Id == owner.Customer.Id);
        Assert.DoesNotContain(report.Customers, c => c.Id == suspended.Customer.Id);
        Assert.DoesNotContain(report.Customers, c => c.Id == devicesOnly.Customer.Id);
        Assert.Equal(1, report.NotIncluded);
        Assert.True(Customer(future).InventoryStale);
        Assert.True(Customer(first).Incomplete);
        Assert.False(Customer(first).InventoryStale);
        Assert.False(Customer(first).MarkupMissing);
        Assert.Equal(1, Customer(first).Unpriced);
        Assert.True(Customer(second).MarkupMissing);
        Assert.True(Customer(second).InventoryStale);
        Assert.True(Customer(third).InventoryStale);
        Assert.Empty(Customer(third).Totals);
        Assert.Null(Customer(never).SubscriptionsReadAt);
        Assert.True(Customer(never).Incomplete);
        Assert.Equal(3, report.Totals.Length);
        var monthly = report.Totals.Single(t => t.BillingCycle == "MONTHLY");
        Assert.Equal(new SalesTotal("EUR", "MONTHLY", 2, 1, 36.03m, 30.03m, 6, 16.65m, 60), monthly);
        Assert.Null(report.Totals.Single(t => t.BillingCycle == "UNKNOWN").SellingPrice);
        var estimate = await admin.GetFromJsonAsync<AdminEstimate>($"/api/v1/admin/billing/customers/{first.Customer.Id}/estimate", Token);
        Assert.Equal(estimate!.SubscriptionsReadAt, Customer(first).SubscriptionsReadAt);
        Assert.Equal(SalesTotal.Group(estimate.Subscriptions), Customer(first).Totals);

        foreach (var client in new[] { first.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Route, Token)).StatusCode);
        var own = $"/api/v1/customers/{first.Customer.Id}/billing";
        Assert.Equal(HttpStatusCode.Forbidden, (await first.Client.GetAsync(own + "/recurring-sales", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(own + "/recurring-sales", Token)).StatusCode);
        var portal = await first.Client.GetStringAsync(own + "/estimate", Token);
        foreach (var field in new[] { "cost", "markup", "margin", "pricing" })
            Assert.DoesNotContain(field, portal, StringComparison.OrdinalIgnoreCase);

        await CheckLargerInventory(connection, read);
    }

    private async Task CheckLargerInventory(string? connection, DateTimeOffset read)
    {
        const int customerCount = 250, subscriptionsEach = 12;
        await host.UseDatabaseAsync(async db =>
        {
            (await db.BillingSettings.SingleAsync(Token)).MarkupPercent = 0;
            for (var index = 0; index < customerCount; index++)
            {
                var id = Guid.NewGuid();
                db.Customers.Add(new Customer { Id = id, Name = $"Example {index}", TenantId = Guid.NewGuid().ToString(),
                    PartnerCenterId = Guid.NewGuid().ToString(), LicensesLastSyncSuccessAt = read, AllowedModules = ["licenses"] });
                for (var n = 0; n < subscriptionsEach; n++)
                    db.LicenseSubscriptions.Add(new LicenseSubscription { Id = Guid.NewGuid(), CustomerId = id,
                        PartnerCenterSubscriptionId = Guid.NewGuid().ToString(), Quantity = 1, Status = "active",
                        TermDuration = "P1Y", BillingCycle = "monthly", OfferId = "FICT-1:0001:AV" });
            }
            return await db.SaveChangesAsync(Token);
        });
        var reads = new Reads();
        await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseNpgsql(connection).AddInterceptors(reads).Options);
        var report = await new EstimateService(db).RecurringSalesAsync(Token);
        Assert.InRange(reads.Count, 1, 4);
        Assert.Equal(customerCount + 5, report.Customers.Length);
        var monthly = report.Totals.Single(t => t.BillingCycle == "MONTHLY");
        Assert.Equal(customerCount * subscriptionsEach + 2, monthly.Subscriptions);
        Assert.Equal(0, monthly.Unpriced);
        Assert.Equal(36.03m + 60m + customerCount * subscriptionsEach * 10.01m, monthly.SellingPrice);
        Assert.Equal(6m, monthly.Margin);
    }
}

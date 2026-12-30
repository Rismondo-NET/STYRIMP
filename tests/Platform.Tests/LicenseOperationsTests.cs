using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.Tests;

public sealed class LicenseOperationsTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Subscription_dates_stay_scoped_and_export_only_safe_fields()
    {
        var staff = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync("Customer.Viewer");
        var disabled = await host.AddCustomerAsync(configure: c => c.AllowedModules = []);
        var devices = await host.AddCustomerAsync("Customer.DeviceOperator");
        var id = customer.Customer.Id;
        var path = $"/api/v1/customers/{id}/licenses/subscriptions";
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new LicenseSubscription
            {
                CustomerId = id, PartnerCenterSubscriptionId = "fiction", Status = "active", AutoRenewEnabled = false,
                RawPayload = JsonSerializer.Serialize(new { commitmentEndDate = DateTime.UtcNow.AddDays(10),
                    cancellationAllowedUntilDate = "2027-02-01T22:30:00Z", privateData = "withheld" })
            });
            db.LicenseSubscriptions.Add(new LicenseSubscription
            {
                CustomerId = id, PartnerCenterSubscriptionId = "unlimited", Status = "active",
                CommitmentEndAt = new DateTimeOffset(9999, 12, 10, 0, 0, 0, TimeSpan.Zero)
            });
            return db.SaveChangesAsync(Token);
        });
        foreach (var user in new[] { disabled, devices })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync(path, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync($"/api/v1/customers/{user.Customer.Id}/licenses/subscriptions", Token)).StatusCode);
            var attention = await user.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{user.Customer.Id}/attention", Token);
            Assert.Equal(JsonValueKind.Null, attention.GetProperty("customers")[0].GetProperty("licenses").ValueKind);
        }
        foreach (var result in new[] { await customer.Client.GetStringAsync(path, Token),
            await staff.GetStringAsync($"/api/v1/admin/customers/{id}/licenses/subscriptions", Token) })
        {
            Assert.DoesNotContain("withheld", result);
            Assert.DoesNotContain("rawPayload", result);
            Assert.DoesNotContain("9999-12", result);
            var items = JsonSerializer.Deserialize<JsonElement[]>(result)!;
            var dated = Assert.Single(items, s => !s.GetProperty("noEndDate").GetBoolean());
            Assert.True(dated.GetProperty("termEnd").GetDateTimeOffset() > DateTimeOffset.UtcNow);
            Assert.Equal(22, dated.GetProperty("cancellationAllowedUntilDate").GetDateTimeOffset().Hour);
            Assert.Single(items, s => s.GetProperty("noEndDate").GetBoolean());
        }
        var export = $"/api/v1/admin/licenses/export?customerId={id}";
        var csv = await staff.GetStringAsync(export, Token);
        Assert.DoesNotContain("9999-12", csv);
        Assert.DoesNotContain("withheld", csv);
        var lines = (await staff.GetStringAsync(export + "&renewal=ending", Token)).TrimEnd().Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.EndsWith(",last_synced,cancellation_allowed_until_date", lines[0].TrimEnd());
        Assert.EndsWith(",2027-02-01T22:30:00.0000000Z", lines[1]);
    }

    [Fact]
    public async Task Exports_scope_filter_and_escape_every_customer_and_provider_field()
    {
        const string path = "/api/v1/admin/licenses/export";
        var staff = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c => { c.Name = "=Example \"Test\"/"; c.LicensesSyncEnabled = false; });
        var other = await host.AddCustomerAsync(configure: c => c.LicensesSyncEnabled = false);
        await host.UseDatabaseAsync(db =>
        {
            foreach (var owner in new[] { customer, other })
            foreach (var status in new[] { "active", "suspended", "not_returned" })
                db.LicenseSubscriptions.Add(new LicenseSubscription
                {
                    CustomerId = owner.Customer.Id, PartnerCenterSubscriptionId = "+" + status, Status = status,
                    FriendlyName = "  @Example, product", BillingCycle = "-monthly", SkuPartNumber = "Sample",
                    CommitmentEndAt = new DateTimeOffset(2027, 5, 6, 9, 0, 0, TimeSpan.Zero),
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow
                });
            return db.SaveChangesAsync(Token);
        });
        var scoped = $"{path}?customerId={customer.Customer.Id}";
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.Client.GetAsync(scoped, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync($"{path}?customerId={Guid.NewGuid()}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.GetAsync($"{path}?customerId=", Token)).StatusCode);
        using var response = await staff.GetAsync(scoped + "&status=deleted&search=sAmPlE", Token);
        var csv = await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(Token);
        Assert.Matches(@"licenses-Example-+Test-\d+\.csv", response.Content.Headers.ContentDisposition!.FileName!);
        Assert.Contains(customer.Customer.TenantId, csv);
        Assert.DoesNotContain(other.Customer.TenantId, csv);
        Assert.Contains("'=Example", csv);
        Assert.Contains("'+not_returned", csv);
        Assert.Contains("'  @Example, product", csv);
        Assert.Contains("'-monthly", csv);
        Assert.Contains(",2027-05-06,", csv);
        Assert.Equal(2, csv.TrimEnd().Split('\n').Length);
        Assert.Single((await staff.GetStringAsync(scoped + "&search=missing", Token)).TrimEnd().Split('\n'));
        Assert.Contains(other.Customer.TenantId, await staff.GetStringAsync(path, Token));
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a =>
            a.CustomerId == customer.Customer.Id && a.Action == "licenses.exported", Token)));
    }

    [Fact]
    public async Task Duplicate_subscription_ids_cannot_overwrite_the_last_good_inventory()
    {
        var user = await host.AddCustomerAsync();
        var id = user.Customer.Id;
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = "one", Status = "suspended" });
            return db.SaveChangesAsync(Token);
        });
        host.PartnerCenter.Subscriptions[user.Customer.PartnerCenterId] =
            [new() { Id = "one", Status = "active" }, new() { Id = "ONE", Status = "deleted" }];
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ILicenseCommerceService>();
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => service.SyncSubscriptionsAsync(id, null, Token));
        Assert.Equal("suspended", await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == id)
            .Select(s => s.Status).SingleAsync(Token)));
    }

    [Fact]
    public async Task A_GUID_in_another_format_updates_the_stored_subscription()
    {
        var user = await host.AddCustomerAsync();
        var customer = user.Customer.Id;
        var guid = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.AddRange(
                new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = guid.ToString(), Status = "not_returned", LastSeenAt = now.AddDays(-1) },
                new() { Id = Guid.NewGuid(), CustomerId = customer, PartnerCenterSubscriptionId = guid.ToString("B"), Status = "active", LastSeenAt = now.AddDays(-9) });
            return db.SaveChangesAsync(Token);
        });
        host.PartnerCenter.Subscriptions[user.Customer.PartnerCenterId] = [new() { Id = guid.ToString("N"), Status = "active", RawPayload = "{}" }];
        await using var scope = host.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ILicenseCommerceService>().SyncSubscriptionsAsync(customer, null, Token);
        var rows = await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == customer)
            .ToDictionaryAsync(s => s.PartnerCenterSubscriptionId, s => s.Status, Token));
        Assert.Equal(new Dictionary<string, string?> { [guid.ToString()] = "active", [guid.ToString("B")] = "not_returned" }, rows);
    }

    [Fact]
    public async Task Scheduled_sync_continues_after_throttling_and_rechecks_eligibility()
    {
        var first = await host.AddCustomerAsync(configure: c => c.Name = "A");
        var withdrawn = await host.AddCustomerAsync(configure: c => c.Name = "B");
        var suspended = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var disabled = await host.AddCustomerAsync(configure: c => c.LicensesSyncEnabled = false);
        var last = await host.AddCustomerAsync(configure: c => { c.Name = "Z"; });
        host.PartnerCenter.OnSubscriptions[first.Customer.PartnerCenterId] = async () =>
        {
            await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == withdrawn.Customer.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesSyncEnabled, false), Token));
            throw new PartnerCenterApiException("Busy", null, HttpStatusCode.TooManyRequests, "1");
        };
        host.PartnerCenter.Subscriptions[last.Customer.PartnerCenterId] = [];
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var job = scope.ServiceProvider.GetRequiredService<LicenseSyncJob>();
        var start = System.Diagnostics.Stopwatch.StartNew();
        await job.RunAsync(Token);
        Assert.True(start.Elapsed >= TimeSpan.FromSeconds(1));
        foreach (var skipped in new[] { withdrawn, suspended, disabled })
            Assert.DoesNotContain(host.PartnerCenter.Calls, call => call.CustomerId == skipped.Customer.PartnerCenterId);
        Assert.All(host.PartnerCenter.Calls, call => Assert.Equal(nameof(IPartnerCenterAdapter.GetSubscriptionsAsync), call.Method));
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e =>
            e.CustomerId == first.Customer.Id || e.CustomerId == last.Customer.Id).ToArrayAsync(Token));
        Assert.Contains(events, e => e.CustomerId == first.Customer.Id && e.UserId == null && e.Action == "licenses.sync.failed");
        Assert.Contains(events, e => e.CustomerId == last.Customer.Id && e.UserId == null && e.Action == "licenses.sync.completed");

        var staff = await host.AddPartnerAsync();
        var schedule = await staff.GetFromJsonAsync<JsonElement>("/api/v1/admin/licenses/sync/schedule", Token);
        Assert.False(schedule.GetProperty("jobsEnabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, schedule.GetProperty("nextRunAt").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsync($"/api/v1/admin/customers/{suspended.Customer.Id}/licenses/sync/run", null, Token)).StatusCode);
        host.PartnerCenter.OnSubscriptions[first.Customer.PartnerCenterId] = () => throw new PartnerCenterApiException("Busy", null, HttpStatusCode.TooManyRequests, "45");
        var throttled = await staff.PostAsync($"/api/v1/admin/customers/{first.Customer.Id}/licenses/sync/run", null, Token);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(45), throttled.Headers.RetryAfter?.Delta);
    }

    [Fact]
    public void Hourly_job_does_not_overlap_and_reports_the_next_utc_run()
    {
        Assert.Equal("30 * * * *", LicenseSyncJob.Schedule);
        Assert.True(typeof(LicenseSyncJob).GetMethod(nameof(LicenseSyncJob.RunAsync))!.IsDefined(typeof(DisableConcurrentExecutionAttribute), true));
        var run = new DateTimeOffset(2027, 1, 1, 2, 30, 0, TimeSpan.Zero);
        Assert.Equal(run, LicenseSyncJob.NextRun(run.AddSeconds(-1)));
        Assert.Equal(run.AddHours(1), LicenseSyncJob.NextRun(run));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class LicenseVerificationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-03-26T14:00:00Z");
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private Task RunAsync() => host.UseDatabaseAsync(async db =>
    {
        await new LicenseVerificationJob(db, new AuditService(db), new(() => (IPartnerCenterAdapter)host.PartnerCenter),
            host.Factory.Services.GetRequiredService<InventoryRefresh>(), new Clock()).RunAsync(Token);
        return true;
    });

    [Theory]
    [InlineData("change_quantity", "active", 8, true)]
    [InlineData("change_quantity", "active", 7, false)]
    [InlineData("change_quantity", "not_returned", 8, false)]
    [InlineData("cancel", "deleted", null, true)]
    [InlineData("cancel", "not_returned", null, true)]
    [InlineData("cancel", "active", null, false)]
    [InlineData("cancel", null, null, false)]
    [InlineData("suspend", "suspended", null, true)]
    [InlineData("suspend", "active", null, false)]
    [InlineData("reactivate", "active", null, true)]
    [InlineData("reactivate", "suspended", null, false)]
    public void Compares_only_the_requested_change_and_waits_for_evidence(string type, string? status, int? seats, bool match)
    {
        var item = new LicenseSubscription { Status = status, Quantity = seats };
        var first = LicenseVerificationJob.Immediate(type, 8, item, Now, Now.AddHours(26).AddTicks(-1));
        Assert.Equal(match ? "confirmed" : "pending", first.State);
        var second = LicenseVerificationJob.Immediate(type, 8, item, Now, Now.AddHours(26));
        Assert.Equal(match ? "confirmed" : "differs", second.State);
    }

    [Theory]
    [InlineData("cancel", "cancel", null, true, "confirmed")]
    [InlineData("cancel", "unknown", null, true, "differs")]
    [InlineData("cancel", "unknown", null, false, "pending")]
    [InlineData("cancel", "extended", null, false, "pending")]
    [InlineData("change_quantity", "change", 8, false, "confirmed")]
    [InlineData("change_quantity", "change", 9, false, "pending")]
    [InlineData("change_quantity", "renew", null, false, "pending")]
    public void Only_the_explicit_schedule_for_the_requested_term_matches(string type, string state, int? quantity, bool off, string expected)
    {
        var action = new LicenseCommerceAction { ActionType = type, RenewalDate = new(2027, 3, 29) };
        var item = new LicenseSubscription { CommitmentEndAt = DateTimeOffset.Parse("2027-03-28T23:59:59Z") };
        var details = new SubscriptionDetails(null, new(state, quantity), off);
        Assert.Equal(expected, LicenseVerificationJob.Scheduled(action, 8, item, details, Now, Now).State);
        item.CommitmentEndAt = item.CommitmentEndAt.Value.AddYears(1);
        Assert.NotEqual("confirmed", LicenseVerificationJob.Scheduled(action, 8, item, details, Now, Now).State);
    }

    [Fact]
    public async Task Delta_captures_the_original_total_and_concurrent_checks_leave_one_audit_and_no_customer_details()
    {
        var owner = await host.AddCustomerAsync(configure: c =>
        {
            c.LicensesCommerceMode = "self_service";
            c.LicensesSyncEnabled = false;
        });
        var staff = await host.AddPartnerAsync();
        var id = owner.Customer.Id;
        var path = $"/api/v1/customers/{id}/licenses/actions";
        var admin = $"/api/v1/admin/customers/{id}/licenses/actions";
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = "shared",
                Status = "active", Quantity = 10, LastSeenAt = Now });
            return db.SaveChangesAsync(Token);
        });
        var response = await owner.Client.PostAsJsonAsync(path, new { actionType = "change_quantity",
            partnerCenterSubscriptionId = "shared", requestedSeatDelta = -2 }, Token);
        response.EnsureSuccessStatusCode();
        var key = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        await RunAsync();
        Assert.Equal("approved", (await staff.GetFromJsonAsync<JsonElement>(admin, Token))[0].GetProperty("status").GetString());
        (await staff.PostAsJsonAsync($"{admin}/{key}/decision", new { decision = "complete" }, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(async db =>
        {
            var customer = await db.Customers.SingleAsync(c => c.Id == id, Token);
            customer.LicensesSyncEnabled = true;
            customer.LicensesLastSyncSuccessAt = Now.AddHours(-49);
            var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == id, Token);
            item.Quantity = 8;
            var action = await db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token);
            action.ExecutedAt = Now.AddHours(-50);
            Assert.Equal(8, JsonDocument.Parse(action.Metadata!).RootElement.GetProperty("expectedTotal").GetInt32());
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync();
        Assert.True((await staff.GetFromJsonAsync<JsonElement>(admin, Token))[0].GetProperty("verification").GetProperty("waitingForSync").GetBoolean());
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, Now), Token));
        await Task.WhenAll(RunAsync(), RunAsync());
        await RunAsync();
        var page = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/admin/requests/page?requestId={key}&status=executed", Token);
        var check = page.GetProperty("linked").GetProperty("verification");
        Assert.Equal("confirmed", check.GetProperty("state").GetString());
        Assert.Equal("8 seats", check.GetProperty("observed").GetString());
        var customerResult = (await owner.Client.GetFromJsonAsync<JsonElement>(path, Token))[0];
        Assert.True(customerResult.GetProperty("confirmedByMicrosoft").GetBoolean());
        Assert.False(customerResult.TryGetProperty("verification", out _));
        var device = await host.AddPartnerAsync("Partner.DeviceOperator");
        var other = await host.AddCustomerAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await device.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.Client.GetAsync(admin, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync(path, Token)).StatusCode);
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a =>
            a.TargetId == key && a.Action == "licenses.commerce_action.verified", Token)));
    }

    [Theory]
    [InlineData("module")]
    [InlineData("sync")]
    [InlineData("suspension")]
    [InlineData("stale")]
    [InlineData("before")]
    public async Task No_renewal_read_without_eligibility_and_a_fresh_post_completion_sync(string skip)
    {
        var owner = await host.AddCustomerAsync(configure: c =>
        {
            c.LicensesLastSyncSuccessAt = skip == "stale" ? Now.AddHours(-49) : skip == "before" ? Now.AddHours(-2) : Now;
            if (skip == "module") c.AllowedModules = ["azure"];
            if (skip == "sync") c.LicensesSyncEnabled = false;
        });
        var id = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            if (skip == "suspension") (await db.Customers.SingleAsync(c => c.Id == owner.Customer.Id, Token)).Status = "suspended";
            db.LicenseCommerceActions.Add(new() { Id = id, CustomerId = owner.Customer.Id, Status = "executed",
                CreatedAt = Now.AddHours(-51), UpdatedAt = Now.AddHours(-1),
                ExecutedAt = Now.AddHours(skip == "stale" ? -50 : -1), ActionType = "cancel",
                PartnerCenterSubscriptionId = Guid.NewGuid().ToString(), RenewalCommitmentStart = Now.AddMonths(-11),
                RenewalSeats = 2, RenewalDate = new(2027, 3, 29) });
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync();
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == owner.Customer.PartnerCenterId);
        Assert.Null(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == id).Select(a => a.Metadata).SingleAsync(Token)));
    }

    [Fact]
    public async Task A_stale_sync_preserves_pending_then_a_newer_mismatch_alerts_only_staff()
    {
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = Now.AddHours(-2));
        var id = owner.Customer.Id;
        var key = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = id, PartnerCenterSubscriptionId = "item", Status = "active" });
            db.LicenseCommerceActions.AddRange(new LicenseCommerceAction { Id = key, CustomerId = id,
                ActionType = "suspend", PartnerCenterSubscriptionId = "item", Status = "executed", CreatedAt = Now.AddHours(-28), UpdatedAt = Now.AddHours(-27), ExecutedAt = Now.AddHours(-27),
                Metadata = """{"other":true}""" },
                new LicenseCommerceAction { Id = Guid.NewGuid(), CustomerId = id, ActionType = "change_quantity",
                    RequestedSeatDelta = 2, Status = "executed", CreatedAt = Now.AddHours(-28), UpdatedAt = Now.AddHours(-27), ExecutedAt = Now.AddHours(-27), PartnerCenterSubscriptionId = "item" });
            return db.SaveChangesAsync(Token);
        });
        async Task<string?> Metadata() => await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == key)
            .Select(a => a.Metadata).SingleAsync(Token));
        async Task Sync(DateTimeOffset time)
        {
            await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, time), Token));
            await RunAsync();
        }
        await RunAsync();
        var before = await Metadata();
        Assert.Contains("pending", before);
        await Sync(Now.AddHours(-49));
        Assert.Equal(before, await Metadata());
        await Sync(Now.AddMinutes(-1));
        Assert.Contains("differs", await Metadata());
        Assert.Contains("other", await Metadata());
        var staff = await host.AddPartnerAsync();
        var actions = await staff.GetFromJsonAsync<JsonElement[]>($"/api/v1/admin/customers/{id}/licenses/actions", Token);
        Assert.Contains(actions!, a => a.GetProperty("verification").GetProperty("state").GetString() == "uncheckable");
        var attention = await staff.GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token);
        var row = attention.GetProperty("customers").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);
        Assert.Equal(key, row.GetProperty("licenses").GetProperty("differingRequestIds")[0].GetGuid());
        Assert.DoesNotContain(key.ToString(), await owner.Client.GetStringAsync($"/api/v1/customers/{id}/attention", Token));
        Assert.DoesNotContain("verification", await owner.Client.GetStringAsync($"/api/v1/customers/{id}/licenses/actions", Token));
        await RunAsync();
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(a =>
            a.TargetId == key && a.Action == "licenses.commerce_action.verified", Token)));
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, "suspended"), Token));
        await Sync(Now);
        Assert.Contains("confirmed", await Metadata());
    }
}

public sealed class VerificationBudgetTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Renewal_reads_are_bounded_and_stop_for_the_shared_retry_after()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = now);
        var calls = 0;
        await host.UseDatabaseAsync(db =>
        {
            for (int i = 0; i < 53; i++)
            {
                var id = Guid.NewGuid();
                host.PartnerCenter.SubscriptionDetailsById[(owner.Customer.PartnerCenterId, id)] = () => ++calls switch
                {
                    1 => throw new PartnerCenterApiException("private", "private", HttpStatusCode.Conflict),
                    2 => new(null, EndOfTerm.Unknown, true),
                    51 => throw new PartnerCenterApiException("private", "private", HttpStatusCode.TooManyRequests, "600"),
                    _ => new(null, new("cancel"))
                };
                db.LicenseSubscriptions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, Status = "active",
                    PartnerCenterSubscriptionId = id.ToString(), LastSeenAt = now, CommitmentEndAt = now.AddDays(10) });
                db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, Status = "executed",
                    CreatedAt = now.AddHours(-3), UpdatedAt = now.AddHours(-2).AddSeconds(i),
                    ExecutedAt = now.AddHours(-2).AddSeconds(i), ActionType = "cancel", PartnerCenterSubscriptionId = id.ToString(),
                    RenewalCommitmentStart = now.AddMonths(-11), RenewalSeats = 5, RenewalDate = DateOnly.FromDateTime(now.UtcDateTime).AddDays(11) });
            }
            return db.SaveChangesAsync(Token);
        });
        async Task Run()
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<LicenseVerificationJob>().RunAsync(Token);
        }
        await Run();
        Assert.Equal(50, calls);
        var results = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Select(a => a.Metadata).ToListAsync(Token));
        Assert.Equal(48, results.Count(m => m?.Contains("confirmed") == true && m.Contains("Cancels at term end")));
        Assert.Contains(results, m => m?.Contains("Check again tomorrow") == true);
        Assert.Contains(results, m => m?.Contains("differs") == true);
        Assert.DoesNotContain(results, m => m?.Contains("private") == true);
        await Run();
        Assert.Equal(51, calls);
        await Run();
        Assert.Equal(51, calls);
    }
}

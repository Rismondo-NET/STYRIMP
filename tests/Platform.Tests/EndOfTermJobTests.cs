using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

/// <summary>The hourly end-of-term job and the places that read what it stored. Partner Center is synthetic.</summary>
public sealed class EndOfTermJobTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateTimeOffset End(int days = 20) => new(DateTime.UtcNow.Date.AddDays(days), TimeSpan.Zero);

    [Fact]
    public async Task Only_due_subscriptions_of_eligible_customers_are_read_and_stored_once_a_day()
    {
        var owner = await Customer();
        var suspended = await Customer(c => c.Status = "suspended");
        var noModule = await Customer(c => c.AllowedModules = ["autopilot"]);
        var noSync = await Customer(c => c.LicensesSyncEnabled = false);
        var due = await Subscription(owner);
        var others = new[]
        {
            await Subscription(owner, s => s.CommitmentEndAt = End(90)),
            await Subscription(owner, s => s.Status = "not_returned"),
            await Subscription(owner, s => s.IsAzurePlan = true),
            await Subscription(suspended),
            await Subscription(noModule),
            await Subscription(noSync)
        };

        await Run();
        await Run();

        Assert.Equal([due.ProviderId], Calls(owner, suspended, noModule, noSync));
        var row = await Row(due);
        Assert.Equal("renew", EndOfTermStored.Read(row).Reading!.Action);
        Assert.NotNull(row.EndOfTermReadAt);
        foreach (var other in others) Assert.Null((await Row(other)).EndOfTerm);
        // One event for the first value, none for an unchanged one.
        Assert.Equal(["success"], await Events(owner));
    }

    [Fact]
    public async Task Two_runs_at_once_read_each_subscription_once()
    {
        var owner = await Customer();
        var items = new[] { await Subscription(owner), await Subscription(owner), await Subscription(owner) };

        await Task.WhenAll(Run(), Run());

        Assert.Equal(items.Select(i => i.ProviderId).Order(), Calls(owner).Order());
        foreach (var item in items) Assert.NotNull((await Row(item)).EndOfTermReadAt);
    }

    [Fact]
    public async Task A_throttle_stops_the_run_and_a_run_after_the_wait_reads_the_rest()
    {
        var owner = await Customer();
        var first = await Subscription(owner, s => s.CommitmentEndAt = End(5));
        var throttled = await Subscription(owner, s => s.CommitmentEndAt = End(6));
        var last = await Subscription(owner, s => s.CommitmentEndAt = End(7));
        var busy = true;
        Answer(throttled, () =>
        {
            if (!busy) return new(null, new("renew"), null, End(6));
            busy = false;
            throw new PartnerCenterApiException("private", "private", HttpStatusCode.TooManyRequests, "2");
        });

        await Run();
        // The shared pause holds the next run back without a call.
        await Run();

        Assert.Equal([first.ProviderId, throttled.ProviderId], Calls(owner));
        Assert.NotNull((await Row(first)).EndOfTermReadAt);
        Assert.Null((await Row(throttled)).EndOfTerm);

        await Task.Delay(TimeSpan.FromSeconds(2.2), Token);
        await Run();

        Assert.Equal([first.ProviderId, throttled.ProviderId, throttled.ProviderId, last.ProviderId], Calls(owner));
        Assert.NotNull((await Row(throttled)).EndOfTermReadAt);
        Assert.NotNull((await Row(last)).EndOfTermReadAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_failed_read_keeps_the_last_good_value_and_shows_unknown(HttpStatusCode status)
    {
        var owner = await Customer();
        var good = new EndOfTermReading("cancel", DateOnly.FromDateTime(End().UtcDateTime), null, Past(30));
        var item = await Subscription(owner, s => Keep(s, new(good)));
        Answer(item, () => throw new PartnerCenterApiException("private", "private", status));

        await Run();
        await Run();

        Assert.Single(Calls(owner));
        var row = await Row(item);
        var stored = EndOfTermStored.Read(row);
        Assert.Equal(good, stored.Reading);
        Assert.NotNull(stored.FailedAt);
        Assert.DoesNotContain("private", row.EndOfTerm);
        var view = stored.View(row, DateTimeOffset.UtcNow)!;
        Assert.Equal("unknown", view.State);
        Assert.NotNull(view.FailedAt);
        Assert.Equal(["failed"], await Events(owner));
    }

    [Fact]
    public async Task A_changed_term_is_read_again()
    {
        var owner = await Customer();
        var old = new EndOfTermReading("cancel", DateOnly.FromDateTime(End(3).UtcDateTime), null, Past(30));
        var item = await Subscription(owner, s => Keep(s, new(old)));
        var before = await Row(item);
        Assert.Equal("unknown", EndOfTermStored.Read(before).View(before, DateTimeOffset.UtcNow)!.State);

        await Run();

        var row = await Row(item);
        Assert.Equal("renew", EndOfTermStored.Read(row).Usable(row, DateTimeOffset.UtcNow)!.Action);
    }

    [Fact]
    public async Task A_cancelled_run_keeps_what_it_finished()
    {
        var owner = await Customer();
        var first = await Subscription(owner, s => s.CommitmentEndAt = End(5));
        var second = await Subscription(owner, s => s.CommitmentEndAt = End(6));
        using var stop = new CancellationTokenSource();
        Answer(second, () =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(stop.Token));

        Assert.NotNull((await Row(first)).EndOfTermReadAt);
        Assert.Null((await Row(second)).EndOfTerm);
    }

    [Fact]
    public async Task A_database_error_for_one_customer_does_not_lose_the_others()
    {
        var broken = await Customer();
        var fine = await Customer();
        var lost = await Subscription(broken, s => s.CommitmentEndAt = End(5));
        var kept = await Subscription(fine, s => s.CommitmentEndAt = End(6));
        await host.RejectAuditEventsAsync(broken.Id);

        await Run();

        Assert.Null((await Row(lost)).EndOfTerm);
        Assert.NotNull((await Row(kept)).EndOfTermReadAt);
        Assert.Equal(["success"], await Events(fine));
    }

    [Fact]
    public async Task A_value_stored_during_the_read_is_not_overwritten_and_a_suspension_stores_nothing()
    {
        var owner = await Customer();
        var suspended = await Customer();
        var raced = await Subscription(owner, s => s.CommitmentEndAt = End(5));
        var stopped = await Subscription(suspended, s => s.CommitmentEndAt = End(6));
        var newer = new EndOfTermReading("cancel", DateOnly.FromDateTime(End(5).UtcDateTime), null, Past(-0.05));
        Answer(raced, () =>
        {
            host.UseDatabaseAsync(async db =>
            {
                var row = await db.LicenseSubscriptions.SingleAsync(s => s.Id == raced.Id);
                Keep(row, new(newer));
                return await db.SaveChangesAsync();
            }).GetAwaiter().GetResult();
            return new(null, new("renew"), null, End(5));
        });
        Answer(stopped, () =>
        {
            host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == suspended.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"))).GetAwaiter().GetResult();
            return new(null, new("renew"), null, End(6));
        });

        await Run();

        Assert.Equal("cancel", EndOfTermStored.Read(await Row(raced)).Reading!.Action);
        Assert.Null((await Row(stopped)).EndOfTerm);
    }

    [Fact]
    public async Task A_license_sync_keeps_the_stored_value()
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        await Run();
        var before = await Row(item);
        host.PartnerCenter.Subscriptions[owner.PartnerCenterId] =
            [new() { Id = item.ProviderId.ToString().ToUpperInvariant(), Status = "active", Quantity = 12,
                RawPayload = $$"""{"commitmentEndDate":"{{End(400):yyyy-MM-dd}}T00:00:00Z"}""" }];

        await using (var scope = host.Factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ILicenseCommerceService>().SyncSubscriptionsAsync(owner.Id, null, Token);

        var row = await Row(item);
        Assert.Equal(12, row.Quantity);
        Assert.Equal(before.EndOfTerm, row.EndOfTerm);
        Assert.Equal(before.EndOfTermReadAt, row.EndOfTermReadAt);
        // The new term makes it unknown until it is read.
        Assert.Equal("unknown", EndOfTermStored.Read(row).View(row, DateTimeOffset.UtcNow)!.State);
    }

    [Fact]
    public async Task A_completed_request_check_stores_the_value_and_the_job_does_not_ask_again()
    {
        var owner = await Customer(c => c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow.AddMinutes(-1));
        var item = await Subscription(owner);
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.Add(new() { Id = Guid.NewGuid(), CustomerId = owner.Id, Status = "executed", ActionType = "cancel",
                PartnerCenterSubscriptionId = item.ProviderId.ToString(), RenewalCommitmentStart = Past(24 * 300), RenewalSeats = 5,
                RenewalDate = DateOnly.FromDateTime(End(21).UtcDateTime), CreatedAt = Past(30), UpdatedAt = Past(29), ExecutedAt = Past(29) });
            return db.SaveChangesAsync(Token);
        });
        await using (var scope = host.Factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<LicenseVerificationJob>().RunAsync(Token);
        Assert.NotNull((await Row(item)).EndOfTermReadAt);

        await Run();

        Assert.Single(Calls(owner));
    }

    [Fact]
    public async Task Only_partner_administrators_see_the_stored_value()
    {
        var owner = await host.AddCustomerAsync(configure: c => c.LicensesSyncEnabled = true);
        var other = await host.AddCustomerAsync(configure: c => c.LicensesSyncEnabled = true);
        var item = await Subscription(owner.Customer, s => { s.AutoRenewEnabled = false; s.CommitmentEndAt = End(10); });
        var staff = await host.AddPartnerAsync();
        var adminPath = $"/api/v1/admin/customers/{owner.Customer.Id}/licenses/subscriptions";
        var path = $"/api/v1/customers/{owner.Customer.Id}/licenses/subscriptions";

        // Never read: no field, and the alert has no entry.
        Assert.False((await staff.GetFromJsonAsync<JsonElement>(adminPath, Token))[0].TryGetProperty("endOfTerm", out _));

        // A read from the drawer stores it.
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync($"{adminPath}/{item.Id}/reducible-seats", Token)).StatusCode);
        var shown = (await staff.GetFromJsonAsync<JsonElement>(adminPath, Token))[0].GetProperty("endOfTerm");
        Assert.Equal("renew", shown.GetProperty("state").GetString());
        Assert.True(shown.TryGetProperty("readAt", out _));
        Assert.False(shown.TryGetProperty("failedAt", out _));
        var page = await staff.GetFromJsonAsync<JsonElement>($"{adminPath}/page", Token);
        Assert.Equal("renew", page.GetProperty("items")[0].GetProperty("endOfTerm").GetProperty("state").GetString());
        var lookup = await staff.GetFromJsonAsync<JsonElement>($"{adminPath}/lookup?id={item.ProviderId}", Token);
        Assert.Equal("renew", lookup[0].GetProperty("endOfTerm").GetProperty("state").GetString());

        var alerts = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{owner.Customer.Id}/attention", Token);
        var term = Assert.Single(Licenses(alerts, owner.Customer.Id).GetProperty("termEnds").EnumerateArray());
        Assert.Equal("renew", term.GetProperty("state").GetString());
        Assert.StartsWith(item.ProviderId.ToString(), term.GetProperty("key").GetString());
        var all = await staff.GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token);
        Assert.Single(Licenses(all, owner.Customer.Id).GetProperty("termEnds").EnumerateArray());

        foreach (var url in new[] { path, $"{path}/page", $"{path}/lookup?id={item.ProviderId}", $"{path}/{item.Id}/reducible-seats" })
        {
            var body = await owner.Client.GetStringAsync(url, Token);
            Assert.DoesNotContain("endOfTerm", body);
        }
        var portal = await owner.Client.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{owner.Customer.Id}/attention", Token);
        Assert.Equal(JsonValueKind.Null, Licenses(portal, owner.Customer.Id).GetProperty("termEnds").ValueKind);

        // Another customer can neither read the subscription nor change its stored value.
        var before = (await Row(item)).EndOfTerm;
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync(
            $"/api/v1/customers/{other.Customer.Id}/licenses/subscriptions/{item.Id}/reducible-seats", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.GetAsync($"{path}/{item.Id}/reducible-seats", Token)).StatusCode);
        Assert.Equal(before, (await Row(item)).EndOfTerm);

        static JsonElement Licenses(JsonElement overview, Guid id) => overview.GetProperty("customers").EnumerateArray()
            .Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("licenses");
    }

    [Fact]
    public async Task A_failed_read_from_the_drawer_is_stored_as_failed()
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        Answer(item, () => throw new PartnerCenterApiException("private", "private", HttpStatusCode.Conflict));
        var staff = await host.AddPartnerAsync();

        var response = await staff.GetAsync($"/api/v1/admin/customers/{owner.Id}/licenses/subscriptions/{item.Id}/reducible-seats", Token);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True(EndOfTermStored.Read(await Row(item)).Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_slow_drawer_read_does_not_replace_what_was_read_while_it_waited(bool fails)
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        var last = DateOnly.FromDateTime(End().UtcDateTime);
        var newer = DateTimeOffset.MinValue;
        // While the drawer's answer is on its way, a later read of the automatic job finishes and is stored.
        Answer(item, () =>
        {
            Thread.Sleep(20);
            newer = Past(0);
            Store(item, new("renew", last, null, newer), newer).GetAwaiter().GetResult();
            Thread.Sleep(20);
            if (fails) throw new PartnerCenterApiException("private", "private", HttpStatusCode.Conflict);
            return new(null, new("cancel"), null, End());
        });
        var staff = await host.AddPartnerAsync();

        await staff.GetAsync(Seats(item), Token);

        var stored = EndOfTermStored.Read(await Row(item));
        Assert.Equal("renew", stored.Reading!.Action);
        Assert.Equal(newer, stored.Reading.ReadAt);
        Assert.False(stored.Failed);
    }

    [Fact]
    public async Task The_drawer_shows_no_answer_for_another_term()
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        Answer(item, () => new(null, new("cancel"), null, End(385)));
        var staff = await host.AddPartnerAsync();

        var shown = await staff.GetFromJsonAsync<ReducibleSeats>(Seats(item), Token);

        Assert.Equal("unknown", shown!.EndOfTerm!.State);
    }

    [Fact]
    public async Task A_cached_drawer_answer_gives_way_to_what_was_read_later()
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        var last = DateOnly.FromDateTime(End().UtcDateTime);
        Answer(item, () => new(null, new("cancel"), null, End()));
        var staff = await host.AddPartnerAsync();
        async Task<string> Shown() => (await staff.GetFromJsonAsync<ReducibleSeats>(Seats(item), Token))!.EndOfTerm!.State;
        Assert.Equal("cancel", await Shown());

        await Task.Delay(20, Token);
        await Store(item, new("renew", last, null, Past(0)), Past(0));
        Assert.Equal("renew", await Shown());
        await Task.Delay(20, Token);
        await Store(item, null, Past(0));

        Assert.Equal("unknown", await Shown());
        Assert.Single(Calls(owner));
    }

    [Fact]
    public async Task The_drawer_answer_carries_the_time_of_the_attempt_that_decided_it()
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        var last = DateOnly.FromDateTime(End().UtcDateTime);
        Answer(item, () => new(null, new("cancel"), null, End()));
        var staff = await host.AddPartnerAsync();
        async Task<(string? State, DateTimeOffset Attempted, DateTimeOffset Seats, JsonElement Term)> Shown()
        {
            var body = await staff.GetFromJsonAsync<JsonElement>(Seats(item), Token);
            var term = body.GetProperty("endOfTerm");
            return (term.GetProperty("state").GetString(), term.GetProperty("attemptedAt").GetDateTimeOffset(),
                body.GetProperty("readAt").GetDateTimeOffset(), term);
        }
        var first = await Shown();
        Assert.Equal(("cancel", first.Seats), (first.State, first.Attempted));

        // A later read succeeds: the cached answer gives way and says when that was.
        await Task.Delay(20, Token);
        var newer = Past(0);
        await Store(item, new("renew", last, null, newer), newer);
        var replaced = await Shown();
        Assert.Equal(("renew", newer, first.Seats), (replaced.State, replaced.Attempted, replaced.Seats));
        Assert.False(replaced.Term.TryGetProperty("failedAt", out _));

        // A later one fails: Unknown, dated by the failure, while the seats keep the time of their own read.
        await Task.Delay(20, Token);
        var failed = Past(0);
        await Store(item, null, failed);
        var unknown = await Shown();
        Assert.Equal(("unknown", failed, first.Seats), (unknown.State, unknown.Attempted, unknown.Seats));
        Assert.Equal(failed, unknown.Term.GetProperty("failedAt").GetDateTimeOffset());
        Assert.False(unknown.Term.TryGetProperty("expiresAt", out _));
        Assert.Single(Calls(owner));
    }

    [Fact]
    public async Task A_failed_staff_read_says_when_it_was_tried()
    {
        var owner = await host.AddCustomerAsync("Customer.Admin");
        var item = await Subscription(owner.Customer);
        Answer(item, () => throw new PartnerCenterApiException("private", "private", HttpStatusCode.Conflict));
        var staff = await host.AddPartnerAsync();

        var response = await staff.GetAsync(Seats(item), Token);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Token);

        var stored = EndOfTermStored.Read(await Row(item)).FailedAt!.Value;
        Assert.True((body.GetProperty("attemptedAt").GetDateTimeOffset() - stored).Duration() < TimeSpan.FromMilliseconds(1));
        var portal = await owner.Client.GetAsync(
            $"/api/v1/customers/{owner.Customer.Id}/licenses/subscriptions/{item.Id}/reducible-seats", Token);
        Assert.Equal(HttpStatusCode.Conflict, portal.StatusCode);
        Assert.DoesNotContain("attemptedAt", await portal.Content.ReadAsStringAsync(Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_that_could_not_be_stored_hides_the_older_value_everywhere(bool fromJob)
    {
        var owner = await host.AddCustomerAsync("Customer.Admin", c => c.LicensesSyncEnabled = fromJob);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id != owner.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesSyncEnabled, false), Token));
        var item = await Subscription(owner.Customer, s => s.AutoRenewEnabled = false);
        var at = Past(30);
        await Store(item, new("cancel", DateOnly.FromDateTime(End().UtcDateTime), null, at), at);
        await host.RejectAuditEventsAsync(owner.Customer.Id);
        Answer(item, () => throw new PartnerCenterApiException("private", "private", HttpStatusCode.Conflict));
        var staff = await host.AddPartnerAsync();

        if (fromJob) await Assert.ThrowsAsync<InvalidOperationException>(() => Run());
        else Assert.Equal(HttpStatusCode.Conflict, (await staff.GetAsync(Seats(item), Token)).StatusCode);

        // Nothing could be saved.
        Assert.Null(EndOfTermStored.Parse((await Row(item)).EndOfTerm, at).FailedAt);
        var list = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{owner.Customer.Id}/licenses/subscriptions", Token);
        var term = list[0].GetProperty("endOfTerm");
        Assert.Equal("unknown", term.GetProperty("state").GetString());
        Assert.True(term.TryGetProperty("failedAt", out _));
        var alerts = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{owner.Customer.Id}/attention", Token);
        Assert.Empty(alerts.GetProperty("customers")[0].GetProperty("licenses").GetProperty("termEnds").EnumerateArray());
    }

    [Fact]
    public async Task List_drawer_and_alert_carry_the_same_expiry()
    {
        var owner = await host.AddCustomerAsync("Customer.Admin");
        var item = await Subscription(owner.Customer, s => (s.CommitmentEndAt, s.AutoRenewEnabled) = (End(1), false));
        var staff = await host.AddPartnerAsync();
        var admin = $"/api/v1/admin/customers/{owner.Customer.Id}/licenses/subscriptions";

        var drawer = (await staff.GetFromJsonAsync<JsonElement>(Seats(item), Token)).GetProperty("endOfTerm");
        var list = (await staff.GetFromJsonAsync<JsonElement>(admin, Token))[0].GetProperty("endOfTerm");
        var alerts = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/customers/{owner.Customer.Id}/attention", Token);
        var alert = Assert.Single(alerts.GetProperty("customers")[0].GetProperty("licenses").GetProperty("termEnds").EnumerateArray());

        // The term ends before the value is 48 hours old: at the Vienna midnight that closes its last day.
        var midnight = Vienna(DateOnly.FromDateTime(End(2).UtcDateTime));
        foreach (var shown in new[] { drawer, list, alert })
            Assert.Equal(midnight, shown.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(item.Id, alert.GetProperty("subscriptionId").GetGuid());
        foreach (var shown in new[] { drawer, list, alert })
            Assert.Equal(End(1).ToString("yyyy-MM-dd"), shown.GetProperty("termDay").GetString());
        foreach (var shown in new[] { list, alert })
            Assert.Equal(drawer.GetProperty("attemptedAt").GetDateTimeOffset().ToUnixTimeMilliseconds(),
                shown.GetProperty("attemptedAt").GetDateTimeOffset().ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task A_drawer_answer_after_a_sync_replaced_the_term_names_the_new_term_day()
    {
        var owner = await Customer();
        var item = await Subscription(owner, s => s.CommitmentEndAt = End(3));
        var staff = await host.AddPartnerAsync();
        // The sync runs while the page with the old term is still open.
        await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.Id == item.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.CommitmentEndAt, End(368)).SetProperty(s => s.LastSeenAt, DateTimeOffset.UtcNow)));
        Answer(item, () => new(null, new("renew"), null, End(368)));

        var term = (await staff.GetFromJsonAsync<JsonElement>(Seats(item), Token)).GetProperty("endOfTerm");

        Assert.Equal(("renew", End(368).ToString("yyyy-MM-dd")),
            (term.GetProperty("state").GetString(), term.GetProperty("termDay").GetString()));
    }

    // A success and a failure at the same stored time: storage keeps microseconds, so the two cannot be told apart.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task At_the_same_stored_time_the_list_and_the_drawer_show_unknown(bool failureFirst)
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        var last = DateOnly.FromDateTime(End().UtcDateTime);
        Answer(item, () => new(null, new("cancel"), null, End()));
        var staff = await host.AddPartnerAsync();
        var list = $"/api/v1/admin/customers/{owner.Id}/licenses/subscriptions";
        async Task<string?> Listed() => (await staff.GetFromJsonAsync<JsonElement>(list, Token))[0]
            .GetProperty("endOfTerm").GetProperty("state").GetString();
        var drawer = await staff.GetFromJsonAsync<JsonElement>(Seats(item), Token);
        Assert.Equal("cancel", drawer.GetProperty("endOfTerm").GetProperty("state").GetString());
        var at = drawer.GetProperty("readAt").GetDateTimeOffset();
        if (failureFirst)
        {
            at = Past(0);
            await Store(item, null, at);
            await Store(item, new("cancel", last, null, at), at);
        }
        else await Store(item, null, at);

        Assert.Equal("unknown", await Listed());
        var cached = await staff.GetFromJsonAsync<JsonElement>(Seats(item), Token);
        Assert.Equal("unknown", cached.GetProperty("endOfTerm").GetProperty("state").GetString());
        Assert.Single(Calls(owner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task At_the_same_time_the_job_leaves_unknown(bool jobFails)
    {
        var owner = await Customer();
        var item = await Subscription(owner);
        var last = DateOnly.FromDateTime(End().UtcDateTime);
        // Between two microseconds, as a clock gives it.
        var at = Past(0).AddTicks(7);
        Answer(item, () =>
        {
            // Another reader finishes with the opposite result, dated the same instant.
            Store(item, jobFails ? new("renew", last, null, at) : null, at).GetAwaiter().GetResult();
            if (jobFails) throw new PartnerCenterApiException("private", "private", HttpStatusCode.Conflict);
            return new(null, new("renew"), null, End());
        });
        await using (var scope = host.Factory.Services.CreateAsyncScope())
            await ActivatorUtilities.CreateInstance<EndOfTermReadJob>(scope.ServiceProvider, new At(at)).RunAsync(Token);

        Assert.Single(Calls(owner));
        var stored = EndOfTermStored.Read(await Row(item));
        Assert.True(stored.Failed);
        var staff = await host.AddPartnerAsync();
        var list = await staff.GetFromJsonAsync<JsonElement>($"/api/v1/admin/customers/{owner.Id}/licenses/subscriptions", Token);
        Assert.Equal("unknown", list[0].GetProperty("endOfTerm").GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_subscription_that_changed_after_the_plan_was_made_is_not_read()
    {
        var owner = await Customer();
        var other = await Customer();
        var first = await Subscription(owner, s => s.CommitmentEndAt = End(5));
        var read = await Subscription(owner, s => s.CommitmentEndAt = End(6));
        var moved = await Subscription(owner, s => s.CommitmentEndAt = End(7));
        var switchedOff = await Subscription(other, s => s.CommitmentEndAt = End(8));
        Answer(first, () =>
        {
            // Another reader, a sync and an administrator act while the run is under way.
            Store(read, new("cancel", DateOnly.FromDateTime(End(6).UtcDateTime), null, Past(0)), Past(0)).GetAwaiter().GetResult();
            host.UseDatabaseAsync(async db =>
            {
                await db.LicenseSubscriptions.Where(s => s.Id == moved.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.CommitmentEndAt, End(200)));
                return await db.Customers.Where(c => c.Id == other.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesSyncEnabled, false));
            }).GetAwaiter().GetResult();
            return new(null, new("renew"), null, End(5));
        });

        await Run();

        Assert.Equal([first.ProviderId], Calls(owner, other));
    }

    [Fact]
    public async Task An_answer_for_a_term_that_changed_during_the_read_is_not_stored_as_a_value()
    {
        var owner = await Customer();
        var item = await Subscription(owner, s => s.CommitmentEndAt = End(5));
        Answer(item, () =>
        {
            host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.Id == item.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.CommitmentEndAt, End(40)))).GetAwaiter().GetResult();
            return new(null, new("cancel"), null, End(5));
        });

        await Run();

        var stored = EndOfTermStored.Read(await Row(item));
        Assert.Null(stored.Reading);
        Assert.True(stored.Failed);
    }

    [Fact]
    public async Task A_result_that_cannot_be_saved_is_not_asked_for_again_that_day()
    {
        var owner = await Customer();
        await Subscription(owner);
        await host.RejectAuditEventsAsync(owner.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run());
        await Run();

        Assert.Single(Calls(owner));
    }

    [Fact]
    public void The_job_runs_at_its_own_minute_without_overlap_or_retry()
    {
        Assert.Equal(Cron.Hourly(15), EndOfTermReadJob.Schedule);
        var method = typeof(EndOfTermReadJob).GetMethod(nameof(EndOfTermReadJob.RunAsync))!;
        Assert.Single(method.GetCustomAttributes(typeof(DisableConcurrentExecutionAttribute), false));
        Assert.Equal(0, ((AutomaticRetryAttribute)method.GetCustomAttributes(typeof(AutomaticRetryAttribute), false).Single()).Attempts);
    }

    private sealed class At(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record Item(Guid Id, Guid ProviderId, Guid CustomerId, string PartnerCenterId);

    private static string Seats(Item item) =>
        $"/api/v1/admin/customers/{item.CustomerId}/licenses/subscriptions/{item.Id}/reducible-seats";

    // Stores one finished read, as every reader does.
    private Task<bool> Store(Item item, EndOfTermReading? reading, DateTimeOffset readAt) => host.UseDatabaseAsync(async db =>
    {
        await using var scope = host.Factory.Services.CreateAsyncScope();
        return await EndOfTermStore.SaveAsync(db, scope.ServiceProvider.GetRequiredService<IAuditService>(), item.CustomerId,
            item.Id, _ => reading, readAt, DateTimeOffset.UtcNow, CancellationToken.None);
    });

    private static DateTimeOffset Vienna(DateOnly day) => new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue),
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna")), TimeSpan.Zero);

    private static DateTimeOffset Past(double hours)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-hours);
        return at.AddTicks(-(at.Ticks % 10));
    }

    private static void Keep(LicenseSubscription row, EndOfTermStored stored)
    {
        row.EndOfTerm = stored.ToJson();
        row.EndOfTermReadAt = stored.Reading?.ReadAt;
    }

    // The job reads every eligible customer of the database, so each test switches the earlier ones off.
    private async Task<Customer> Customer(Action<Customer>? configure = null)
    {
        var customer = new Customer
        {
            Id = Guid.NewGuid(), Name = "Test customer", TenantId = Guid.NewGuid().ToString(), PartnerCenterId = Guid.NewGuid().ToString(),
            Status = "active", AllowedModules = ["licenses"], LicensesSyncEnabled = true,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        configure?.Invoke(customer);
        await host.UseDatabaseAsync(async db =>
        {
            if (!earlierOff)
            {
                earlierOff = true;
                await db.Customers.ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesSyncEnabled, false), Token);
            }
            db.Customers.Add(customer);
            return await db.SaveChangesAsync(Token);
        });
        return customer;
    }

    private bool earlierOff;

    private async Task<Item> Subscription(Customer customer, Action<LicenseSubscription>? configure = null)
    {
        var provider = Guid.NewGuid();
        var row = new LicenseSubscription
        {
            Id = Guid.NewGuid(), CustomerId = customer.Id, PartnerCenterSubscriptionId = provider.ToString(), Status = "active",
            CommitmentEndAt = End(), LastSeenAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        configure?.Invoke(row);
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(row);
            return db.SaveChangesAsync(Token);
        });
        var end = row.CommitmentEndAt;
        Answer(customer.PartnerCenterId, provider, () => new(null, new("renew"), null, end));
        return new(row.Id, provider, customer.Id, customer.PartnerCenterId);
    }

    private Task<LicenseSubscription> Row(Item item) =>
        host.UseDatabaseAsync(db => db.LicenseSubscriptions.AsNoTracking().SingleAsync(s => s.Id == item.Id, Token));

    private Task<List<string?>> Events(Customer customer) => host.UseDatabaseAsync(db => db.AuditEvents
        .Where(e => e.CustomerId == customer.Id && e.Action == "licenses.end_of_term.checked")
        .OrderBy(e => e.CreatedAt).Select(e => e.Result).ToListAsync(Token));

    // The provider IDs that were asked for, in order.
    private List<Guid> Calls(params Customer[] customers)
    {
        var ids = customers.Select(c => c.PartnerCenterId).ToHashSet();
        lock (asked) return asked.Where(a => ids.Contains(a.Customer)).Select(a => a.Subscription).ToList();
    }

    private readonly List<(string Customer, Guid Subscription)> asked = [];

    // Every answer of the fake notes that it was asked.
    private void Answer(string customer, Guid subscription, Func<SubscriptionDetails> answer) =>
        host.PartnerCenter.SubscriptionDetailsById[(customer, subscription)] = () =>
        {
            lock (asked) asked.Add((customer, subscription));
            return answer();
        };

    private void Answer(Item item, Func<SubscriptionDetails> answer) => Answer(item.PartnerCenterId, item.ProviderId, answer);

    private async Task Run(CancellationToken? token = null)
    {
        await using var scope = host.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EndOfTermReadJob>().RunAsync(token ?? Token);
    }
}

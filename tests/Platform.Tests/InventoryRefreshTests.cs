using Platform.Core.Entities;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class InventoryRefreshTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private InventoryRefresh Refresh => host.Factory.Services.GetRequiredService<InventoryRefresh>();
    private static string Path(SignedInCustomer c, string area, bool admin = false) =>
        $"/api/v1/{(admin ? "admin/" : "")}customers/{c.Customer.Id}/{area}/refresh";

    [Fact]
    public async Task Scope_roles_and_switches_are_checked_before_reading()
    {
        var viewer = await host.AddCustomerAsync("Customer.Viewer", c => c.LicensesSyncEnabled = false);
        var device = await host.AddCustomerAsync("Customer.DeviceOperator");
        var partner = await host.AddPartnerAsync("Partner.DeviceOperator");
        var off = await host.AddCustomerAsync(configure: c => c.AllowedModules = []);
        var admin = await host.AddPartnerAsync();
        foreach (var (client, path) in new[] {
            (viewer.Client, Path(device, "devices")), (device.Client, Path(device, "licenses")),
            (viewer.Client, Path(viewer, "licenses", true)), (partner, Path(device, "licenses", true)) })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path, null, Token)).StatusCode);
        foreach (var (client, path) in new[] { (viewer.Client, Path(viewer, "licenses")), (admin, Path(off, "devices", true)) })
        {
            var response = await client.PostAsync(path, null, Token);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("disabled", (await response.Content.ReadFromJsonAsync<RefreshResult>(Token))!.Outcome);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/customers/{Guid.NewGuid()}/devices/overview", Token)).StatusCode);
        Assert.DoesNotContain(host.PartnerCenter.Calls, c => c.CustomerId == viewer.Customer.PartnerCenterId || c.CustomerId == off.Customer.PartnerCenterId);
        Assert.Equal(HttpStatusCode.OK, (await partner.PostAsync(Path(device, "devices", true), null, Token)).StatusCode);
        Assert.Equal("current", (await Refresh.RunAsync(device.Customer.Id, true, token: TestContext.Current.CancellationToken)).Outcome);
    }

    [Fact]
    public async Task Two_customers_run_together_and_a_disconnected_browser_does_not_cancel_joiners()
    {
        var a = await host.AddCustomerAsync();
        var b = await host.AddCustomerAsync();
        var c = await host.AddCustomerAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.OnSubscriptions[a.Customer.PartnerCenterId] = async () => { started.SetResult(); await release.Task; return []; };
        host.PartnerCenter.OnSubscriptions[b.Customer.PartnerCenterId] = async () => { second.SetResult(); await release.Task; return []; };
        host.PartnerCenter.Subscriptions[c.Customer.PartnerCenterId] = [];
        using var browser = new CancellationTokenSource();
        var first = a.Client.PostAsync(Path(a, "licenses"), null, browser.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(60), Token);
        var joined = Refresh.RunAsync(a.Customer.Id, false, token: TestContext.Current.CancellationToken);
        browser.Cancel();
        var other = Refresh.RunAsync(b.Customer.Id, false, token: TestContext.Current.CancellationToken);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(60), Token);
        var third = Refresh.RunAsync(c.Customer.Id, false, token: TestContext.Current.CancellationToken);
        Assert.False(third.IsCompleted);
        Assert.DoesNotContain(host.PartnerCenter.Calls, call => call.CustomerId == c.Customer.PartnerCenterId);
        release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.All(await Task.WhenAll(joined, other, third), result => Assert.Equal("synced", result.Outcome));
        Assert.Single(host.PartnerCenter.Calls, call => call.CustomerId == a.Customer.PartnerCenterId);
    }

    [Theory]
    [InlineData(false, 4, "current", "current")]
    [InlineData(false, 6, "current", "synced")]
    [InlineData(true, 14, "current", "current")]
    [InlineData(true, 16, "current", "synced")]
    [InlineData(true, 31, "synced", "current")]
    [InlineData(false, 31, "synced", "current")]
    public async Task Scheduled_and_view_limits(bool devices, int minutes, string scheduled, string view)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-minutes);
        var c = await host.AddCustomerAsync(configure: c => c.LicensesLastSyncSuccessAt = at);
        host.PartnerCenter.Subscriptions[c.Customer.PartnerCenterId] = [];
        if (devices) await host.UseDatabaseAsync(db =>
        {
            db.AuditEvents.Add(new() { Id = Guid.NewGuid(), CustomerId = c.Customer.Id, Action = "autopilot.partner_center_sync.completed", CreatedAt = at });
            return db.SaveChangesAsync(Token);
        });
        Assert.Equal(scheduled, (await Refresh.RunAsync(c.Customer.Id, devices, RefreshReason.Scheduled, token: TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(view, (await Refresh.RunAsync(c.Customer.Id, devices, token: TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal("current", (await Refresh.RunAsync(c.Customer.Id, devices, token: TestContext.Current.CancellationToken)).Outcome);
    }

    [Fact]
    public async Task Completing_a_request_does_not_wait_for_partner_center()
    {
        var c = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.OnSubscriptions[c.Customer.PartnerCenterId] = async () => { started.TrySetResult(); await release.Task; return []; };
        var id = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseCommerceActions.Add(new() { Id = id, CustomerId = c.Customer.Id, Status = "approved", ActionType = "buy",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync(Token);
        });
        var response = await admin.PostAsJsonAsync($"/api/v1/admin/customers/{c.Customer.Id}/licenses/actions/{id}/decision",
            new { decision = "complete" }, Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(60), Token);
        var joined = Refresh.RunAsync(c.Customer.Id, false, token: Token);
        release.SetResult();
        Assert.Equal("current", (await joined).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_manual_sync_waits_for_a_running_read_only_as_long_as_its_request_allows(bool devices)
    {
        var id = Guid.NewGuid();
        using var running = await Refresh.LockAsync(id, devices, false, Token);
        using (InteractiveWait.Begin(overall: TimeSpan.FromMilliseconds(200)))
        {
            var error = await Assert.ThrowsAsync<PartnerCenterApiException>(() =>
                Refresh.LockAsync(id, devices, !devices, Token).WaitAsync(TimeSpan.FromSeconds(30), Token));
            Assert.Equal("Partner Center did not answer in time.", error.Message);
        }
        // Without a request behind it, as in a job, the read keeps waiting and gets its turn.
        var job = Refresh.LockAsync(id, devices, false, Token);
        await Task.Delay(400, Token);
        Assert.False(job.IsCompleted);
        running.Dispose();
        using var turn = await job.WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    [Fact]
    public async Task An_automatic_device_read_waits_for_the_manual_one_and_uses_its_result()
    {
        var c = await host.AddCustomerAsync();
        var key = c.Customer.PartnerCenterId;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.Batches[key] = new() { Id = "a" };
        host.PartnerCenter.OnDeviceBatches[key] = async () => { started.TrySetResult(); await release.Task; };
        async Task Manual()
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IAutopilotPartnerCenterSyncService>().SyncCustomerAsync(c.Customer.Id, "manual", cancellationToken: Token);
        }
        int Reads() { lock (host.PartnerCenter.Calls) return host.PartnerCenter.Calls.Count(x => x.CustomerId == key && x.Method == nameof(IPartnerCenterAdapter.GetDeviceBatchesAsync)); }
        var manual = Manual();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(60), Token);
        var second = Manual();
        var view = Refresh.RunAsync(c.Customer.Id, true, token: Token);
        await Task.Delay(200, Token);
        Assert.Equal(1, Reads());
        release.SetResult();
        await Task.WhenAll(manual, second);
        Assert.Equal("current", (await view).Outcome);
        Assert.Equal(2, Reads());
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AutopilotPartnerCenterDevices.CountAsync(d => d.CustomerId == c.Customer.Id, Token)));
        var overview = await c.Client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/customers/{c.Customer.Id}/devices/overview", Token);
        Assert.True(overview.GetProperty("automatic").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_manual_license_sync_waits_for_the_automatic_read(bool suspended)
    {
        var c = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var key = c.Customer.PartnerCenterId;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.Subscriptions[key] = [];
        host.PartnerCenter.OnSubscriptions[key] = async () => { await release.Task; return []; };
        int Reads() { lock (host.PartnerCenter.Calls) return host.PartnerCenter.Calls.Count(x => x.CustomerId == key); }
        var view = Refresh.RunAsync(c.Customer.Id, false, token: Token);
        for (var i = 0; i < 100 && Reads() == 0; i++) await Task.Delay(50, Token);
        var manual = admin.PostAsync($"/api/v1/admin/customers/{c.Customer.Id}/licenses/sync/run", null, Token);
        await Task.Delay(300, Token);
        Assert.Equal(1, Reads());
        if (suspended) await host.UseDatabaseAsync(db => db.Customers.Where(x => x.Id == c.Customer.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "suspended"), Token));
        release.SetResult();
        Assert.Equal(suspended ? "disabled" : "synced", (await view).Outcome);
        Assert.Equal(suspended ? HttpStatusCode.Forbidden : HttpStatusCode.OK, (await manual).StatusCode);
        Assert.Equal(suspended ? 1 : 2, Reads());
    }

    [Theory]
    [InlineData(false, "success")]
    [InlineData(false, "failed")]
    [InlineData(true, "success")]
    public async Task Times_ahead_of_the_clock_neither_count_as_current_nor_block_a_read(bool devices, string status)
    {
        var c = await host.AddCustomerAsync();
        var id = c.Customer.Id;
        host.PartnerCenter.Subscriptions[c.Customer.PartnerCenterId] = [];
        var future = DateTimeOffset.UtcNow.AddDays(2);
        await host.UseDatabaseAsync(async db =>
        {
            if (devices) db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), CustomerId = id, CreatedAt = future,
                Action = "autopilot.partner_center_sync.completed", TargetType = "customer", Result = "success" });
            await db.SaveChangesAsync(Token);
            return await db.Customers.Where(x => x.Id == id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.LicensesLastSyncStatus, status)
                .SetProperty(x => x.LicensesLastSyncAttemptAt, future)
                .SetProperty(x => x.LicensesLastSyncSuccessAt, status == "success" ? future : null), Token);
        });
        Assert.Equal("synced", (await Refresh.RunAsync(id, devices, token: Token)).Outcome);
    }

    [Theory]
    [InlineData(false, true)]
    // The database never learns of this failure, so only the process remembers it.
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Times_ahead_of_the_clock_do_not_hide_a_new_failure(bool devices, bool stored)
    {
        var c = await host.AddCustomerAsync();
        var id = c.Customer.Id;
        var key = c.Customer.PartnerCenterId;
        var future = DateTimeOffset.UtcNow.AddDays(2);
        var prefix = devices ? "autopilot.partner_center_sync." : "licenses.sync.";
        await host.UseDatabaseAsync(async db =>
        {
            foreach (var outcome in new[] { "completed", "failed" })
                db.AuditEvents.Add(new AuditEvent { Id = Guid.NewGuid(), CustomerId = id, TargetType = "customer",
                    CreatedAt = outcome == "failed" ? future : future.AddDays(-4), Action = prefix + outcome, Result = "success" });
            await db.SaveChangesAsync(Token);
            return await db.Customers.Where(x => x.Id == id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.LicensesLastSyncStatus, "failed")
                .SetProperty(x => x.LicensesLastSyncAttemptAt, future)
                .SetProperty(x => x.LicensesLastSyncSuccessAt, future), Token);
        });
        Exception Down() => stored ? new PartnerCenterApiException("test", null, System.Net.HttpStatusCode.BadGateway)
            : new InvalidOperationException("test");
        if (devices) host.PartnerCenter.OnDeviceBatches[key] = () => throw Down();
        else host.PartnerCenter.OnSubscriptions[key] = () => throw Down();

        Assert.Equal("failed", (await Refresh.RunAsync(id, devices, token: Token)).Outcome);
        Assert.Equal("waiting", (await Refresh.RunAsync(id, devices, token: Token)).Outcome);

        lock (host.PartnerCenter.Calls) Assert.Single(host.PartnerCenter.Calls, x => x.CustomerId == key);
        // The new failure is recorded although an entry dated ahead says "failed" already.
        if (stored) Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.CustomerId == id &&
            e.Action == prefix + "failed" && e.CreatedAt <= DateTimeOffset.UtcNow, Token)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remembered_failure_ahead_of_a_corrected_clock_does_not_block_the_next_read(bool devices)
    {
        var c = await host.AddCustomerAsync();
        host.PartnerCenter.Subscriptions[c.Customer.PartnerCenterId] = [];
        // Only the process holds this time. It stays there when the server clock is set back.
        var failures = (System.Collections.Concurrent.ConcurrentDictionary<(Guid, bool), DateTimeOffset>)typeof(InventoryRefresh)
            .GetField("failures", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Refresh)!;
        failures[(c.Customer.Id, devices)] = DateTimeOffset.UtcNow.AddDays(2);
        Assert.Equal("synced", (await Refresh.RunAsync(c.Customer.Id, devices, token: Token)).Outcome);
    }

    [Fact]
    public async Task A_device_row_dated_in_the_future_does_not_hide_a_current_one()
    {
        var c = await host.AddCustomerAsync();
        var id = c.Customer.Id;
        await host.UseDatabaseAsync(db =>
        {
            foreach (var at in new[] { DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(2) })
                db.AutopilotPartnerCenterDevices.Add(new AutopilotPartnerCenterDevice { Id = Guid.NewGuid(), CustomerId = id,
                    PartnerCenterDeviceId = Guid.NewGuid().ToString(), DeviceGroupId = "g", DeviceGroupName = "g", SyncedAt = at });
            return db.SaveChangesAsync(Token);
        });
        Assert.Equal("current", (await Refresh.RunAsync(id, true, token: Token)).Outcome);
    }

    [Fact]
    public async Task A_manual_sync_replaces_an_attempt_dated_in_the_future()
    {
        var c = await host.AddCustomerAsync();
        var id = c.Customer.Id;
        host.PartnerCenter.Subscriptions[c.Customer.PartnerCenterId] = [];
        await host.UseDatabaseAsync(db => db.Customers.Where(x => x.Id == id).ExecuteUpdateAsync(
            set => set.SetProperty(x => x.LicensesLastSyncAttemptAt, DateTimeOffset.UtcNow.AddDays(2)), Token));
        var admin = await host.AddPartnerAsync();
        (await admin.PostAsync($"/api/v1/admin/customers/{id}/licenses/sync/run", null, Token)).EnsureSuccessStatusCode();
        var stored = await host.UseDatabaseAsync(db => db.Customers.AsNoTracking().SingleAsync(x => x.Id == id, Token));
        Assert.Equal("success", stored.LicensesLastSyncStatus);
        Assert.True(stored.LicensesLastSyncAttemptAt < DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task A_cancelled_job_does_not_cancel_a_visitor_who_joined_its_read()
    {
        var c = await host.AddCustomerAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PartnerCenter.OnSubscriptions[c.Customer.PartnerCenterId] = async () => { await release.Task; return []; };
        using var job = new CancellationTokenSource();
        var scheduled = Refresh.RunAsync(c.Customer.Id, false, RefreshReason.Scheduled, job.Token);
        var visitor = Refresh.RunAsync(c.Customer.Id, false, token: Token);
        job.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scheduled);
        release.SetResult();
        Assert.Equal("synced", (await visitor).Outcome);
    }

    [Fact]
    public async Task Device_rows_advance_without_audit_noise_and_group_changes_and_removals_are_visible()
    {
        var c = await host.AddCustomerAsync();
        var id = c.Customer.Id;
        var key = c.Customer.PartnerCenterId;
        async Task<DateTimeOffset> Sync(string? group, int count)
        {
            if (group == null) host.PartnerCenter.Batches.Remove(key);
            else host.PartnerCenter.Batches[key] = new() { Id = group };
            await using var scope = host.Factory.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<IAutopilotPartnerCenterSyncService>();
            await service.SyncCustomerAsync(id, "view", cancellationToken: Token);
            var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == id &&
                e.Action == "autopilot.partner_center_sync.completed").ToArrayAsync(Token));
            Assert.Equal(count, events.Length);
            Assert.All(events, e => Assert.Contains("view", e.Detail));
            var overview = await c.Client.GetFromJsonAsync<System.Text.Json.JsonElement>(
                $"/api/v1/customers/{id}/devices/overview", Token);
            Assert.Equal(group == null ? 0 : 1, overview.GetProperty("totalCount").GetInt32());
            return overview.GetProperty("syncedAt").GetDateTimeOffset();
        }

        var first = await Sync("a", 1);
        Assert.True(await Sync("a", 1) > first);
        await Sync("b", 2);
        // The stored copy lacks the hash that Partner Center now reports.
        await host.UseDatabaseAsync(db => db.AutopilotPartnerCenterDevices.Where(d => d.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.HardwareHash, (string?)null), Token));
        await Sync("b", 3);
        await Sync(null, 4);
        await Sync(null, 4);
        Assert.Equal("current", (await Refresh.RunAsync(id, true, token: Token)).Outcome);
    }

    [Fact]
    public async Task Automatic_audit_tracks_changes_and_both_outcome_transitions()
    {
        var c = await host.AddCustomerAsync();
        var id = c.Customer.Id;
        var key = c.Customer.PartnerCenterId;
        async Task Sync(int? quantity, int count, string? offer = null)
        {
            if (quantity == null) host.PartnerCenter.Subscriptions.Remove(key);
            else host.PartnerCenter.Subscriptions[key] = [new() { Id = "one", Quantity = quantity, OfferId = offer, RawPayload = "{}" }];
            await using var scope = host.Factory.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<ILicenseCommerceService>();
            if (quantity == null) await Assert.ThrowsAsync<PartnerCenterApiException>(() => service.SyncSubscriptionsAsync(id, null, Token));
            else await service.SyncSubscriptionsAsync(id, null, Token);
            var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == id && e.Action.StartsWith("licenses.sync.")).ToArrayAsync(Token));
            Assert.Equal(count, events.Length);
            Assert.All(events, e => Assert.Contains("scheduled", e.Detail));
        }
        await Sync(1, 1);
        await Sync(1, 1);
        await Sync(2, 2);
        await Sync(null, 3);
        await Sync(null, 3);
        Assert.Equal("waiting", (await Refresh.RunAsync(id, false, token: TestContext.Current.CancellationToken)).Outcome);
        await Sync(2, 4);
        await Sync(2, 4);
        await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddHours(-25)), Token));
        await Sync(2, 5);
        await Sync(2, 6, "offer");
    }
}

public sealed class InventoryThrottleTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task Failed_license_read_pauses_devices_and_hides_provider_text()
    {
        var customer = await host.AddCustomerAsync();
        var refresh = host.Factory.Services.GetRequiredService<InventoryRefresh>();
        host.PartnerCenter.OnSubscriptions[customer.Customer.PartnerCenterId] = () =>
            throw new PartnerCenterApiException("private", "private", HttpStatusCode.TooManyRequests, "864000");
        var result = await refresh.RunAsync(customer.Customer.Id, false, token: TestContext.Current.CancellationToken);
        Assert.Equal("failed", result.Outcome);
        Assert.DoesNotContain("private", result.Message);
        var waiting = await refresh.RunAsync(customer.Customer.Id, true, token: TestContext.Current.CancellationToken);
        Assert.Equal("waiting", waiting.Outcome);
        Assert.True(waiting.RetryAt > DateTimeOffset.UtcNow.AddHours(23));
        Assert.Single(host.PartnerCenter.Calls);

        // A scheduled job gives its worker back, and no header stops the console for more than a day.
        var scheduled = await refresh.RunAsync(customer.Customer.Id, true, RefreshReason.Scheduled, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal("waiting", scheduled.Outcome);
        Assert.True(scheduled.RetryAt <= DateTimeOffset.UtcNow.AddHours(24));
    }
}

/// <summary>The real adapter with made-up HTTP answers, because its own retries must respect the shared pause.</summary>
public sealed class InventoryProviderTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> requests = new();

    private InventoryRefresh Start(Func<string, Task<HttpResponseMessage>> answer, Action? signingIn = null) =>
        Build(answer, signingIn).Services.GetRequiredService<InventoryRefresh>();

    private WebApplicationFactory<Program> Build(Func<string, Task<HttpResponseMessage>> answer, Action? signingIn = null) =>
        host.Factory.WithWebHostBuilder(builder => builder
            .UseSetting("PartnerCenter:TenantId", "00000000-0000-0000-0000-000000000001")
            .UseSetting("PartnerCenter:ClientId", "00000000-0000-0000-0000-000000000002").ConfigureTestServices(services =>
        {
            services.RemoveAll<IPartnerCenterAdapter>();
            services.AddSingleton<IRuntimeClientSecrets>(new Secrets(signingIn));
            services.AddScoped<IPartnerCenterAdapter, PartnerCenterAdapter>();
            services.AddHttpClient("PartnerCenter").ConfigurePrimaryHttpMessageHandler(() => new Handler(async path =>
            {
                requests.Enqueue(path);
                return await answer(path);
            }));
        }));

    private static Task<HttpResponseMessage> Json(string body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    private static Task<HttpResponseMessage> SignedIn() => Json("""{"access_token":"synthetic","expires_in":3600}""");
    private static Task<HttpResponseMessage> Throttled(string? retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };
        if (retryAfter != null) response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return Task.FromResult(response);
    }

    [Theory]
    [InlineData("864000")]
    [InlineData("date")]
    public async Task A_long_pause_ends_the_read_at_once_and_covers_other_customers(string header)
    {
        var (a, b) = (await host.AddCustomerAsync(), await host.AddCustomerAsync());
        var refresh = Start(path => path.EndsWith("/token") ? SignedIn() : Throttled(header == "date" ? DateTimeOffset.UtcNow.AddMinutes(20).ToString("R") : header));
        var first = await refresh.RunAsync(a.Customer.Id, false, token: Token).WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal("failed", first.Outcome);
        Assert.True(first.RetryAt > DateTimeOffset.UtcNow.AddMinutes(15));
        Assert.Equal("waiting", (await refresh.RunAsync(b.Customer.Id, true, token: Token)).Outcome);
        Assert.Equal("waiting", (await refresh.RunAsync(b.Customer.Id, false, RefreshReason.Scheduled, Token).WaitAsync(TimeSpan.FromSeconds(60), Token)).Outcome);
        Assert.Equal(2, requests.Count);
    }

    [Theory]
    [InlineData("pause", "waiting")]
    [InlineData("switch", "disabled")]
    [InlineData("suspended", "disabled")]
    public async Task A_running_read_stops_before_its_next_request(string change, string outcome)
    {
        var (a, b) = (await host.AddCustomerAsync(), await host.AddCustomerAsync());
        InventoryRefresh refresh = null!;
        refresh = Start(async path =>
        {
            if (path.EndsWith("/token")) return await SignedIn();
            if (path.EndsWith("/subscriptions")) return await Throttled("120");
            if (path.EndsWith("/deviceBatches")) return await Json("""{"items":[{"id":"g1"},{"id":"g2"}]}""");
            if (change == "pause") await refresh.RunAsync(b.Customer.Id, false, token: Token);
            else await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == a.Customer.Id).ExecuteUpdateAsync(set => set
                .SetProperty(c => c.AutopilotPartnerCenterSyncEnabled, change != "switch")
                .SetProperty(c => c.Status, change == "suspended" ? "suspended" : "active"), Token));
            return await Json("""{"items":[{"id":"device"}]}""");
        });
        Assert.Equal(outcome, (await refresh.RunAsync(a.Customer.Id, true, token: Token).WaitAsync(TimeSpan.FromSeconds(60), Token)).Outcome);
        Assert.DoesNotContain(requests, path => path.Contains("/g2/"));
        await host.UseDatabaseAsync(async db =>
        {
            Assert.False(await db.AutopilotPartnerCenterDevices.AnyAsync(d => d.CustomerId == a.Customer.Id, Token));
            Assert.False(await db.AuditEvents.AnyAsync(e => e.CustomerId == a.Customer.Id && e.Action == "autopilot.partner_center_sync.failed", Token));
            return true;
        });
    }

    [Fact]
    public async Task A_pause_that_starts_while_the_switch_is_checked_still_stops_the_request()
    {
        var (a, b) = (await host.AddCustomerAsync(), await host.AddCustomerAsync());
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var throttle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task locked = Task.CompletedTask;
        var refresh = Start(async path =>
        {
            if (path.EndsWith("/token")) return await SignedIn();
            if (path.EndsWith("/subscriptions")) { reading.SetResult(); await throttle.Task; return await Throttled("120"); }
            if (path.EndsWith("/deviceBatches")) return await Json("""{"items":[{"id":"g1"},{"id":"g2"}]}""");
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The table lock keeps the next check of the switch waiting until the other read was throttled.
            locked = host.UseDatabaseAsync(async db =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(Token);
                await db.Database.ExecuteSqlRawAsync("LOCK TABLE customers IN ACCESS EXCLUSIVE MODE", Token);
                held.SetResult();
                await Task.Delay(300, Token);
                throttle.SetResult();
                await Task.Delay(300, Token);
                return true;
            });
            await held.Task;
            return await Json("""{"items":[{"id":"device"}]}""");
        });
        var other = refresh.RunAsync(b.Customer.Id, false, token: Token);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(60), Token);
        Assert.Equal("waiting", (await refresh.RunAsync(a.Customer.Id, true, token: Token).WaitAsync(TimeSpan.FromSeconds(60), Token)).Outcome);
        await Task.WhenAll(locked, other);
        Assert.DoesNotContain(requests, path => path.Contains("/g2/"));
    }

    [Fact]
    public async Task Devices_are_not_stored_when_the_switch_is_turned_off_at_the_last_moment()
    {
        var c = await host.AddCustomerAsync();
        Task change = Task.CompletedTask;
        var refresh = Start(async path =>
        {
            if (path.EndsWith("/token")) return await SignedIn();
            if (path.EndsWith("/deviceBatches")) return await Json("""{"items":[{"id":"g1"}]}""");
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            change = host.UseDatabaseAsync(async db =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(Token);
                await db.Customers.Where(x => x.Id == c.Customer.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.AutopilotPartnerCenterSyncEnabled, false), Token);
                changed.SetResult();
                await Task.Delay(500, Token);
                await transaction.CommitAsync(Token);
                return true;
            });
            await changed.Task;
            return await Json("""{"items":[{"id":"device"}]}""");
        });
        Assert.Equal("disabled", (await refresh.RunAsync(c.Customer.Id, true, token: Token).WaitAsync(TimeSpan.FromSeconds(60), Token)).Outcome);
        await change;
        Assert.False(await host.UseDatabaseAsync(db => db.AutopilotPartnerCenterDevices.AnyAsync(d => d.CustomerId == c.Customer.Id, Token)));
    }

    [Fact]
    public async Task A_job_shares_one_waiting_time_over_its_customers()
    {
        var (a, b) = (await host.AddCustomerAsync(), await host.AddCustomerAsync());
        var refresh = Start(path => path.EndsWith("/token") ? SignedIn() : Throttled("2"));
        var budget = new WaitBudget(TimeSpan.FromSeconds(3));
        Assert.Equal("failed", (await refresh.RunAsync(a.Customer.Id, false, RefreshReason.Scheduled, Token, budget)).Outcome);
        Assert.Equal(3, requests.Count);
        Assert.Equal("waiting", (await refresh.RunAsync(b.Customer.Id, false, RefreshReason.Scheduled, Token, budget)).Outcome);
        Assert.Equal(3, requests.Count);
    }

    [Fact]
    public async Task A_throttled_read_that_may_not_wait_long_enough_is_a_failure()
    {
        var c = await host.AddCustomerAsync();
        var refresh = Start(path => path.EndsWith("/token") ? SignedIn() : Throttled(null));
        Assert.Equal("failed", (await refresh.RunAsync(c.Customer.Id, false, RefreshReason.Scheduled, Token, new WaitBudget(TimeSpan.FromSeconds(10)))).Outcome);
        Assert.Equal(2, requests.Count);
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.CustomerId == c.Customer.Id && e.Action == "licenses.sync.failed", Token)));
    }

    [Theory]
    [InlineData(429, null)]
    [InlineData(503, "120")]
    public async Task A_throttled_sign_in_stops_the_next_one(int status, string? retryAfter)
    {
        var (a, b) = (await host.AddCustomerAsync(), await host.AddCustomerAsync());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var both = new CountdownEvent(2);
        var refresh = Start(async _ =>
        {
            await release.Task;
            var response = await Throttled(retryAfter);
            response.StatusCode = (HttpStatusCode)status;
            return response;
        }, () => { if (!both.IsSet) both.Signal(); });
        var reads = new[] { refresh.RunAsync(a.Customer.Id, false, token: Token), refresh.RunAsync(b.Customer.Id, true, token: Token) };
        // Both have passed the first check and ask for a token.
        Assert.True(await Task.Run(() => both.Wait(TimeSpan.FromSeconds(60)), Token));
        await Task.Delay(100, Token);
        release.SetResult();
        var outcomes = (await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(60), Token)).Select(r => r.Outcome).Order();
        Assert.Equal(["failed", "waiting"], outcomes);
        Assert.Single(requests);
    }

    [Fact]
    public async Task A_manual_sync_that_ends_on_a_throttle_without_a_time_keeps_the_usual_automatic_pause()
    {
        var (a, b) = (await host.AddCustomerAsync(), await host.AddCustomerAsync());
        var factory = Build(path => path.EndsWith("/token") ? SignedIn() : Throttled(null));
        var refresh = factory.Services.GetRequiredService<InventoryRefresh>();
        var partner = await host.AddPartnerAsync();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = partner.DefaultRequestHeaders.Authorization;

        var answer = await client.PostAsync($"/api/admin/customers/{a.Customer.Id}/autopilot-partner-center-sync/run", null, Token);

        Assert.Equal(HttpStatusCode.TooManyRequests, answer.StatusCode);
        // Microsoft named no time. The automatic reads wait the usual 30 seconds, not the minute that the person was told.
        var waiting = await refresh.RunAsync(b.Customer.Id, true, token: Token);
        Assert.Equal("waiting", waiting.Outcome);
        Assert.InRange(waiting.RetryAt!.Value - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45));
    }

    private sealed class Secrets(Action? read) : IRuntimeClientSecrets
    {
        public CurrentClientSecret GetCurrent(string key)
        {
            read?.Invoke();
            return new("synthetic-secret", Guid.Empty, "00000000-0000-0000-0000-000000000002");
        }
    }

    private sealed class Handler(Func<string, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request.RequestUri!.AbsolutePath);
    }
}

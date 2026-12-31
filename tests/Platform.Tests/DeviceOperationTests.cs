using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.Files;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed partial class DeviceOperationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>, IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly MoveProvider provider = (MoveProvider)DispatchProxy.Create<IPartnerCenterAdapter, MoveProvider>();
    private readonly TestClock clock = new();
    private readonly TestStorage storage = new();
    private readonly List<Guid> queue = [];
    private WebApplicationFactory<Program>? factory;
    private SignedInCustomer user = null!;
    private HttpClient client = null!;
    private string Root => $"/api/v1/customers/{user.Customer.Id}/devices/autopilot";
    private IConfiguration Config => factory!.Services.GetRequiredService<IConfiguration>();
    private Guid Operation => Assert.Single(queue);

    public async ValueTask InitializeAsync()
    {
        user = await host.AddCustomerAsync();
        provider.Customer = user.Customer.PartnerCenterId;
        provider.ExistingTarget = true;
        provider.BeforeDelete = async id =>
        {
            // A second connection must already see the committed operation, matching identity,
            // profile and delete intent. A tracked but uncommitted EF entity is insufficient.
            var rows = await host.UseDatabaseAsync(db => db.AutopilotDevices.AsNoTracking().Where(d => d.BatchId == Operation).ToArrayAsync(Token));
            var device = Assert.Single(rows, r => MoveState.Read(r.GraphImportId!).DeviceId == id);
            var state = MoveState.Read(device.GraphImportId!);
            Assert.Equal(("removing", "A", "B", "profile"), (state.Step, state.Source, state.Target, device.ProfileId));
            Assert.Equal("Serial" + id, device.Serial);
            Assert.Contains(device.Id.ToString(), System.Text.Encoding.UTF8.GetString(storage.Bytes!));
        };
        SetUpHost(true);
    }

    private void SetUpHost(bool enabled, IPartnerCenterAdapter? adapter = null)
    {
        factory = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(adapter ?? (IPartnerCenterAdapter)provider);
            services.AddSingleton<IObjectStorageService>(storage);
            // The legacy batch detail service injects a Hangfire client even on GET.
            // Keep Hangfire storage out of this in-process worker test.
            services.AddSingleton<Hangfire.IBackgroundJobClient, NoBackgroundJobs>();
            services.AddSingleton<DeviceOperationClock>(clock);
            services.AddSingleton(new DeviceOperationQueue(enabled, id => { queue.Add(id); return "job"; }));
        }));
        Config[DeviceProviderWrites.SettingName] = "true";
        client = As(user.Client);
    }

    private HttpClient As(HttpClient original)
    {
        var result = factory!.CreateClient();
        result.DefaultRequestHeaders.Authorization = original.DefaultRequestHeaders.Authorization;
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (factory != null) await factory.DisposeAsync();
    }

    private static DeviceMoveRequest Selection(bool confirm = true, bool bulk = false) =>
        new(bulk ? [new("1", "A"), new("2", "A")] : [new("1", "A")], "B", false, confirm);

    private async Task StartAsync(bool bulk = false)
    {
        var response = await client.PostAsJsonAsync(Root + "/moves", Selection(bulk: bulk), Token);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(Operation, (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("operationId").GetGuid());
    }

    private async Task RunAsync(Guid? id = null)
    {
        await using var scope = factory!.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DeviceOperationJob>().RunAsync(id ?? Operation, Token);
    }

    private async Task<DateTimeOffset?> AdvanceAsync()
    {
        await using var scope = factory!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DeviceOperationJob>().AdvanceAsync(Operation, Token);
    }

    private async Task RecoverAsync()
    {
        await using var scope = factory!.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RecoverDeviceOperationsJob>().RunAsync(Token);
    }

    private async Task<int> UnfinishedAsync()
    {
        await using var scope = factory!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DeviceOperationReader>().CountUnfinishedAsync(Token);
    }

    private Task<int> MarkStaleAsync(Guid id) =>
        host.UseDatabaseAsync(db => db.AutopilotBatches.Where(b => b.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.UpdatedAt, clock.Now.AddMinutes(-16)), Token));

    private async Task<JsonElement> DetailAsync(Guid? id = null)
    {
        var response = await client.GetStringAsync($"{Root}/operations/{id ?? Operation}", Token);
        Assert.DoesNotContain("raw-private", response);
        Assert.DoesNotContain("private-key", response);
        Assert.DoesNotContain("private-hash", response);
        return JsonSerializer.Deserialize<JsonElement>(response);
    }

    private async Task AssertOutcomes(params string[] outcomes)
    {
        var detail = await DetailAsync();
        Assert.Equal(outcomes, detail.GetProperty("results").EnumerateArray().Select(d => d.GetProperty("status").GetString()));
        Assert.Equal(outcomes.All(o => o == "moved") ? "completed" : "failed", detail.GetProperty("operation").GetProperty("status").GetString());
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == Operation).ToArrayAsync(Token));
        Assert.Equal(outcomes.Length, events.Count(e => e.Action == "autopilot.move.device_result"));
        Assert.DoesNotContain(events, e => e.Detail!.Contains("raw-private") || e.Detail!.Contains("private-key") || e.Detail!.Contains("private-hash"));
    }

    [Fact]
    public async Task All_devices_are_preflighted_and_the_risk_must_be_confirmed()
    {
        var request = Selection(confirm: false, bulk: true);
        var preview = await client.PostAsJsonAsync(Root + "/moves/preflight", request, Token);
        var result = await preview.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(2, result.GetProperty("notProvenDeviceIds").GetArrayLength());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "/moves", request, Token)).StatusCode);
        provider.Devices["2"] = new() { Id = "2", ProfileReadable = true };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "/moves", Selection(bulk: true), Token)).StatusCode);
        provider.Devices["2"] = new() { Id = "2", HardwareHash = "private-hash" };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "/moves", Selection(bulk: true), Token)).StatusCode);
        Assert.Empty(queue);
        Assert.Empty(provider.Writes);
    }

    [Fact]
    public async Task A_changed_second_device_stops_the_plan_before_the_first_delete()
    {
        await StartAsync(bulk: true);
        provider.Devices["2"] = new() { Id = "2", ProfileReadable = false };
        await RunAsync();
        Assert.Empty(provider.Writes);
        await AssertOutcomes("failed", "skipped");
    }

    [Fact]
    public async Task Existing_group_and_exact_product_registration_are_supported()
    {
        provider.Devices["1"] = new() { Id = "1", SerialNumber = "Serial1", ProductKey = "private-key", ProfileReadable = true, ProfileId = "profile" };
        var response = await client.PostAsJsonAsync(Root + "/moves", Selection(false), Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await RunAsync();
        Assert.Equal("private-key", provider.LastRegistration?.ProductKey);
        Assert.True(provider.UploadToExisting);
        await AssertOutcomes("moved");
    }

    [Fact]
    public async Task Disabled_writes_refuse_malformed_requests_before_any_read()
    {
        Config[DeviceProviderWrites.SettingName] = "false";
        foreach (var endpoint in new[] { "/moves", "/moves/preflight" })
        {
            var response = await client.PostAsync(Root + endpoint, new StringContent("{"), Token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("DEVICE_CHANGES_DISABLED", await response.Content.ReadAsStringAsync(Token));
        }
        Assert.Empty(queue);
        Assert.Empty(provider.Writes);
    }

    [Fact]
    public async Task A_missing_target_or_more_than_one_hundred_selections_cannot_queue_a_move()
    {
        provider.ExistingTarget = false;
        var request = Selection();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "/moves", request, Token)).StatusCode);
        var oversized = Selection() with { Devices = Enumerable.Range(1, 101).Select(i => new MoveSelection(i.ToString(), "A")).ToArray() };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Root + "/moves", oversized, Token)).StatusCode);
        Assert.Empty(queue);
    }

    [Fact]
    public async Task Missing_or_uncommitted_journal_cannot_start_a_move()
    {
        storage.Corrupt = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync(Root + "/moves", Selection(), Token)).StatusCode);
        storage.Corrupt = false;
        await host.RejectAuditEventsAsync(user.Customer.Id);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync(Root + "/moves", Selection(), Token)).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.AutopilotBatches.AnyAsync(b => b.CustomerId == user.Customer.Id, Token)));
        Assert.Empty(queue);
        Assert.Empty(provider.Writes);
    }

    [Fact]
    public async Task Only_one_move_is_admitted_and_duplicate_workers_do_not_repeat_writes()
    {
        var requests = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync(Root + "/moves", Selection(), Token)));
        Assert.Single(requests, r => r.StatusCode == HttpStatusCode.Accepted);
        Assert.Single(requests, r => r.StatusCode == HttpStatusCode.Conflict);
        await Task.WhenAll(RunAsync(), RunAsync());
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal(["delete", "add", "profile"], provider.Writes);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{Root}/batches/{Operation}", Token)).StatusCode);
        var recent = await client.GetFromJsonAsync<JsonElement>(Root + "/operations", Token);
        Assert.Equal(Operation, recent.GetProperty("items")[0].GetProperty("operationId").GetGuid());
    }

    [Theory]
    [InlineData("delete-refused", "failed", 0)]
    [InlineData("delete-timeout", "unconfirmed", 0)]
    [InlineData("processing", "unconfirmed", 1)]
    [InlineData("broken-status", "unconfirmed", 1)]
    [InlineData("broken-inventory", "unconfirmed", 0)]
    [InlineData("wrong-status", "unconfirmed", 1)]
    [InlineData("restore-refused", "restore_failed", 2)]
    [InlineData("profile-refused", "unconfirmed", 1)]
    [InlineData("profile-missing", "unconfirmed", 1)]
    [InlineData("add-timeout", "unconfirmed", 1)]
    [InlineData("add-server-error", "unconfirmed", 1)]
    [InlineData("wrong-location", "unconfirmed", 1)]
    public async Task Unsafe_result_stops_the_whole_move(string failure, string outcome, int registrations)
    {
        provider.Failure = failure;
        await StartAsync(bulk: true);
        await RunAsync();
        await AssertOutcomes(outcome, "skipped");
        Assert.Equal(1, provider.Writes.Count(w => w == "delete"));
        Assert.Equal(registrations, provider.Writes.Count(w => w is "add" or "restore"));
        if (failure is "processing" or "broken-status") Assert.Equal(40, provider.Polls);
        if (failure is "add-timeout" or "add-server-error" or "processing" or "broken-status")
        {
            var message = (await DetailAsync()).GetProperty("results")[0].GetProperty("message").GetString();
            Assert.Contains("not registered in any Device Group", message);
            Assert.Contains("Wait for any pending request", message);
        }
        Assert.True(provider.Devices.ContainsKey("2"));
    }

    [Fact]
    public async Task First_refusal_restores_just_one_of_three_and_skips_both_remaining_devices()
    {
        provider.Failure = "808";
        provider.AddSourceDevice("4", "A");
        var selection = Selection() with { Devices = [new("1", "A"), new("2", "A"), new("3", "A")] };
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync(Root + "/moves", selection, Token)).StatusCode);
        await RunAsync();
        await RunAsync();
        await AssertOutcomes("restored", "skipped", "skipped");
        Assert.Equal(["delete", "add", "restore", "profile"], provider.Writes);
        Assert.True(provider.Devices.ContainsKey("2") && provider.Devices.ContainsKey("3"));
        foreach (var row in (await DetailAsync()).GetProperty("results").EnumerateArray().Skip(1))
        {
            var message = row.GetProperty("message").GetString();
            Assert.Contains("restored", message);
            Assert.Contains("No later devices were changed", message);
            Assert.Contains("Start a new move without", message);
        }
    }

    [Theory]
    [InlineData("delete-timeout-applied", "moved")]
    [InlineData("one-broken-inventory", "moved")]
    [InlineData("808", "restored")]
    [InlineData("812", "restored")]
    [InlineData("add-refused", "restored")]
    [InlineData("", "moved")]
    public async Task Every_checkpoint_can_resume_in_a_fresh_worker(string failure, string outcome)
    {
        provider.Failure = failure;
        await StartAsync(bulk: true);
        for (var i = 0; i < 50; i++)
        {
            var next = await AdvanceAsync();
            if (next == null) break;
            if (next > clock.Now) await clock.DelayAsync(next.Value - clock.Now, Token);
        }
        await AssertOutcomes(outcome, outcome == "restored" ? "skipped" : "moved");
        Assert.Equal(outcome == "restored" ? 1 : 2, provider.Writes.Count(w => w == "delete"));
        Assert.Equal(outcome == "restored" ? 1 : 2, provider.Writes.Count(w => w == "profile"));
        Assert.Equal(outcome == "restored" ? 1 : 0, provider.Writes.Count(w => w == "restore"));
        Assert.All(provider.Devices.Values, device => Assert.Equal("profile", device.ProfileId));
        Assert.Contains(TimeSpan.FromSeconds(120), clock.Delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unsent_writes_recheck_each_step_after_the_persisted_delay(bool tokenFailure)
    {
        provider.Failure = "808";
        provider.TokenFailure = tokenFailure;
        foreach (var action in new[] { "delete", "add", "restore", "profile" }) provider.Unsent[action] = 1;
        await StartAsync();
        var checks = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var next = await AdvanceAsync();
            if (next == null) break;
            if (next.Value - clock.Now == TimeSpan.FromSeconds(245))
            {
                var prior = provider.Writes.Count;
                var inventoryReads = provider.InventoryReads;
                checks.Add((await DetailAsync()).GetProperty("results")[0].GetProperty("status").GetString()!);
                Assert.Equal(next, await AdvanceAsync());
                Assert.Equal(prior, provider.Writes.Count);
                Assert.Equal(inventoryReads, provider.InventoryReads);
                await clock.DelayAsync(next.Value - clock.Now, Token);
                next = await AdvanceAsync();
                Assert.Equal(inventoryReads + 1, provider.InventoryReads);
                Assert.Equal(prior + 1, provider.Writes.Count);
            }
            if (next > clock.Now) await clock.DelayAsync(next.Value - clock.Now, Token);
        }
        Assert.Equal(["pending", "removed", "restoring", "checking_registration"], checks);
        Assert.Equal(["delete", "delete", "add", "add", "restore", "restore", "profile", "profile"], provider.Writes);
        await AssertOutcomes("restored");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_throttled_registration_is_not_repeated_while_the_list_may_lag(bool applied)
    {
        provider.Failure = applied ? "add-limit-applied" : "add-limit";
        await StartAsync();
        DateTimeOffset? sent = null;
        for (var i = 0; i < 30; i++)
        {
            var next = await AdvanceAsync();
            var adds = provider.Writes.Count(w => w == "add");
            if (adds == 1) sent ??= clock.Now;
            if (adds == 2) { Assert.True(clock.Now - sent >= TimeSpan.FromMinutes(2)); break; }
            if (next == null) break;
            if (next > clock.Now) await clock.DelayAsync(next.Value - clock.Now, Token);
        }
        await RunAsync();
        await AssertOutcomes(applied ? "unconfirmed" : "moved");
        Assert.Equal(applied ? 1 : 2, provider.Writes.Count(w => w == "add"));
        Assert.Single(provider.Devices.Values, d => d.SerialNumber == "Serial1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_throttled_registration_waits_for_a_list_read_after_the_deadline(bool older)
    {
        provider.Failure = "add-limit";
        await StartAsync();
        DateTimeOffset? next = null;
        while (!provider.Writes.Contains("add")) next = await AdvanceAsync();
        var deadline = clock.Now.AddMinutes(2);
        await clock.DelayAsync(next!.Value - clock.Now, Token);
        if (older)
            await host.UseDatabaseAsync(async db =>
            {
                // A checkpoint of a version that did not know the wait.
                var device = await db.AutopilotDevices.SingleAsync(d => d.BatchId == Operation, Token);
                var state = MoveState.Read(device.GraphImportId!);
                state.SettleUntil = null;
                device.GraphImportId = state.Encode();
                return await db.SaveChangesAsync(Token);
            });
        else
            // The read starts before the deadline and ends after it.
            provider.BeforeInventory = _ => clock.DelayAsync(TimeSpan.FromMinutes(3), Token);
        next = await AdvanceAsync();
        provider.BeforeInventory = null;
        Assert.Equal(!older, clock.Now > deadline);
        Assert.True(next > clock.Now);
        Assert.Single(provider.Writes, "add");
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal(2, provider.Writes.Count(w => w == "add"));
    }

    [Fact]
    public async Task Stopping_a_throttled_move_of_an_older_version_does_not_ask_for_another_registration()
    {
        provider.Failure = "add-limit";
        await StartAsync();
        while (!provider.Writes.Contains("add")) await AdvanceAsync();
        await host.UseDatabaseAsync(async db =>
        {
            var device = await db.AutopilotDevices.SingleAsync(d => d.BatchId == Operation, Token);
            var state = MoveState.Read(device.GraphImportId!);
            state.SettleUntil = null;
            device.GraphImportId = state.Encode();
            var batch = await db.AutopilotBatches.SingleAsync(b => b.Id == Operation, Token);
            (await db.Customers.SingleAsync(c => c.Id == batch.CustomerId, Token)).AllowedModules = [];
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync();
        Assert.Single(provider.Writes, "add");
        var message = await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == Operation)
            .Select(d => d.UserErrorReason).SingleAsync(Token));
        Assert.Contains("Wait for any pending request", message);
    }

    [Theory]
    [InlineData("delete", "pending", "failed", "device is unchanged")]
    [InlineData("add", "removed", "unconfirmed", "Wait for any pending request")]
    [InlineData("restore", "restoring", "unconfirmed", "Wait for any pending request")]
    [InlineData("profile", "checking_registration", "unconfirmed", "profile is unconfirmed")]
    public async Task Each_unsent_write_has_its_own_durable_limit(string action, string check, string outcome, string message)
    {
        if (action == "restore") provider.Failure = "808";
        if (action != "delete") provider.Unsent["delete"] = 1;
        provider.TokenFailure = action == "restore";
        provider.Unsent[action] = 50;
        await StartAsync(bulk: true);
        await RunAsync();
        await RunAsync();
        await AssertOutcomes(outcome, "skipped");
        Assert.Equal(40, provider.Writes.Count(w => w == action));
        var states = await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == Operation)
            .Select(d => d.GraphImportId).ToArrayAsync(Token));
        var state = states.Select(s => MoveState.Read(s!)).Single(s => s.Row == 1);
        Assert.Equal(40, state.WriteAttempts[check]);
        if (action != "delete") Assert.Equal(2, state.WriteAttempts["pending"]);
        Assert.Contains(message, (await DetailAsync()).GetProperty("results")[0].GetProperty("message").GetString());
        Assert.Equal(action == "delete", provider.Devices.ContainsKey("1"));
        Assert.Equal(action == "profile", provider.Devices.ContainsKey("new-Serial1"));
    }

    [Fact]
    public async Task Throttled_delete_cannot_bypass_fresh_bulk_preflight()
    {
        provider.Unsent["delete"] = 1;
        await StartAsync(bulk: true);
        Assert.Equal(clock.Now.AddSeconds(245), await AdvanceAsync());
        provider.Devices["2"] = new() { Id = "2", ProfileReadable = false };
        await RunAsync();
        await AssertOutcomes("failed", "skipped");
        Assert.Equal(["delete"], provider.Writes);
        Assert.True(provider.Devices.ContainsKey("1"));
    }

    [Theory]
    [InlineData("before-delete", "unconfirmed")]
    [InlineData("after-delete", "moved")]
    [InlineData("before-add", "unconfirmed")]
    [InlineData("after-add", "moved")]
    [InlineData("before-profile", "unconfirmed")]
    [InlineData("after-profile", "moved")]
    [InlineData("before-restore", "unconfirmed")]
    [InlineData("after-restore", "restored")]
    [InlineData("poll", "moved")]
    public async Task Crash_around_remote_writes_never_causes_replay(string crash, string outcome)
    {
        provider.Crash = crash;
        if (crash.Contains("restore")) provider.Failure = "808";
        await StartAsync();
        await Assert.ThrowsAsync<WorkerCrash>(() => RunAsync());
        await RunAsync();
        await RunAsync();
        await AssertOutcomes(outcome);
        Assert.Equal(provider.Writes.Count, provider.Writes.Distinct().Count());
    }

    [Fact]
    public async Task Switching_off_writes_after_deletion_requires_manual_recovery()
    {
        provider.Crash = "after-delete";
        await StartAsync(bulk: true);
        await Assert.ThrowsAsync<WorkerCrash>(() => RunAsync());
        Config[DeviceProviderWrites.SettingName] = "false";
        await RunAsync();
        await AssertOutcomes("unconfirmed", "skipped");
        Assert.Equal(["delete"], provider.Writes);
    }

    [Fact]
    public async Task Stale_move_after_crash_is_requeued_and_concurrent_workers_share_the_journal()
    {
        var before = await UnfinishedAsync();
        provider.Crash = "after-delete";
        await StartAsync();
        var id = Operation;
        await Assert.ThrowsAsync<WorkerCrash>(() => RunAsync());
        await RecoverAsync();
        Assert.Equal(id, Operation);
        Assert.Equal(before + 1, await UnfinishedAsync());
        await MarkStaleAsync(id);
        await RecoverAsync();
        await RecoverAsync();
        Assert.Equal([id, id, id], queue);
        await Task.WhenAll(queue.Select(job => RunAsync(job)));
        Assert.Equal(["delete", "add", "profile"], provider.Writes);
        Assert.Equal(before, await UnfinishedAsync());
        await MarkStaleAsync(id);
        await RecoverAsync();
        Assert.Equal(3, queue.Count);
        Assert.Equal("completed", (await DetailAsync(id)).GetProperty("operation").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Recovery_respects_a_throttled_move_with_other_pending_rows()
    {
        provider.Unsent["delete"] = 1;
        await StartAsync(bulk: true);
        var id = Operation;
        var next = await AdvanceAsync();
        await MarkStaleAsync(id);
        await RecoverAsync();
        Assert.Equal(id, Operation);
        await clock.DelayAsync(next!.Value - clock.Now, Token);
        await RecoverAsync();
        Assert.Equal([id, id], queue);
        queue.Clear();
        queue.Add(id);
        await RunAsync();
        await AssertOutcomes("moved", "moved");
    }

    [Fact]
    public async Task Recovery_uses_the_upload_leader_deadline_and_does_not_duplicate_a_poll()
    {
        provider.Failure = "throttled";
        var id = await UploadAsync();
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == user.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        await clock.DelayAsync(TimeSpan.FromMinutes(3), Token);
        var next = await AdvanceAsync();
        Assert.Equal(clock.Now.AddSeconds(200), next);
        await MarkStaleAsync(id);
        await RecoverAsync();
        Assert.Equal(id, Operation);
        await clock.DelayAsync(next!.Value - clock.Now, Token);
        await RecoverAsync();
        Assert.Equal([id, id], queue);
        await Task.WhenAll(queue.Select(job => RunAsync(job)));
        Assert.Equal(2, provider.Polls);
        Assert.Equal("failed", await host.UseDatabaseAsync(db => db.AutopilotBatches
            .Where(b => b.Id == id).Select(b => b.Status).SingleAsync(Token)));
    }

    private Task<(int Running, int Unknown)> SwitchCountsAsync() =>
        host.UseDatabaseAsync(db => DeviceOperationReader.CountForSwitchAsync(db, Token));

    [Fact]
    public async Task In_flight_upload_blocks_switch_until_the_manual_outcome_is_recorded()
    {
        await factory!.DisposeAsync();
        SetUpHost(false);
        var before = await SwitchCountsAsync();
        (int Running, int Unknown) during = default;
        provider.DuringUpload = async () => during = await SwitchCountsAsync();
        await UploadAsync();
        Assert.Equal((before.Running + 1, before.Unknown), during);
        Assert.Equal((before.Running, before.Unknown + 1), await SwitchCountsAsync());
    }

    [Theory]
    [InlineData("APP_CHANGED")]
    [InlineData("CREDENTIAL_STORE_UNREADABLE")]
    public async Task Credential_failures_before_registration_retry_from_inventory(string code)
    {
        provider.Unsent["add"] = 1;
        provider.SecretFailure = code;
        await StartAsync();
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal(["delete", "add", "add", "profile"], provider.Writes);
        var saved = await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == Operation)
            .Select(d => d.GraphImportId).SingleAsync(Token));
        Assert.Equal(1, MoveState.Read(saved!).WriteAttempts["removed"]);
    }

    [Fact]
    public async Task An_unreadable_store_during_inventory_schedules_a_later_read()
    {
        await StartAsync();
        provider.Failure = "inventory-secret";
        var next = await AdvanceAsync();
        Assert.True(next > clock.Now);
        Assert.Empty(provider.Writes);
        provider.Failure = "";
        await RunAsync();
        await AssertOutcomes("moved");
    }

    [Fact]
    public async Task An_unreadable_store_never_ends_a_move_after_the_removal()
    {
        await StartAsync();
        provider.BeforeInventory = _ =>
        {
            if (provider.Writes.Contains("delete")) provider.Failure = "inventory-secret";
            return Task.CompletedTask;
        };
        for (var i = 0; i < DeviceOperations.Limit + 5; i++)
        {
            var next = Assert.NotNull(await AdvanceAsync());
            if (next > clock.Now) await clock.DelayAsync(next - clock.Now, Token);
        }
        Assert.Equal(["delete"], provider.Writes);
        provider.BeforeInventory = null;
        provider.Failure = "";
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal(["delete", "add", "profile"], provider.Writes);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("profile")]
    public async Task An_unreadable_store_while_polling_costs_no_attempt(string write)
    {
        await StartAsync();
        provider.PollSecretAfter = write;
        for (var i = 0; i < DeviceOperations.Limit + 10; i++)
        {
            var next = Assert.NotNull(await AdvanceAsync());
            if (next > clock.Now) await clock.DelayAsync(next - clock.Now, Token);
        }
        Assert.Equal(write, provider.Writes.Last());
        provider.PollSecretAfter = null;
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal(["delete", "add", "profile"], provider.Writes);
    }

    [Fact]
    public async Task An_unreadable_store_while_polling_an_upload_costs_no_attempt()
    {
        provider.PollSecretAfter = "";
        var id = await UploadAsync();
        for (var i = 0; i < DeviceOperations.Limit + 10; i++)
        {
            var next = Assert.NotNull(await AdvanceAsync());
            if (next > clock.Now) await clock.DelayAsync(next - clock.Now, Token);
        }
        Assert.Equal(0, provider.Polls);
        Assert.All(await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == id)
            .Select(d => d.PollCount).ToListAsync(Token)), count => Assert.Equal(0, count));
        provider.PollSecretAfter = null;
        await RunAsync(id);
        Assert.Equal(1, provider.Polls);
    }

    [Fact]
    public async Task Maintenance_counts_across_customers_even_when_paused_and_excludes_manual_and_legacy_imports()
    {
        var before = await UnfinishedAsync();
        await StartAsync();
        var move = Operation;
        await MarkStaleAsync(move);
        user = await host.AddCustomerAsync();
        provider.Customer = user.Customer.PartnerCenterId;
        client = As(user.Client);
        var upload = await UploadAsync();
        await MarkStaleAsync(upload);
        Assert.Equal(before + 2, await UnfinishedAsync());
        await factory!.DisposeAsync();
        SetUpHost(false);
        var beforeManual = await SwitchCountsAsync();
        var manual = await UploadAsync();
        await MarkStaleAsync(manual);
        await host.UseDatabaseAsync(async db =>
        {
            var actor = await db.Users.SingleAsync(u => u.CustomerId == user.Customer.Id, Token);
            db.AutopilotBatches.Add(new() { Id = Guid.NewGuid(), CustomerId = user.Customer.Id, UploadedBy = actor.Id,
                StoragePath = "uploads/legacy", Status = "importing", UpdatedAt = clock.Now.AddHours(-1) });
            return await db.SaveChangesAsync(Token);
        });
        Assert.Equal(before + 2, await UnfinishedAsync());
        Assert.Equal((beforeManual.Running, beforeManual.Unknown + 2), await SwitchCountsAsync());
        queue.Clear();
        await clock.DelayAsync(TimeSpan.FromMinutes(3), Token);
        await RecoverAsync();
        Assert.Empty(queue);
        await factory!.DisposeAsync();
        SetUpHost(true);
        await RecoverAsync();
        Assert.Equal(2, queue.Count);
        Assert.Contains(move, queue);
        Assert.Contains(upload, queue);
        await host.UseDatabaseAsync(db => db.AutopilotBatches.Where(b => b.Id == move || b.Id == upload)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.UpdatedAt, clock.Now), Token));
    }

    [Fact]
    public async Task Roles_customer_isolation_and_background_jobs_gate_both_route_families()
    {
        var viewer = await host.AddCustomerAsync("Customer.Viewer");
        var partner = As(await host.AddPartnerAsync());
        var admin = Root.Replace("/v1/", "/v1/admin/");
        var other = Root.Replace(user.Customer.Id.ToString(), viewer.Customer.Id.ToString());
        foreach (var path in new[] { other, admin })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await As(viewer.Client).PostAsJsonAsync(path + "/moves", Selection(), Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await As(viewer.Client).GetAsync(path + "/operations", Token)).StatusCode);
        }
        var caps = await partner.GetFromJsonAsync<JsonElement>(admin + "/capabilities", Token);
        Assert.True(caps.GetProperty("canMoveDevicesBetweenGroups").GetBoolean());
        Assert.False(caps.GetProperty("canRenameDeviceGroup").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, (await partner.PostAsJsonAsync(admin + "/moves", Selection(), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await partner.GetAsync($"{admin.Replace(user.Customer.Id.ToString(), viewer.Customer.Id.ToString())}/operations/{Operation}", Token)).StatusCode);
        await factory!.DisposeAsync();
        SetUpHost(false);
        foreach (var (http, path) in new[] { (client, Root), (As(partner), admin) })
        {
            var response = await http.PostAsync(path + "/moves", new StringContent("{"), Token);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("DEVICE_CHANGES_DISABLED", await response.Content.ReadAsStringAsync(Token));
            Assert.False((await http.GetFromJsonAsync<JsonElement>(path + "/capabilities", Token)).GetProperty("canMoveDevicesBetweenGroups").GetBoolean());
        }
    }

    [Theory]
    [InlineData("failed", false)]
    [InlineData("pending", false)]
    [InlineData("submitted", true)]
    [InlineData("later_rejected", true)]
    [InlineData("success", true)]
    public async Task Only_submitted_or_successful_uploads_supply_registration_data(string status, bool usable)
    {
        await host.UseDatabaseAsync(async db =>
        {
            var id = Guid.NewGuid();
            var actor = await db.Users.SingleAsync(u => u.CustomerId == user.Customer.Id, Token);
            db.AutopilotBatches.Add(new() { Id = id, CustomerId = user.Customer.Id, UploadedBy = actor.Id, StoragePath = "uploads/example", Status = "importing" });
            db.AutopilotDevices.Add(new() { Id = Guid.NewGuid(), BatchId = id, Serial = "Serial1", Manufacturer = "OEM", Model = "Model", ImportStatus = status == "later_rejected" ? "submitted" : status, HardwareHash = "private-hash", WindowsProductId = "private-key" });
            return await db.SaveChangesAsync(Token);
        });
        var response = await client.PostAsJsonAsync(Root + "/moves", Selection(false), Token);
        Assert.Equal(usable ? HttpStatusCode.Accepted : HttpStatusCode.Conflict, response.StatusCode);
        if (!usable) return;
        if (status == "later_rejected")
        {
            await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.ImportStatus == "submitted" &&
                db.AutopilotBatches.Any(b => b.Id == d.BatchId && b.CustomerId == user.Customer.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.ImportStatus, "failed"), Token));
            await RunAsync();
            Assert.Empty(provider.Writes);
            await AssertOutcomes("failed");
            return;
        }
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal("private-hash", provider.LastRegistration!.HardwareHash);
        Assert.Null(provider.LastRegistration.ProductKey);
    }

    private async Task<Guid> UploadAsync()
    {
        provider.IsUpload = true;
        provider.ExistingTarget = false;
        var response = await client.PostAsJsonAsync(Root + "/device-groups", new
        {
            deviceGroupId = "B",
            devices = new[] { new { serialNumber = "One", manufacturer = "OEM", model = "Model" }, new { serialNumber = "Two", manufacturer = "OEM", model = "Model" } }
        }, Token);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Token));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("operationId").GetGuid();
    }

    [Theory]
    [InlineData("mixed", 1)]
    [InlineData("processing", 40)]
    [InlineData("throttled", 2)]
    public async Task Upload_results_are_per_device_bounded_and_private(string failure, int polls)
    {
        provider.Failure = failure;
        var id = await UploadAsync();
        Assert.Equal(Operation, id);
        await RunAsync();
        await RunAsync();
        Assert.Equal(polls, provider.Polls);
        Assert.InRange(clock.Delays[0].TotalSeconds, 120, 180);
        if (failure == "throttled") Assert.Contains(TimeSpan.FromSeconds(200), clock.Delays);
        var detail = await DetailAsync();
        Assert.Equal("failed", detail.GetProperty("operation").GetProperty("status").GetString());
        var rows = await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == id).OrderBy(d => d.Serial).ToArrayAsync(Token));
        Assert.All(rows, r => Assert.Equal(polls, r.PollCount));
        if (failure == "processing")
            Assert.All(rows, r => Assert.Contains("unknown", r.UserErrorReason));
        else
        {
            Assert.Equal("success", rows[0].ImportStatus);
            Assert.Equal("failed", rows[1].ImportStatus);
            Assert.Contains("another tenant", rows[1].UserErrorReason);
            Assert.Equal("raw-private", rows[1].ProviderErrorRaw);
        }
    }

    [Fact]
    public async Task Without_a_worker_accepted_uploads_remain_submitted()
    {
        await factory!.DisposeAsync();
        SetUpHost(false);
        var id = await UploadAsync();
        Assert.Empty(queue);
        var detail = await DetailAsync(id);
        Assert.Equal("submitted", detail.GetProperty("operation").GetProperty("status").GetString());
        Assert.All(detail.GetProperty("results").EnumerateArray(), r => Assert.Equal("submitted", r.GetProperty("status").GetString()));
    }

    [Fact]
    public void Missing_ambiguous_and_conflicting_results_are_unknown()
    {
        AutopilotDevice[] rows = [new() { Serial = "duplicate" }, new() { Serial = "duplicate" }, new() { Serial = "missing" },
            new() { Serial = "twice" }, new() { Serial = "mismatch", WindowsProductId = "key" }, new() { HardwareHash = "private-hash" },
            new() { Serial = "cross" }, new() { Serial = "different", WindowsProductId = "cross-key" }];
        DeviceOperationJob.ApplyResults(rows, new("finished", [
            new("id", "duplicate", null, "finished", null, ""), new("d1", "twice", null, "finished", null, ""),
            new("d2", "twice", null, "finished", null, ""), new("d3", "mismatch", "other", "finished", null, ""),
            new("d4", "cross", "cross-key", "finished", null, "")
        ], null), DateTimeOffset.UtcNow);
        Assert.All(rows, r => Assert.Equal(DeviceOperations.Unknown, r.UserErrorReason));
    }

    [Fact]
    public void A_mixed_answer_reports_each_device_and_ignores_devices_that_are_not_ours()
    {
        AutopilotDevice[] rows = [new() { Serial = "accepted" }, new() { Serial = "refused" }, new() { Serial = "code" },
            new() { Serial = "silent" }, new() { Serial = "repeated" }];
        var repeated = new PartnerCenterJobDevice("r", "repeated", null, "finished", null, "");
        DeviceOperationJob.ApplyResults(rows, new("finished_with_errors", [
            new("a", "accepted", null, "finished", null, ""),
            new("b", "refused", null, "finished_with_errors", "808", "raw-private"),
            new("c", "code", null, "finished_with_errors", "private-code", "raw-private"),
            new("x", "foreign", null, "finished", null, ""), repeated, repeated
        ], null), DateTimeOffset.UtcNow);
        Assert.Equal(["success", "failed", "failed", "failed", "failed"], rows.Select(r => r.ImportStatus));
        Assert.Null(rows[0].UserErrorReason);
        Assert.Contains("another tenant", rows[1].UserErrorReason);
        Assert.Contains("refused this device", rows[2].UserErrorReason);
        Assert.DoesNotContain("private", rows[2].UserErrorReason);
        Assert.Equal(DeviceOperations.Unknown, rows[3].UserErrorReason);
        Assert.Equal(DeviceOperations.Unknown, rows[4].UserErrorReason);
    }

    private sealed class NoBackgroundJobs : Hangfire.IBackgroundJobClient
    {
        public string Create(Hangfire.Common.Job job, Hangfire.States.IState state) => throw new InvalidOperationException();
        public bool ChangeState(string jobId, Hangfire.States.IState state, string expectedState) => throw new InvalidOperationException();
    }

    private sealed class TestClock : DeviceOperationClock
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public List<TimeSpan> Delays { get; } = [];
        public override DateTimeOffset Now => now;
        public override Task DelayAsync(TimeSpan delay, CancellationToken token)
        {
            Delays.Add(delay);
            now += delay;
            return Task.CompletedTask;
        }
    }

    private sealed class TestStorage : IObjectStorageService
    {
        public byte[]? Bytes;
        public bool Corrupt;
        public async Task UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            using var stream = new MemoryStream();
            await content.CopyToAsync(stream, cancellationToken);
            Bytes = stream.ToArray();
        }
        public Task<Stream> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(Corrupt ? [] : Bytes!));
    }
}

public sealed class WorkerCrash : Exception;

public class MoveProvider : DispatchProxy
{
    public string Customer = "";
    public string Failure = "";
    public string Crash = "";
    public bool IsUpload;
    public bool ExistingTarget;
    public bool UploadToExisting;
    public List<(string Group, bool Create)> Registrations { get; } = [];
    public Func<string, PartnerCenterWriteResult?>? WriteAnswer;
    public Action? BeforePoll;
    public Func<string, int?>? BatchCount;

    public void AddSourceDevice(string id, string group)
    {
        Devices.Add(id, Device(id, "Serial" + id, "profile"));
        groups.Add(id, group);
    }

    public void RemoveFromInventory(string id)
    {
        Devices.Remove(id);
        groups.Remove(id);
    }

    public CancellationToken DeleteToken;
    public string? PollSecretAfter;
    public Func<string, Task> BeforeDelete = null!;
    public Func<int, Task>? BeforeInventory;
    public int Polls;
    public int InventoryReads;
    public bool TokenFailure;
    public string? SecretFailure;
    public Func<Task>? DuringUpload;
    public Dictionary<string, int> Unsent { get; } = [];
    public List<string> Writes { get; } = [];
    public Dictionary<string, PartnerCenterBatchDeviceResult> Devices { get; } = new()
    {
        ["1"] = Device("1", "Serial1", "profile"),
        ["2"] = Device("2", "Serial2", "profile"),
        ["3"] = Device("3", "Serial3", "profile")
    };
    public PartnerCenterDeviceRegistrationRequest? LastRegistration;
    private readonly Dictionary<string, string> groups = new() { ["1"] = "A", ["2"] = "A", ["3"] = "A" };
    private string? serial;
    private string? newId;
    private string? code;
    private bool inventoryFailed;
    private int hiddenUntil;
    private static PartnerCenterBatchDeviceResult Device(string id, string serial, string? profile) =>
        new() { Id = id, SerialNumber = serial, OemManufacturerName = "OEM", ModelName = "Model", ProfileReadable = true, ProfileId = profile };

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Assert.Equal(Customer, args![0]);
        if (targetMethod!.Name is nameof(IPartnerCenterAdapter.CreateDeviceBatchAsync) or nameof(IPartnerCenterAdapter.UploadDevicesToExistingBatchAsync))
        {
            var create = targetMethod.Name == nameof(IPartnerCenterAdapter.CreateDeviceBatchAsync);
            Registrations.Add(((string)args[1]!, create));
            if (!create) UploadToExisting = true;
        }
        if (targetMethod.Name == nameof(IPartnerCenterAdapter.DeleteDeviceAsync))
            DeleteToken = (CancellationToken)args[^1]!;
        return targetMethod!.Name switch
        {
            nameof(IPartnerCenterAdapter.GetDeviceBatchesAsync) => Inventory(),
            nameof(IPartnerCenterAdapter.GetBatchDevicesAsync) => Task.FromResult<IReadOnlyCollection<PartnerCenterBatchDeviceResult>>(
                Devices.Values.Where(d => groups[d.Id] == (string)args[1]! && !(d.Id == newId && InventoryReads <= hiddenUntil)).ToList()),
            nameof(IPartnerCenterAdapter.DeleteDeviceAsync) => DeleteAsync((string)args[2]!),
            nameof(IPartnerCenterAdapter.CreateDeviceBatchAsync) or nameof(IPartnerCenterAdapter.UploadDevicesToExistingBatchAsync) =>
                AddAsync((string)args[1]!, (IReadOnlyList<PartnerCenterDeviceRegistrationRequest>)args[2]!),
            nameof(IPartnerCenterAdapter.AssignDeviceProfileAsync) => Task.FromResult(Profile((string)args[1]!, (string)args[2]!)),
            nameof(IPartnerCenterAdapter.GetBatchJobStatusAsync) => Task.FromResult(Poll((string)args[1]!)),
            _ => throw new InvalidOperationException(targetMethod.Name)
        };
    }

    private async Task<IReadOnlyCollection<PartnerCenterDeviceBatchResult>> Inventory()
    {
        InventoryReads++;
        if (BeforeInventory != null) await BeforeInventory(InventoryReads);
        if (Failure == "inventory-token") throw new PartnerCenterAuthorizationException("private", null, HttpStatusCode.Unauthorized);
        if (Failure == "inventory-secret") throw new Platform.Core.Services.ClientSecretException("private", "private");
        if (Failure == "inventory-limit") throw new PartnerCenterApiException("private", null, HttpStatusCode.TooManyRequests, "245");
        if (Failure == "inventory-limit-unnamed") throw new PartnerCenterApiException("private", null, HttpStatusCode.TooManyRequests);
        if (Writes.Count > 0 && (Failure == "broken-inventory" || Failure == "one-broken-inventory" && !inventoryFailed))
        {
            inventoryFailed = true;
            throw new PartnerCenterApiException("Unreadable snapshot.", "raw-private");
        }
        return groups.Values.Concat(ExistingTarget ? ["B"] : Array.Empty<string>()).Distinct()
            .Select(g => new PartnerCenterDeviceBatchResult { Id = g, DevicesCount = BatchCount?.Invoke(g) }).ToList();
    }

    private PartnerCenterWriteResult? Attempt(string action)
    {
        Writes.Add(action);
        if (WriteAnswer?.Invoke(action) is { } answer) return answer;
        if (Unsent.GetValueOrDefault(action) == 0) return null;
        Unsent[action]--;
        if (SecretFailure != null) throw new Platform.Core.Services.ClientSecretException(SecretFailure, "Sign-in failed.");
        if (TokenFailure) throw new PartnerCenterAuthorizationException("Sign-in failed.", null, HttpStatusCode.BadGateway) { RetryAfter = "245" };
        return new() { StatusCode = HttpStatusCode.TooManyRequests, RetryAfter = "245", Body = "raw-private" };
    }

    private void FailAt(string point)
    {
        if (Crash != point) return;
        Crash = "";
        throw new WorkerCrash();
    }

    private async Task<PartnerCenterWriteResult> DeleteAsync(string id)
    {
        await BeforeDelete(id);
        FailAt("before-delete");
        if (Attempt("delete") is { } unsent) return unsent;
        if (Failure == "delete-408" && id == "1") return new() { StatusCode = HttpStatusCode.RequestTimeout };
        if (Failure == "delete-limit" && id == "3") return new() { StatusCode = HttpStatusCode.TooManyRequests, RetryAfter = "245" };
        if (Failure == "delete-refused") return Refused();
        if (Failure == "delete-timeout") throw new TaskCanceledException();
        serial = Devices[id].SerialNumber;
        RemoveFromInventory(id);
        FailAt("after-delete");
        if (Failure == "delete-timeout-applied" && id == "1") throw new TaskCanceledException();
        if (Failure == "delete-throttle-applied") return new() { StatusCode = HttpStatusCode.TooManyRequests, RetryAfter = "245" };
        return new() { StatusCode = HttpStatusCode.NoContent };
    }

    private PartnerCenterWriteResult Accepted() => new()
    {
        StatusCode = HttpStatusCode.Accepted, RetryAfter = "120",
        Location = Failure == "wrong-location" ? "/customers/other/batchJobStatus/x" : $"/customers/{Customer}/batchJobStatus/job"
    };

    private static PartnerCenterWriteResult Refused() => new() { StatusCode = HttpStatusCode.BadRequest, Body = "raw-private" };

    private async Task<PartnerCenterWriteResult> AddAsync(string group, IReadOnlyList<PartnerCenterDeviceRegistrationRequest> requests)
    {
        if (IsUpload)
        {
            if (DuringUpload != null) await DuringUpload();
            return Accepted();
        }
        LastRegistration = Assert.Single(requests);
        var action = group == "A" ? "restore" : "add";
        FailAt("before-" + action);
        if (Attempt(action) is { } unsent) return unsent;
        if (Failure.StartsWith("add-limit") && Writes.Count(w => w == "add") == 1)
        {
            if (Failure == "add-limit-applied")
            {
                newId = "new-" + serial;
                Devices.Add(newId, Device(newId, serial!, null));
                groups.Add(newId, group);
                hiddenUntil = InventoryReads + 3;
            }
            return new() { StatusCode = HttpStatusCode.TooManyRequests, RetryAfter = "1" };
        }
        if (Failure == "add-408") return new() { StatusCode = HttpStatusCode.RequestTimeout };
        if (Failure == "add-timeout") throw new HttpRequestException();
        if (Failure == "add-server-error") return new() { StatusCode = HttpStatusCode.ServiceUnavailable };
        if (Failure == "restore-refused" && action == "restore" || Failure == "add-refused" && action == "add" && serial == "Serial1") return Refused();
        if (action == "add" && serial == "Serial1" && Failure is "808" or "812" or "restore-refused")
        {
            code = Failure == "812" ? "812" : "808";
            return Accepted();
        }
        code = null;
        newId = "new-" + serial;
        Devices.Add(newId, Device(newId, serial!, null));
        groups.Add(newId, group);
        FailAt("after-" + action);
        return Accepted();
    }

    private PartnerCenterWriteResult Profile(string id, string profile)
    {
        Assert.Equal(newId, id);
        FailAt("before-profile");
        if (Attempt("profile") is { } unsent) return unsent;
        if (Failure == "profile-refused") return Refused();
        if (Failure != "profile-missing") Devices[id] = Device(id, serial!, profile);
        FailAt("after-profile");
        return Accepted();
    }

    private PartnerCenterJobResult Poll(string path)
    {
        Assert.Equal($"/customers/{Customer}/batchJobStatus/job", path);
        if (PollSecretAfter != null && (PollSecretAfter == "" || Writes.LastOrDefault() == PollSecretAfter))
            throw new Platform.Core.Services.ClientSecretException("private", "private");
        Polls++;
        BeforePoll?.Invoke();
        FailAt("poll");
        if (Failure == "processing") return new("processing", [], "60");
        if (Failure == "broken-status") throw new PartnerCenterApiException("Unreadable.", "raw-private");
        if (Failure == "throttled" && Polls == 1) throw new PartnerCenterApiException("Throttle.", "raw-private", HttpStatusCode.TooManyRequests, "200");
        if (IsUpload) return new("finished", [
            new("b", "Two", null, "finished_with_errors", "808", "raw-private"), new("a", "One", null, "finished", null, "")
        ], null);
        return new("finished", [new(newId, Failure == "wrong-status" ? "wrong" : serial, null,
            code == null ? "finished" : "finished_with_errors", code, "raw-private")], null);
    }
}

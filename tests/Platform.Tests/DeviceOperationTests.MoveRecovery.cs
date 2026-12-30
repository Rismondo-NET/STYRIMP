using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed partial class DeviceOperationTests
{
    [Theory]
    [InlineData(false, "success", "moved")]
    [InlineData(false, "refused", "restore_failed")]
    [InlineData(false, "timeout", "unconfirmed")]
    [InlineData(false, "throttle", "unconfirmed")]
    [InlineData(false, "restart", "moved")]
    [InlineData(true, "success", "restored")]
    [InlineData(true, "refused", "restore_failed")]
    [InlineData(true, "timeout", "unconfirmed")]
    [InlineData(true, "restart", "restored")]
    [InlineData(true, "throttle", "unconfirmed")]
    [InlineData(false, "before", "unconfirmed")]
    [InlineData(true, "before", "unconfirmed")]
    public async Task Legacy_move_without_a_group_gets_one_journaled_create(bool restoring, string scenario, string outcome)
    {
        await StartAsync();
        if (restoring) provider.Failure = "add-refused";
        await AdvanceToAsync(restoring ? "restoring" : "removed");
        await MarkLegacyCreateAsync(create: !restoring);
        provider.RemoveFromInventory("2");
        provider.RemoveFromInventory("3");
        provider.ExistingTarget = false;
        provider.WriteAnswer = _ => scenario switch
        {
            "refused" => Refusal(403),
            "timeout" => throw new TaskCanceledException(),
            "throttle" => Refusal(429),
            _ => null
        };
        if (scenario is "restart" or "before")
        {
            var when = scenario == "before" ? "before" : "after";
            provider.Crash = when + (restoring ? "-restore" : "-add");
            await Assert.ThrowsAsync<WorkerCrash>(() => AdvanceAsync());
            var journal = await host.UseDatabaseAsync(db => db.AutopilotDevices.AsNoTracking().Where(d => d.BatchId == Operation)
                .Select(d => d.GraphImportId).SingleAsync(Token));
            var state = MoveState.Read(journal!);
            Assert.Equal("registration_sent", state.Step);
            Assert.True(state.RecoveryCreate);
            Assert.Equal(1, state.WriteAttempts[restoring ? "restoring" : "removed"]);
        }
        await RunAsync();
        await RunAsync();
        await AssertOutcomes(outcome);
        Assert.Equal((restoring ? "A" : "B", true), Assert.Single(provider.Registrations, r => r.Create));
        Assert.Equal(restoring ? 2 : 1, provider.Registrations.Count);
        Assert.Equal(scenario == "before" ? 0 : 1, provider.Writes.Count(w => w == (restoring ? "restore" : "add")));
        if (outcome is "moved" or "restored")
            Assert.Equal("profile", provider.Devices["new-Serial1"].ProfileId);
        else
            await AssertGuidanceAsync();
    }

    [Fact]
    public async Task A_failed_sign_in_before_a_legacy_create_does_not_spend_its_dispatch()
    {
        await StartAsync();
        await AdvanceToAsync("removed");
        await MarkLegacyCreateAsync();
        provider.RemoveFromInventory("2");
        provider.RemoveFromInventory("3");
        provider.ExistingTarget = false;
        provider.TokenFailure = true;
        provider.Unsent["add"] = 1;
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal(["delete", "add", "add", "profile"], provider.Writes);
        Assert.Contains(TimeSpan.FromSeconds(245), clock.Delays);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_pending_device_never_triggers_a_registration(bool appliedThrottle)
    {
        var counts = await SwitchCountsAsync();
        await StartAsync();
        if (appliedThrottle)
        {
            provider.Failure = "delete-throttle-applied";
            Assert.Equal(clock.Now.AddSeconds(245), await AdvanceAsync());
            Assert.False(provider.Devices.ContainsKey("1"));
        }
        else provider.RemoveFromInventory("1");
        // Even a concurrent group conflict must not obscure the missing registration.
        provider.ExistingTarget = false;
        await RunAsync();
        await AssertOutcomes("failed");
        await AssertGuidanceAsync();
        Assert.Contains("not registered in any Device Group", (await DetailAsync()).GetProperty("results")[0].GetProperty("message").GetString());
        Assert.Equal((counts.Running, counts.Unknown + 1), await SwitchCountsAsync());
        Assert.Empty(provider.Registrations);
        Assert.Equal(appliedThrottle ? 1 : 0, provider.Writes.Count);
    }

    [Theory]
    [InlineData("A", 2, "moved")] // The first removal has caught up; only the second lags.
    [InlineData("A", 3, "moved")]
    [InlineData("A", 4, "unconfirmed")]
    [InlineData("A", 1, "unconfirmed")]
    [InlineData("B", 1, "unconfirmed")]
    public async Task Source_summary_lag_is_bounded_by_our_absent_device_ids(string group, int count, string outcome)
    {
        await StartAsync(bulk: true);
        await AdvanceAsync();
        provider.BatchCount = g => g == group ? count : null;
        await RunAsync();
        if (outcome == "moved")
        {
            await AssertOutcomes("moved", "moved");
            Assert.Equal([("B", false), ("B", false)], provider.Registrations);
        }
        else
        {
            await AssertOutcomes("unconfirmed", "skipped");
            Assert.Equal(["delete"], provider.Writes);
        }
    }

    [Fact]
    public async Task A_lagging_summary_cannot_supply_a_missing_survivor()
    {
        await StartAsync(bulk: true);
        await AdvanceToAsync("moved");
        provider.RemoveFromInventory("3");
        provider.BatchCount = group => group == "A" ? 2 : null;
        await RunAsync();
        await AssertOutcomes("moved", "failed");
        Assert.Single(provider.Writes, "delete");
        Assert.True(provider.Devices.ContainsKey("2"));
        Assert.Contains("at least one", (await DetailAsync()).GetProperty("results")[1].GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delete_retry_returning_404_finishes_from_one_more_read(bool missing)
    {
        await StartAsync();
        provider.Unsent["delete"] = 1;
        var due = await AdvanceAsync();
        await clock.DelayAsync(due!.Value - clock.Now, Token);
        provider.WriteAnswer = action =>
        {
            Assert.Equal("delete", action);
            if (missing) provider.RemoveFromInventory("1");
            return Refusal(404);
        };
        await AdvanceAsync();
        var reads = provider.InventoryReads;
        Assert.Equal("removing", (await DetailAsync()).GetProperty("results")[0].GetProperty("status").GetString());
        await RunAsync();
        await RunAsync();
        await AssertOutcomes("failed");
        Assert.Equal(reads + 1, provider.InventoryReads);
        Assert.Equal(["delete", "delete"], provider.Writes);
        Assert.Empty(provider.Registrations);
        var message = (await DetailAsync()).GetProperty("results")[0].GetProperty("message").GetString();
        if (missing)
        {
            await AssertGuidanceAsync();
            Assert.Contains("not registered in any Device Group", message);
        }
        else Assert.Contains("Check the source group", message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pending_attempt_in_an_old_journal_may_have_removed_the_device(bool inventoryUnavailable)
    {
        await StartAsync();
        provider.Failure = "delete-throttle-applied";
        await AdvanceAsync();
        await MarkLegacyCreateAsync(create: false);
        var saved = await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == Operation)
            .Select(d => d.GraphImportId).SingleAsync(Token));
        Assert.DoesNotContain("DeleteThrottled", saved);
        Assert.DoesNotContain("ExistingGroupsOnly", saved);
        Assert.DoesNotContain("RecoveryCreate", saved);
        Assert.DoesNotContain("RemovalNotFound", saved);
        Assert.Equal(1, MoveState.Read(saved!).WriteAttempts["pending"]);
        provider.Failure = inventoryUnavailable ? "broken-inventory" : "";
        provider.BatchCount = group => group == "A" ? 3 : null;
        await RunAsync();
        await AssertOutcomes(inventoryUnavailable ? "unconfirmed" : "failed");
        await AssertGuidanceAsync();
        var message = (await DetailAsync()).GetProperty("results")[0].GetProperty("message").GetString();
        Assert.DoesNotContain("No removal was sent", message);
        if (!inventoryUnavailable) Assert.Contains("not registered in any Device Group", message);
        Assert.Equal(["delete"], provider.Writes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bad-prefix")]
    [InlineData("pc-move-v1:{broken")]
    [InlineData("pc-move-v1:{}")]
    public async Task An_unreadable_active_move_blocks_separate_removal_with_guidance(string? journal)
    {
        provider.AddSourceDevice("4", "C");
        await StartAsync();
        await host.UseDatabaseAsync(db => db.AutopilotDevices.Where(d => d.BatchId == Operation)
            .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.GraphImportId, journal), Token));
        var reads = provider.InventoryReads;
        var response = await RemoveFromGroupAsync("C", "4");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("error");
        Assert.Equal("MOVE_RUNNING", error.GetProperty("code").GetString());
        Assert.Contains("Operations", error.GetProperty("message").GetString());
        Assert.Equal(reads, provider.InventoryReads);
        Assert.Empty(provider.Writes);
    }

    private async Task<HttpResponseMessage> RemoveFromGroupAsync(string group, string id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{Root}/device-groups/{group}/devices")
        {
            Content = JsonContent.Create(new { deviceIds = new[] { id } })
        };
        return await client.SendAsync(request, Token);
    }

    [Fact]
    public async Task A_separate_removal_is_blocked_only_for_groups_in_the_active_move()
    {
        provider.AddSourceDevice("4", "C");
        provider.AddSourceDevice("5", "B");
        await StartAsync();
        foreach (var group in new[] { "a", "B" })
        {
            var response = await RemoveFromGroupAsync(group, group == "a" ? "2" : "5");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var error = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("error");
            Assert.Equal("MOVE_RUNNING", error.GetProperty("code").GetString());
            Assert.Contains("Wait for it to finish", error.GetProperty("message").GetString());
        }
        Assert.Empty(provider.Writes);
        var before = provider.BeforeDelete;
        provider.BeforeDelete = _ => Task.CompletedTask;
        Assert.Equal(HttpStatusCode.OK, (await RemoveFromGroupAsync("C", "4")).StatusCode);
        provider.BeforeDelete = before;
        await RunAsync();
        await AssertOutcomes("moved");
        provider.BeforeDelete = _ => Task.CompletedTask;
        Assert.Equal(HttpStatusCode.OK, (await RemoveFromGroupAsync("A", "2")).StatusCode);
        Assert.False(provider.Devices.ContainsKey("2"));
        Assert.False(provider.Devices.ContainsKey("4"));
    }

    [Fact]
    public async Task A_move_cannot_start_during_a_separate_removal_in_the_same_group()
    {
        HttpResponseMessage? move = null;
        provider.BeforeDelete = async _ => move = await client.PostAsJsonAsync(Root + "/moves", Selection(), Token);
        Assert.Equal(HttpStatusCode.OK, (await RemoveFromGroupAsync("A", "3")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, move?.StatusCode);
        Assert.Empty(queue);
        Assert.False(provider.Devices.ContainsKey("3"));
        await StartAsync();
    }

    [Fact]
    public async Task A_move_starting_during_removal_preflight_blocks_dispatch()
    {
        provider.BeforeInventory = async _ =>
        {
            provider.BeforeInventory = null;
            await StartAsync();
        };
        Assert.Equal(HttpStatusCode.Conflict, (await RemoveFromGroupAsync("A", "2")).StatusCode);
        Assert.Empty(provider.Writes);
    }

    [Fact]
    public async Task A_new_registration_with_explicit_null_oobe_is_assigned_and_verified_through_the_real_adapter()
    {
        var deleted = false;
        var added = false;
        var assigned = false;
        var writes = new List<HttpMethod>();
        using var adapter = PartnerCenterAdapterTests.CreateWithHandler(request =>
        {
            static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/token", StringComparison.Ordinal))
                return Json("""{"access_token":"synthetic-token","expires_in":3600}""");
            if (request.Method == HttpMethod.Get)
            {
                if (path.EndsWith("/deviceBatches", StringComparison.Ordinal))
                    return Json("""{"items":[{"id":"A"},{"id":"B"}]}""");
                if (path.EndsWith("/A/devices", StringComparison.Ordinal))
                    return Json(deleted ? """{"items":[{"id":"2"}]}""" :
                        """{"items":[{"id":"1","serialNumber":"Serial1","modelName":"Model","oemManufacturerName":"OEM","policies":[{"key":"o_o_b_e","value":"profile"}]},{"id":"2"}]}""");
                Assert.EndsWith("/B/devices", path);
                if (!added) return Json("""{"items":[]}""");
                var value = assigned ? "\"profile\"" : "null";
                return Json($$"""
                    {"items":[{"id":"new","serialNumber":"Serial1","modelName":"Model","oemManufacturerName":"OEM","policies":[{"key":"o_o_b_e","value":{{value}}}]}]}
                    """);
            }
            writes.Add(request.Method);
            if (request.Method == HttpMethod.Delete)
            {
                Assert.EndsWith("/A/devices/1", path);
                deleted = true;
            }
            else if (request.Method == HttpMethod.Post)
            {
                Assert.True(deleted);
                Assert.EndsWith("/B/devices", path);
                added = true;
            }
            else
            {
                Assert.Equal(HttpMethod.Patch, request.Method);
                Assert.EndsWith("/DevicePolicyUpdates", path);
                using var payload = JsonDocument.Parse(request.Content!.ReadAsStream(Token));
                var device = payload.RootElement.GetProperty("Devices")[0];
                Assert.Equal("new", device.GetProperty("Id").GetString());
                Assert.Equal("profile", device.GetProperty("Policies")[0].GetProperty("Value").GetString());
                assigned = true;
            }
            return new(HttpStatusCode.NoContent);
        }, writes: "true");
        await factory!.DisposeAsync();
        SetUpHost(true, adapter);
        await StartAsync();
        await RunAsync();
        await AssertOutcomes("moved");
        Assert.Equal([HttpMethod.Delete, HttpMethod.Post, HttpMethod.Patch], writes);
        Assert.True(assigned);
    }
}

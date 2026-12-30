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
        if (scenario == "restart")
        {
            provider.Crash = restoring ? "after-restore" : "after-add";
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
        Assert.Empty(provider.Registrations);
        Assert.Equal(appliedThrottle ? 1 : 0, provider.Writes.Count);
    }

    [Theory]
    [InlineData("A", 3, "moved")]
    [InlineData("A", 4, "unconfirmed")]
    [InlineData("A", 1, "unconfirmed")]
    [InlineData("B", 1, "unconfirmed")]
    public async Task Only_our_exact_source_summary_lag_is_tolerated_after_removal(string group, int count, string outcome)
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

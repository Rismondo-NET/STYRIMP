using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Modules.Customers;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed partial class DeviceOperationTests
{
    private static PartnerCenterWriteResult Refusal(int status) =>
        new() { StatusCode = (HttpStatusCode)status, Body = "raw-private" };

    private async Task AssertRefusedAsync(DeviceMoveRequest request, string reason)
    {
        foreach (var route in new[] { "/moves/preflight", "/moves" })
        {
            var response = await client.PostAsJsonAsync(Root + route, request, Token);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var error = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("error");
            Assert.Equal("MOVE_PREFLIGHT_FAILED", error.GetProperty("code").GetString());
            Assert.Contains(reason, error.GetProperty("message").GetString());
        }
        Assert.Empty(queue);
        Assert.Empty(provider.Writes);
        Assert.Null(storage.Bytes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Unsupported_creation_must_not_risk_the_source_registration(bool create, bool last)
    {
        if (last)
        {
            provider.RemoveFromInventory("2");
            provider.RemoveFromInventory("3");
        }
        provider.ExistingTarget = !create;
        await AssertRefusedAsync(Selection() with { CreateTarget = create }, create ? "existing destination" : "at least one");
        Assert.True(provider.Devices.ContainsKey("1"));
    }

    [Fact]
    public async Task The_whole_selection_must_leave_a_device_in_every_source()
    {
        provider.AddSourceDevice("4", "C");
        provider.AddSourceDevice("5", "C");
        await AssertRefusedAsync(Selection() with { Devices = [new("1", "A"), new("4", "C"), new("5", "C")] }, "at least one");
    }

    private Task MarkLegacyCreateAsync(bool create = true) => host.UseDatabaseAsync(async db =>
    {
        var devices = await db.AutopilotDevices.Where(d => d.BatchId == Operation).ToArrayAsync(Token);
        foreach (var device in devices)
        {
            // Exercise the serialized shape an older worker actually left behind.
            const string prefix = "pc-move-v1:";
            Assert.StartsWith(prefix, device.GraphImportId);
            var journal = JsonNode.Parse(device.GraphImportId![prefix.Length..])!.AsObject();
            journal["CreateTarget"] = create;
            journal.Remove("ExistingGroupsOnly");
            journal.Remove("RecoveryCreate");
            journal.Remove("DeleteThrottled");
            journal.Remove("RemovalNotFound");
            device.GraphImportId = prefix + journal.ToJsonString();
        }
        return await db.SaveChangesAsync(Token);
    });

    [Theory]
    [InlineData("legacy")]
    [InlineData("target")]
    [InlineData("source")]
    [InlineData("retry-target")]
    [InlineData("retry-source")]
    public async Task Pending_and_throttled_deletes_recheck_both_groups(string change)
    {
        await StartAsync(bulk: true);
        var retry = change.StartsWith("retry-", StringComparison.Ordinal);
        if (retry)
        {
            provider.Unsent["delete"] = 1;
            await AdvanceAsync();
        }
        if (change == "legacy") await MarkLegacyCreateAsync();
        if (change.EndsWith("source", StringComparison.Ordinal)) provider.RemoveFromInventory("3");
        else provider.ExistingTarget = false;
        await RunAsync();
        await AssertOutcomes("failed", "skipped");
        Assert.Equal(retry ? 1 : 0, provider.Writes.Count);
        Assert.True(provider.Devices.ContainsKey("1"));
        Assert.True(provider.Devices.ContainsKey("2"));
    }

    private async Task AssertGuidanceAsync()
    {
        var message = (await DetailAsync()).GetProperty("results")[0].GetProperty("message").GetString();
        Assert.Contains("original device group was “A”", message);
        Assert.Contains("Check all groups and pending requests", message);
        Assert.Contains("only register", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_source_lost_after_deletion_requires_guidance_and_preserves_the_journal()
    {
        provider.Devices["1"] = new()
        {
            Id = "1", SerialNumber = "Serial1", HardwareHash = "private-hash",
            ProfileReadable = true, ProfileId = "profile"
        };
        provider.WriteAnswer = action => action == "add" ? Refusal(403) : null;
        var counts = await SwitchCountsAsync();
        await StartAsync();
        await AdvanceToAsync("restoring");
        provider.RemoveFromInventory("2");
        provider.RemoveFromInventory("3");
        await RunAsync();
        await AssertOutcomes("restore_failed");
        Assert.Equal((counts.Running, counts.Unknown + 1), await SwitchCountsAsync());
        Assert.Equal(["delete", "add"], provider.Writes);
        Assert.Equal([("B", false)], provider.Registrations);
        Assert.Empty(provider.Devices);
        await AssertGuidanceAsync();
        var saved = await host.UseDatabaseAsync(db => db.AutopilotDevices.AsNoTracking().SingleAsync(d => d.BatchId == Operation, Token));
        var state = MoveState.Read(saved.GraphImportId!);
        Assert.Equal(("A", "B", "profile", "private-hash"), (state.Source, state.Target, saved.ProfileId, saved.HardwareHash));
        Assert.Equal(saved.HardwareHash, provider.LastRegistration?.HardwareHash);
        Assert.True(state.Restoring);
        var journal = JsonSerializer.Deserialize<JsonElement>(storage.Bytes!).GetProperty("rows")[0];
        Assert.Equal(saved.HardwareHash, journal.GetProperty("HardwareHash").GetString());
        Assert.Equal(saved.ProfileId, journal.GetProperty("ProfileId").GetString());
        Assert.Equal("A", MoveState.Read(journal.GetProperty("GraphImportId").GetString()!).Source);

        var id = Operation;
        await MarkStaleAsync(id);
        await RecoverAsync();
        Assert.Single(queue, other => other == id);
        await RunAsync(id);
        Assert.Equal(2, provider.Writes.Count);
        Assert.Empty(provider.Devices);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(422)]
    public async Task Rejected_upload_returns_to_a_surviving_source_and_verifies_profile(int status)
    {
        provider.WriteAnswer = action => action == "add" ? Refusal(status) : null;
        await StartAsync(bulk: true);
        await RunAsync();
        await AssertOutcomes("restored", "skipped");
        Assert.Equal(["delete", "add", "restore", "profile"], provider.Writes);
        Assert.Equal([("B", false), ("A", false)], provider.Registrations);
        Assert.Equal("profile", provider.Devices["new-Serial1"].ProfileId);
        Assert.True(provider.Devices.ContainsKey("2"));
        var actual = provider.LastRegistration!;
        Assert.Equal(("Serial1", "OEM", "Model"), (actual.SerialNumber, actual.OemManufacturerName, actual.ModelName));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_removed_device_returns_safely_without_creating_a_target(bool legacy, bool targetExists)
    {
        await StartAsync();
        await AdvanceAsync();
        Assert.Equal(["delete"], provider.Writes);
        if (legacy) await MarkLegacyCreateAsync();
        provider.ExistingTarget = targetExists;
        await RunAsync();
        await AssertOutcomes("restored");
        Assert.Equal([("A", false)], provider.Registrations);
        Assert.Equal("profile", provider.Devices["new-Serial1"].ProfileId);
    }

    [Fact]
    public async Task A_legacy_registration_in_progress_is_verified_before_stopping_the_next_delete()
    {
        await StartAsync(bulk: true);
        await AdvanceToAsync("registering");
        await MarkLegacyCreateAsync();
        await RunAsync();
        await AssertOutcomes("moved", "failed");
        Assert.Equal(["delete", "add", "profile"], provider.Writes);
        Assert.Equal("profile", provider.Devices["new-Serial1"].ProfileId);
        Assert.True(provider.Devices.ContainsKey("2"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Either_group_can_become_unsafe_between_rows(bool loseDestination)
    {
        await StartAsync(bulk: true);
        await AdvanceToAsync("moved");
        if (loseDestination)
        {
            provider.RemoveFromInventory("new-Serial1");
            provider.ExistingTarget = false;
        }
        else provider.RemoveFromInventory("3");
        await RunAsync();
        await AssertOutcomes("moved", "failed");
        Assert.Equal([("B", false)], provider.Registrations);
        Assert.Single(provider.Writes, "delete");
        Assert.True(provider.Devices.ContainsKey("2"));
    }

    private static Exception ReadError(int status) => status switch
    {
        0 => new TaskCanceledException(),
        401 or 403 => new PartnerCenterAuthorizationException("Denied", "raw-private", (HttpStatusCode)status),
        _ => new PartnerCenterApiException("Unavailable", "raw-private", (HttpStatusCode)status, status == 429 ? "245" : null)
    };

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task Inventory_error_blocks_preview_and_start_before_any_write(int status)
    {
        provider.BeforeInventory = _ => throw ReadError(status);
        foreach (var route in new[] { "/moves/preflight", "/moves" })
        {
            var result = await client.PostAsJsonAsync(Root + route, Selection(), Token);
            Assert.Equal(status == 429 ? HttpStatusCode.TooManyRequests : HttpStatusCode.BadGateway, result.StatusCode);
            if (status == 429) Assert.Equal(TimeSpan.FromSeconds(245), result.Headers.RetryAfter?.Delta);
            Assert.DoesNotContain("raw-private", await result.Content.ReadAsStringAsync(Token));
        }
        Assert.Empty(queue);
        Assert.Empty(provider.Writes);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(0)]
    public async Task Persistent_status_read_error_never_competes_with_an_accepted_registration(int status)
    {
        provider.BeforePoll = () => throw ReadError(status);
        await StartAsync(bulk: true);
        await RunAsync();
        await AssertOutcomes("unconfirmed", "skipped");
        Assert.Equal(40, provider.Polls);
        Assert.Equal(["delete", "add"], provider.Writes);
        Assert.True(provider.Devices.ContainsKey("new-Serial1"));
        Assert.Null(provider.Devices["new-Serial1"].ProfileId);
        if (status == 429) Assert.Equal(39, clock.Delays.Count(d => d == TimeSpan.FromSeconds(245)));
    }

    public static IEnumerable<object[]> WriteCases()
    {
        foreach (var action in new[] { "delete", "add", "restore", "profile" })
        {
            foreach (var status in new[] { 400, 401, 403, 404, 409 })
            {
                if (action == "add") continue; // Covered with a surviving source above.
                yield return [action, status, action switch
                {
                    "delete" => "failed", "restore" => "restore_failed", _ => "unconfirmed"
                }];
            }
            foreach (var status in new[] { 0, 408, 503 })
                yield return [action, status, "unconfirmed"];
            yield return [action, 429, action == "restore" ? "restored" : "moved"];
        }
    }

    [Theory]
    [MemberData(nameof(WriteCases))]
    public async Task Only_a_throttle_retries_the_dispatched_write_in_this_matrix(string action, int status, string outcome)
    {
        var attempts = 0;
        provider.WriteAnswer = step =>
        {
            if (action == "restore" && step == "add") return Refusal(403);
            if (step != action || ++attempts > 1) return null;
            return status switch
            {
                0 => throw new TaskCanceledException(),
                429 => new() { StatusCode = HttpStatusCode.TooManyRequests, RetryAfter = "245" },
                _ => Refusal(status)
            };
        };
        await StartAsync();
        await RunAsync();
        await AssertOutcomes(outcome);
        if (action == "restore" && status != 429) await AssertGuidanceAsync();
        Assert.Equal(status == 429 ? 2 : 1, attempts);
        if (status == 429) Assert.Contains(TimeSpan.FromSeconds(245), clock.Delays);
        else
        {
            Assert.Equal(action == "delete", provider.Devices.ContainsKey("1"));
            Assert.Equal(action == "profile", provider.Devices.ContainsKey("new-Serial1"));
            if (action == "add") Assert.DoesNotContain("restore", provider.Writes);
        }
    }

    [Theory]
    [InlineData("pending", "failed")]
    [InlineData("removing", "unconfirmed")]
    [InlineData("removed", "unconfirmed")]
    [InlineData("checking_registration", "unconfirmed")]
    [InlineData("checking_profile", "unconfirmed")]
    public async Task Lost_inventory_access_stops_at_the_current_checkpoint(string step, string outcome)
    {
        await StartAsync(bulk: true);
        await AdvanceToAsync(step);
        var reads = provider.InventoryReads;
        var writes = provider.Writes.ToArray();
        provider.BeforeInventory = _ => throw ReadError(403);
        await RunAsync();
        await AssertOutcomes(outcome, "skipped");
        Assert.Equal(reads + 40, provider.InventoryReads);
        Assert.Equal(writes, provider.Writes);
        Assert.Equal(step == "pending", provider.Devices.ContainsKey("1"));
    }

    private async Task AdvanceToAsync(string step)
    {
        for (var i = 0; i < 15; i++)
        {
            var current = (await DetailAsync()).GetProperty("results")[0].GetProperty("status").GetString();
            if (current == step) break;
            var next = await AdvanceAsync();
            if (next > clock.Now) await clock.DelayAsync(next.Value - clock.Now, Token);
        }
        Assert.Equal(step, (await DetailAsync()).GetProperty("results")[0].GetProperty("status").GetString());
    }
}

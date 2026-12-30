using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Devices.Modules.Autopilot;

namespace Platform.Tests;

public sealed partial class DeviceOperationTests
{
    private const string BrokenCheckpoint = "pc-move-v1:{\"Target\":\"raw-private\",";
    private const string MissingFields = "pc-move-v1:{\"Row\":2,\"Source\":\"raw-private\",\"Target\":\"B\",\"Step\":\"pending\",\"WriteAttempts\":{}}";

    private Task<int> DamageMoveAsync(int row, string? checkpoint) => host.UseDatabaseAsync(async db =>
    {
        var devices = await db.AutopilotDevices.Where(d => d.BatchId == Operation).ToArrayAsync(Token);
        var device = Assert.Single(devices, d => MoveState.Read(d.GraphImportId!).Row == row);
        if (checkpoint == null) db.AutopilotDevices.Remove(device);
        else device.GraphImportId = checkpoint;
        return await db.SaveChangesAsync(Token);
    });

    private static void AssertUnknownMoveRow(JsonElement result, int row)
    {
        Assert.Equal(row, result.GetProperty("row").GetInt32());
        Assert.Equal("unconfirmed", result.GetProperty("status").GetString());
        Assert.Contains("deployment profile in Partner Center", result.GetProperty("message").GetString());
    }

    private async Task AssertOneClosureAsync(Guid id)
    {
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.AsNoTracking().Where(e => e.TargetId == id &&
            e.Action == "autopilot.move.journal_unreadable").ToListAsync(Token));
        var item = Assert.Single(events);
        Assert.Equal(user.Customer.Id, item.CustomerId);
        Assert.Equal("failure", item.Result);
        Assert.DoesNotContain("raw-private", item.Detail);
        Assert.DoesNotContain("pc-move-v1", item.Detail);
        Assert.DoesNotContain(host.Logs, message => message.Contains("raw-private"));
    }

    [Theory]
    [InlineData(BrokenCheckpoint, true)]
    [InlineData(BrokenCheckpoint, false)]
    [InlineData(MissingFields, true)]
    [InlineData(MissingFields, false)]
    [InlineData(null, true)]
    [InlineData(null, false)]
    public async Task Damage_in_a_later_row_closes_the_whole_move_once_without_provider_access(string? checkpoint, bool recover)
    {
        var before = await SwitchCountsAsync();
        await StartAsync(bulk: true);
        var id = Operation;
        var file = storage.Bytes!.ToArray();
        await DamageMoveAsync(2, checkpoint);
        var reads = provider.InventoryReads;
        var detail = await DetailAsync();
        Assert.Equal("importing", detail.GetProperty("operation").GetProperty("status").GetString());
        Assert.Equal("pending", detail.GetProperty("results")[0].GetProperty("status").GetString());
        AssertUnknownMoveRow(detail.GetProperty("results")[1], 2);
        Assert.Equal(HttpStatusCode.Conflict, (await RemoveFromGroupAsync("A", "3")).StatusCode);

        await MarkStaleAsync(id);
        if (recover) await RecoverAsync();
        else await RunAsync();
        Assert.Equal((before.Running, before.Unknown + 1), await SwitchCountsAsync());
        await RunAsync();
        await RecoverAsync();
        await AssertOneClosureAsync(id);
        Assert.Equal(id, Operation);
        Assert.Equal(reads, provider.InventoryReads);
        Assert.Empty(provider.Writes);
        Assert.Empty(provider.Registrations);
        Assert.Equal(0, provider.Polls);
        Assert.Equal(file, storage.Bytes);
        var rows = await host.UseDatabaseAsync(db => db.AutopilotDevices.AsNoTracking().Where(d => d.BatchId == id).ToListAsync(Token));
        Assert.Equal(checkpoint == null ? 1 : 2, rows.Count);
        if (checkpoint != null) Assert.Contains(rows, d => d.GraphImportId == checkpoint);
        Assert.All(rows, d => Assert.Equal(("failed", DeviceOperations.Unknown), (d.ImportStatus, d.UserErrorReason)));
        detail = await DetailAsync();
        var summary = detail.GetProperty("operation");
        Assert.Equal("failed", summary.GetProperty("status").GetString());
        Assert.Equal(2, summary.GetProperty("failed").GetInt32());
        AssertUnknownMoveRow(detail.GetProperty("results")[0], 1);
        AssertUnknownMoveRow(detail.GetProperty("results")[1], 2);

        provider.BeforeDelete = _ => Task.CompletedTask;
        Assert.Equal(HttpStatusCode.OK, (await RemoveFromGroupAsync("A", "3")).StatusCode);
        Assert.False(provider.Devices.ContainsKey("3"));
        queue.Clear();
        await StartAsync();
        Assert.NotEqual(id, Operation);
        await RunAsync();
        await AssertOutcomes("moved");
    }

    [Fact]
    public async Task An_entirely_missing_move_is_unknown_even_without_a_row_for_the_reason()
    {
        var before = await SwitchCountsAsync();
        await StartAsync();
        var id = Operation;
        await DamageMoveAsync(1, null);
        await MarkStaleAsync(id);
        var reads = provider.InventoryReads;
        await Task.WhenAll(RecoverAsync(), RecoverAsync(), RunAsync());
        await AssertOneClosureAsync(id);
        Assert.Equal((before.Running, before.Unknown + 1), await SwitchCountsAsync());
        var detail = await DetailAsync();
        AssertUnknownMoveRow(Assert.Single(detail.GetProperty("results").EnumerateArray()), 1);
        Assert.Equal(1, detail.GetProperty("operation").GetProperty("failed").GetInt32());
        Assert.Equal(reads, provider.InventoryReads);
        Assert.Empty(provider.Writes);
    }

    [Fact]
    public async Task Recovery_keeps_completed_rows_and_never_resumes_a_damaged_move()
    {
        await StartAsync(bulk: true);
        await AdvanceToAsync("moved");
        var id = Operation;
        var prior = await host.UseDatabaseAsync(db => db.AutopilotDevices.AsNoTracking()
            .SingleAsync(d => d.BatchId == id && d.ImportStatus == "success", Token));
        var reads = provider.InventoryReads;
        var writes = provider.Writes.ToArray();
        await DamageMoveAsync(2, BrokenCheckpoint);
        await MarkStaleAsync(id);
        await RecoverAsync();
        await RunAsync();
        await AssertOneClosureAsync(id);
        var saved = await host.UseDatabaseAsync(db => db.AutopilotDevices.AsNoTracking().SingleAsync(d => d.Id == prior.Id, Token));
        Assert.Equal((prior.ImportStatus, prior.GraphImportId, prior.UserErrorReason, prior.UpdatedAt),
            (saved.ImportStatus, saved.GraphImportId, saved.UserErrorReason, saved.UpdatedAt));
        var detail = await DetailAsync();
        Assert.Equal("moved", detail.GetProperty("results")[0].GetProperty("status").GetString());
        AssertUnknownMoveRow(detail.GetProperty("results")[1], 2);
        Assert.Equal(1, detail.GetProperty("operation").GetProperty("succeeded").GetInt32());
        Assert.Equal(1, detail.GetProperty("operation").GetProperty("failed").GetInt32());
        Assert.Equal(reads, provider.InventoryReads);
        Assert.Equal(writes, provider.Writes);
    }

    [Fact]
    public async Task Recovery_leaves_a_live_operation_lock_alone_then_closes_after_release()
    {
        await StartAsync();
        var id = Operation;
        await DamageMoveAsync(1, BrokenCheckpoint);
        await MarkStaleAsync(id);
        await host.UseDatabaseAsync(async db =>
        {
            await db.Database.OpenConnectionAsync(Token);
            var key = DeviceOperations.LockKey(id);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock({key})", Token);
            try
            {
                await RecoverAsync().WaitAsync(TimeSpan.FromSeconds(10), Token);
                Assert.Equal("importing", (await DetailAsync()).GetProperty("operation").GetProperty("status").GetString());
                Assert.False(await db.AuditEvents.AnyAsync(e => e.TargetId == id && e.Action == "autopilot.move.journal_unreadable", Token));
                Assert.Equal(id, Operation);
            }
            finally
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock({key})", CancellationToken.None);
                await db.Database.CloseConnectionAsync();
            }
            return true;
        });
        await RecoverAsync();
        await AssertOneClosureAsync(id);
        Assert.Equal("failed", (await DetailAsync()).GetProperty("operation").GetProperty("status").GetString());
        Assert.Empty(provider.Writes);
    }
}

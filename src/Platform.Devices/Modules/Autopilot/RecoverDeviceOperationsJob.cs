using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

public sealed class RecoverDeviceOperationsJob(PlatformDbContext db, DeviceOperationQueue jobs,
    DeviceOperationClock clock, ILogger<RecoverDeviceOperationsJob> logger, IAuditService audit)
{
    public async Task RunAsync(CancellationToken token)
    {
        if (!jobs.Enabled) return;
        var now = clock.Now;
        var cutoff = now.AddMinutes(-15);

        // Uploads use the lowest device ID as leader. Moves are reloaded under lock.
        var stale = await db.UnfinishedOperations().Where(b => b.UpdatedAt <= cutoff)
            .Select(b => new
            {
                b.Id,
                Move = b.StoragePath.StartsWith(DeviceOperations.MovePrefix),
                Checkpoint = b.StoragePath.StartsWith(DeviceOperations.MovePrefix) ? null :
                    db.AutopilotDevices.Where(d => d.BatchId == b.Id &&
                        (d.ImportStatus == "submitted" || d.ImportStatus == "pending"))
                    .OrderByDescending(d => d.ImportStatus == "submitted").ThenBy(d => d.Id)
                    .Select(d => d.GraphImportId).FirstOrDefault()
            }).ToListAsync(token);

        foreach (var item in stale)
        {
            token.ThrowIfCancellationRequested();
            if (item.Move)
            {
                if (await MoveDueAsync(item.Id, cutoff, now, token)) jobs.Enqueue(item.Id);
                continue;
            }
            try
            {
                var checkpoint = item.Checkpoint ?? throw new InvalidDataException();
                if (UploadTracking.Read(checkpoint).Next > now) continue;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                logger.LogWarning("Device operation {OperationId} has an unreadable checkpoint and needs manual inspection.", item.Id);
                continue;
            }

            // A sleeping or delayed worker can still return. Both workers acquire
            // the same operation lock and reload the journal before advancing.
            jobs.Enqueue(item.Id);
        }
    }

    private async Task<bool> MoveDueAsync(Guid id, DateTimeOffset cutoff, DateTimeOffset now, CancellationToken token)
    {
        // A live worker can be waiting on Microsoft. Never wait for its lock or decide
        // from the stale scan whether it is safe to close this move.
        await using var tx = await db.Database.BeginTransactionAsync(token);
        if (!await db.Database.SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock({DeviceOperations.LockKey(id)}) AS \"Value\"")
            .SingleAsync(token)) return false;

        db.ChangeTracker.Clear();
        var batch = await db.AutopilotBatches.SingleOrDefaultAsync(b => b.Id == id && b.Status == "importing" &&
            b.StoragePath.StartsWith(DeviceOperations.MovePrefix) && b.UpdatedAt <= cutoff, token);
        if (batch == null) return false;
        var devices = await db.AutopilotDevices.Where(d => d.BatchId == id).ToArrayAsync(token);
        var rows = await MoveJournal.ReadOrCloseAsync(batch, devices, audit, now, token);
        await tx.CommitAsync(token);
        return rows != null && !(rows.First(r => r.Device.ImportStatus is "pending" or "submitted").State.Next > now);
    }
}

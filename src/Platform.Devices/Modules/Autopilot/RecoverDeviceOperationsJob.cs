using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Platform.Core.Infrastructure;

namespace Platform.Devices.Modules.Autopilot;

public sealed class RecoverDeviceOperationsJob(PlatformDbContext db, DeviceOperationQueue jobs,
    DeviceOperationClock clock, ILogger<RecoverDeviceOperationsJob> logger)
{
    public async Task RunAsync(CancellationToken token)
    {
        if (!jobs.Enabled) return;
        var now = clock.Now;
        var cutoff = now.AddMinutes(-15);

        // Only the active move row can have a due time. It stays submitted even
        // during a throttled delete. Uploads use the lowest device ID as leader.
        var stale = await db.UnfinishedOperations().Where(b => b.UpdatedAt <= cutoff)
            .Select(b => new
            {
                b.Id,
                Move = b.StoragePath.StartsWith(DeviceOperations.MovePrefix),
                Checkpoint = db.AutopilotDevices.Where(d => d.BatchId == b.Id &&
                        (d.ImportStatus == "submitted" || d.ImportStatus == "pending"))
                    .OrderByDescending(d => d.ImportStatus == "submitted").ThenBy(d => d.Id)
                    .Select(d => d.GraphImportId).FirstOrDefault()
            }).ToListAsync(token);

        foreach (var item in stale)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var checkpoint = item.Checkpoint ?? throw new InvalidDataException();
                var due = item.Move ? MoveState.Read(checkpoint).Next : UploadTracking.Read(checkpoint).Next;
                if (due > now) continue;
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
}

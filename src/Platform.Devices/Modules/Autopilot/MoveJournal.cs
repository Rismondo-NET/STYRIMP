using Platform.Core.Entities;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

internal static class MoveJournal
{
    internal const string CheckRegistration = "The move is unconfirmed. Check both Device Groups and the deployment profile in Partner Center before making another change.";

    internal sealed record Row(AutopilotDevice Device, MoveState State);

    internal static MoveState[]? ReadAll(int total, IEnumerable<string?> checkpoints)
    {
        if (total is < 1 or > 100) return null;
        var states = new List<MoveState>(total);
        var numbers = new HashSet<int>();
        foreach (var checkpoint in checkpoints)
        {
            var state = MoveState.TryRead(checkpoint);
            if (state == null || state.Row > total || !numbers.Add(state.Row)) return null;
            states.Add(state);
        }
        return states.Count == total ? states.ToArray() : null;
    }

    // Both callers hold the operation lock and reload the importing batch before entering.
    // Validate even later rows before the first provider call. Never repair a checkpoint
    // from a guess or replay the immutable registration file.
    internal static async Task<Row[]?> ReadOrCloseAsync(AutopilotBatch batch, AutopilotDevice[] devices,
        IAuditService audit, DateTimeOffset now, CancellationToken token)
    {
        var states = ReadAll(batch.Total, devices.Select(d => d.GraphImportId));
        if (states != null && devices.Any(d => d.ImportStatus is "pending" or "submitted"))
            return devices.Select((device, index) => new Row(device, states[index])).OrderBy(r => r.State.Row).ToArray();

        foreach (var device in devices)
        {
            if (device.ImportStatus is "success" or "failed") continue;
            device.ImportStatus = "failed";
            device.UserErrorReason = DeviceOperations.Unknown;
            device.UpdatedAt = now;
        }
        batch.Status = "failed";
        batch.UpdatedAt = now;
        batch.Succeeded = devices.Count(d => d.ImportStatus == "success");
        batch.Failed = Math.Max(0, batch.Total - batch.Succeeded);
        // IAuditService saves the pending changes and the single batch event together.
        await audit.WriteAsync(batch.CustomerId, batch.UploadedBy, "autopilot.move.journal_unreadable", "AutopilotMove",
            batch.Id, "failure", new { batch.Total, available = devices.Length, batch.Succeeded, outcome = "unconfirmed" }, token);
        return null;
    }
}

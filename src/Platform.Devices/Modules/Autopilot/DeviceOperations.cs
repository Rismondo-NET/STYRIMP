using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.Devices.Modules.Autopilot;

// The job server is fixed at startup. A later configuration reload must not advertise a missing worker.
public sealed class DeviceOperationQueue(bool enabled, Func<Guid, string> enqueue)
{
    public bool Enabled => enabled;

    public void Enqueue(Guid id)
    {
        if (!Enabled || string.IsNullOrEmpty(enqueue(id)))
            throw new InvalidOperationException("The device operation could not be queued.");
    }
}

internal static class DeviceOperations
{
    internal const string MovePrefix = "moves/";
    internal const string UploadPrefix = "pc-upload-v1:";
    internal const string ManualPrefix = UploadPrefix + "manual:";
    internal const string Unknown = "The result is unknown. Check the device in Partner Center before trying again.";
    internal const int Limit = 40;

    internal static IQueryable<AutopilotBatch> Uploads(this IQueryable<AutopilotBatch> batches) =>
        batches.Where(b => !b.StoragePath.StartsWith(MovePrefix));

    internal static IQueryable<AutopilotBatch> UnfinishedOperations(this PlatformDbContext db) =>
        db.AutopilotBatches.AsNoTracking().Where(b => b.Status == "importing" &&
            (b.StoragePath.StartsWith(MovePrefix) ||
                db.AutopilotDevices.Any(d => d.BatchId == b.Id && d.GraphImportId != null &&
                    d.GraphImportId.StartsWith(UploadPrefix) && !d.GraphImportId.StartsWith(ManualPrefix))));

    internal static string ProviderId(this Customer customer) =>
        string.IsNullOrWhiteSpace(customer.PartnerCenterId) ? customer.TenantId : customer.PartnerCenterId;

    internal static DateTimeOffset NextRead(DateTimeOffset now, string? retryAfter)
    {
        if (RetryConditionHeaderValue.TryParse(retryAfter, out var value))
        {
            if (value.Date > now) return value.Date.Value;
            if (value.Delta > TimeSpan.Zero) return now.Add(value.Delta.Value);
        }
        return now.AddSeconds(30);
    }

    // A worker may run before the submitting transaction commits. The same lock gates both,
    // so it either sees the committed journal or safely exits after a rollback.
    internal static Task LockSubmissionAsync(this PlatformDbContext db, Guid id, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockKey(id)})", token);

    internal static long LockKey(Guid id) => BitConverter.ToInt64(id.ToByteArray());

    internal static string Rejection(string? code) => code switch
    {
        "808" => "Microsoft reports this device belongs to another tenant. Contact support to check the registration.",
        "812" => "Microsoft could not find this device. Check the exact serial number, manufacturer and model.",
        _ => "Microsoft refused this device. Check its registration details in Partner Center."
    };
}

// The Graph importer is paused. Namespace its nullable text field so these checkpoints can
// never be mistaken for Graph identifiers. Sensitive identity fields stay in their own columns.
internal sealed record UploadTracking(string Provider, string Target, int Row, string? Path, DateTimeOffset? Next)
{
    public string Encode(bool manual = false) =>
        (manual ? DeviceOperations.ManualPrefix : DeviceOperations.UploadPrefix) + JsonSerializer.Serialize(this);
    public static UploadTracking Read(string value)
    {
        if (!value.StartsWith(DeviceOperations.UploadPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("The upload checkpoint is missing.");
        var prefix = value.StartsWith(DeviceOperations.ManualPrefix, StringComparison.Ordinal)
            ? DeviceOperations.ManualPrefix : DeviceOperations.UploadPrefix;
        return JsonSerializer.Deserialize<UploadTracking>(value[prefix.Length..])
            ?? throw new InvalidDataException("The upload checkpoint is empty.");
    }
}

public sealed record DeviceOperationResult(int Row, string? DeviceId, string SerialNumber, string? SourceDeviceGroupId,
    string TargetDeviceGroupId, string Status, string? Message, bool NotProven);

public sealed record DeviceOperationSummary(Guid OperationId, string Kind, string Status, int Total, int Succeeded,
    int Failed, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed class DeviceOperationReader(PlatformDbContext db, DeviceOperationQueue jobs)
{
    // Installation-wide maintenance check. Include paused and future-due work even
    // with the worker off. Customer and partner HTTP routes must stay scoped below.
    public Task<int> CountUnfinishedAsync(CancellationToken cancellationToken = default) =>
        db.UnfinishedOperations().CountAsync(cancellationToken);

    // Only running work blocks an app switch. Unknown results may never resolve, so they are reported instead.
    // Uploads start as failed before dispatch. Their audit request covers the gap until the outcome commits.
    public static async Task<(int Running, int Unknown)> CountForSwitchAsync(PlatformDbContext db, CancellationToken token,
        Guid? customerId = null)
    {
        var batches = db.AutopilotBatches.Where(b => customerId == null || b.CustomerId == customerId);
        var inFlight = db.AuditEvents.Where(r => (customerId == null || r.CustomerId == customerId) && r.TargetType == "AutopilotBatch" &&
            (r.Action == "autopilot.partner_center.devices.uploaded" || r.Action == "autopilot.partner_center.device_group.created") &&
            r.Result == "requested" && r.CreatedAt > DateTimeOffset.UtcNow.AddHours(-1) &&
            !db.AuditEvents.Any(f => (customerId == null || f.CustomerId == customerId) && f.Action == r.Action && f.TargetId == r.TargetId &&
                (f.Result == "success" || f.Result == "failure"))).Select(r => r.TargetId);
        var runningIds = db.UnfinishedOperations().Where(b => customerId == null || b.CustomerId == customerId).Select(b => b.Id)
            .Union(batches.Where(b => b.Status != "importing" && inFlight.Contains(b.Id)).Select(b => b.Id));
        var running = await runningIds.CountAsync(token);
        var unknown = await batches.CountAsync(b => !runningIds.Contains(b.Id) &&
            (b.Status == "importing" ||
                // A missing row cannot carry an unknown reason. Its closure event survives.
                b.StoragePath.StartsWith(DeviceOperations.MovePrefix) && db.AuditEvents.Any(e =>
                    e.CustomerId == b.CustomerId && e.TargetId == b.Id && e.Action == "autopilot.move.journal_unreadable") ||
                db.AutopilotDevices.Any(d => d.BatchId == b.Id && (d.UserErrorReason == DeviceOperations.Unknown ||
                d.ImportStatus == "submitted" ||
                b.StoragePath.StartsWith(DeviceOperations.MovePrefix) && d.GraphImportId != null &&
                // These moves can also leave a device without a registration.
                (d.GraphImportId.Contains("\"Step\":\"unconfirmed\"") || d.GraphImportId.Contains("\"Step\":\"restore_failed\"") ||
                    d.GraphImportId.Contains("\"Step\":\"failed\"") && d.GraphImportId.Contains("\"LastInventoryEmpty\":true"))))), token);
        var removals = await db.Database.SqlQuery<bool>($"""
            SELECT bool_or(r.result = 'requested' AND r.created_at > now() - interval '1 hour') AS "Value" FROM audit_events r
            WHERE ({customerId}::uuid IS NULL OR r.customer_id = {customerId}::uuid)
              AND r.action = 'autopilot.partner_center.devices.removed' AND
              ((r.result = 'requested' AND NOT EXISTS (
                 SELECT 1 FROM audit_events f WHERE ({customerId}::uuid IS NULL OR f.customer_id = {customerId}::uuid) AND f.action = r.action AND f.target_id = r.target_id
                   AND f.result IN ('success','failure')))
               OR (r.result = 'failure' AND jsonb_path_exists(r.detail,
                 '$.results[*] ? (@.Status == "unconfirmed" || @.status == "unconfirmed")')))
            GROUP BY r.target_id
            """).ToListAsync(token);
        return (running + removals.Count(x => x), unknown + removals.Count(x => !x));
    }

    private IQueryable<AutopilotBatch> Operations(Guid customerId) =>
        db.AutopilotBatches.AsNoTracking().Where(b => b.CustomerId == customerId &&
            (b.StoragePath.StartsWith(DeviceOperations.MovePrefix) ||
                db.AutopilotDevices.Any(d => d.BatchId == b.Id && d.GraphImportId != null &&
                    d.GraphImportId.StartsWith(DeviceOperations.UploadPrefix))));

    private IQueryable<DeviceOperationSummary> Summaries(IQueryable<AutopilotBatch> batches) =>
        batches.Select(b => new DeviceOperationSummary(b.Id,
                b.StoragePath.StartsWith(DeviceOperations.MovePrefix) ? "move" : "upload",
                b.Status == "importing" && (!jobs.Enabled || db.AutopilotDevices.Any(d => d.BatchId == b.Id &&
                    d.GraphImportId != null && d.GraphImportId.StartsWith(DeviceOperations.ManualPrefix))) ? "submitted" : b.Status,
                b.Total, b.Succeeded, b.Failed, b.CreatedAt, b.UpdatedAt));

    public async Task<DeviceOperationSummary[]> RecentAsync(Guid customerId, CancellationToken token)
    {
        var batches = await Summaries(Operations(customerId).OrderByDescending(b => b.CreatedAt).Take(20)).ToListAsync(token);
        var running = await Summaries(Operations(customerId).Where(b => b.Status == "importing" &&
            b.StoragePath.StartsWith(DeviceOperations.MovePrefix))).ToListAsync(token);
        return running.Concat(batches).DistinctBy(b => b.OperationId).ToArray();
    }

    public async Task<object?> GetAsync(Guid customerId, Guid operationId, CancellationToken token)
    {
        var summary = await Summaries(Operations(customerId).Where(b => b.Id == operationId)).SingleOrDefaultAsync(token);
        if (summary == null) return null;
        var devices = await db.AutopilotDevices.AsNoTracking().Where(d => d.BatchId == operationId).OrderBy(d => d.Id)
            .Select(d => new { d.GraphImportId, d.Serial, d.ImportStatus, d.UserErrorReason }).ToListAsync(token);
        var results = new List<DeviceOperationResult>();
        var unknown = new Queue<string>();
        var used = new HashSet<int>();
        foreach (var device in devices)
        {
            if (summary.Kind == "upload")
            {
                var upload = UploadTracking.Read(device.GraphImportId!);
                results.Add(new(upload.Row, null, device.Serial, null, upload.Target,
                    device.UserErrorReason == DeviceOperations.Unknown ? "unconfirmed" : device.ImportStatus, device.UserErrorReason, false));
                continue;
            }

            var state = MoveState.TryRead(device.GraphImportId);
            if (state == null || state.Row > summary.Total || !used.Add(state.Row))
            {
                unknown.Enqueue(device.Serial);
                continue;
            }
            var stopped = device.UserErrorReason == DeviceOperations.Unknown;
            results.Add(new(state.Row, state.DeviceId, device.Serial, state.Source, state.Target,
                stopped ? "unconfirmed" : state.Step, stopped ? MoveJournal.CheckRegistration : device.UserErrorReason, state.NotProven));
        }

        // Preserve known row numbers. Fill gaps without exposing a damaged checkpoint
        // or inventing a device identity for a missing database row.
        if (summary.Kind == "move")
        {
            var total = Math.Max(devices.Count, Math.Min(summary.Total, 100));
            for (var row = 1; row <= total; row++)
                if (!used.Contains(row))
                    results.Add(new(row, null, unknown.TryDequeue(out var serial) ? serial : "", null, "",
                        "unconfirmed", MoveJournal.CheckRegistration, false));
        }
        return new { operation = summary, results = results.OrderBy(d => d.Row) };
    }
}

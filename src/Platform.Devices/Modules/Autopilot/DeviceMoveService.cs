using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.Files;
using Platform.Core.Services;

namespace Platform.Devices.Modules.Autopilot;

public sealed record MoveSelection(string DeviceId, string SourceDeviceGroupId);
public sealed record DeviceMoveRequest(MoveSelection[] Devices, string TargetDeviceGroupId,
    bool CreateTarget = false, bool ConfirmNotProven = false);

internal sealed record MoveState(int Row, string Provider, string DeviceId, string Source, string Target,
    bool CreateTarget, bool NotProven)
{
    [JsonRequired] public string Step { get; set; } = "pending";
    public bool Restoring { get; set; }
    // Older journals lack this marker and may already have removed the last device.
    public bool ExistingGroupsOnly { get; init; }
    // Null means an older checkpoint cannot rule out a prior create. False records
    // a known failure before dispatch, true reserves the only permitted creation.
    public bool? RecoveryCreate { get; set; }
    public bool? DeleteThrottled { get; set; }
    public bool RemovalNotFound { get; set; }
    public string? Path { get; set; }
    public string? RegisteredId { get; set; }
    public DateTimeOffset? Next { get; set; }
    public DateTimeOffset? SettleUntil { get; set; }
    public int Checks { get; set; }
    [JsonRequired] public Dictionary<string, int> WriteAttempts { get; init; } = [];
    public bool LastInventoryEmpty { get; set; }
    public string? Refusal { get; set; }

    private const string Prefix = "pc-move-v1:";
    public string Encode() => Prefix + JsonSerializer.Serialize(this);
    private static readonly JsonSerializerOptions CheckpointOptions = new()
    {
        RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false
    };

    public static MoveState Read(string value) => TryRead(value) ?? throw new InvalidDataException("The move checkpoint is unreadable.");

    internal static MoveState? TryRead(string? value)
    {
        if (value == null || !value.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<MoveState>(value[Prefix.Length..], CheckpointOptions);
            if (state == null || state.Row is < 1 or > 100 || string.IsNullOrWhiteSpace(state.Provider) ||
                string.IsNullOrWhiteSpace(state.DeviceId) || string.IsNullOrWhiteSpace(state.Source) ||
                string.IsNullOrWhiteSpace(state.Target) || state.WriteAttempts == null ||
                state.Step is not ("pending" or "removing" or "removed" or "registration_sent" or "registering" or
                    "checking_registration" or "profile_sent" or "assigning" or "checking_profile" or "restoring" or
                    "moved" or "restored" or "failed" or "restore_failed" or "unconfirmed" or "skipped"))
                return null;
            return state;
        }
        catch (JsonException)
        {
            // Parser errors may contain checkpoint data. Do not propagate or log them.
            return null;
        }
    }
}

internal sealed record MoveMember(string Group, PartnerCenterBatchDeviceResult Device);

internal sealed record MoveInventory(HashSet<string> Groups, List<MoveMember> Members)
{
    internal static async Task<MoveInventory> LoadAsync(IPartnerCenterAdapter adapter, string provider, CancellationToken token,
        ILookup<string, string>? removals = null)
    {
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var members = new List<MoveMember>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in await adapter.GetDeviceBatchesAsync(provider, token, requireComplete: true))
        {
            if (!groups.Add(group.Id)) throw new PartnerCenterApiException("The Device Group list is ambiguous.", null);
            var devices = await adapter.GetBatchDevicesAsync(provider, group.Id, token, requireComplete: true);
            if (group.DevicesCount is int count && count != devices.Count)
            {
                // The summary may reflect only some of our deletes. Count only absent
                // source IDs here. GroupConflict still requires a listed survivor.
                var removed = removals?[group.Id].Count(id =>
                    !devices.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))) ?? 0;
                if (count < devices.Count || count - devices.Count > removed)
                    throw new PartnerCenterApiException("The Device Group is incomplete.", null);
            }
            foreach (var device in devices)
            {
                if (!ids.Add(device.Id)) throw new PartnerCenterApiException("The device list is ambiguous.", null);
                members.Add(new(group.Id, device));
            }
        }
        return new(groups, members);
    }

    internal string? GroupConflict(string target, bool create, IEnumerable<MoveSelection> selections)
    {
        if (create || !Groups.Contains(target))
            return "Choose an existing destination group. To use a new group, create it with another device first.";

        // Exclude the whole selection. Two selected devices cannot keep each other's source available for return.
        var selected = selections.ToArray();
        var ids = selected.Select(d => d.DeviceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var survivors = Members.Where(m => !ids.Contains(m.Device.Id)).Select(m => m.Group).ToHashSet(StringComparer.Ordinal);
        return selected.Any(d => !survivors.Contains(d.SourceDeviceGroupId))
            ? "Leave at least one device in each source group so Microsoft can return a device if registration fails."
            : null;
    }

    // Treat any overlap as a possible match. Require agreement on every known value before
    // accepting membership or assigning a profile, even when Microsoft returned a new device ID.
    internal MoveMember[] Possible(AutopilotDevice row, MoveState state) => Members.Where(m =>
        m.Device.Id == state.DeviceId || m.Device.Id == state.RegisteredId ||
        (row.HardwareHash.Length > 0 && m.Device.HardwareHash == row.HardwareHash) ||
        (row.WindowsProductId != null && string.Equals(m.Device.ProductKey, row.WindowsProductId, StringComparison.OrdinalIgnoreCase)) ||
        (row.Serial.Length > 0 && m.Device.SerialNumber == row.Serial)).ToArray();

    internal static bool Agrees(PartnerCenterBatchDeviceResult device, AutopilotDevice row) =>
        (device.HardwareHash == null || row.HardwareHash.Length == 0 || device.HardwareHash == row.HardwareHash) &&
        (device.ProductKey == null || row.WindowsProductId == null || string.Equals(device.ProductKey, row.WindowsProductId, StringComparison.OrdinalIgnoreCase)) &&
        (device.SerialNumber == null || row.Serial.Length == 0 || device.SerialNumber == row.Serial) &&
        (device.ModelName == null || row.Model.Length == 0 || device.ModelName == row.Model) &&
        (device.OemManufacturerName == null || row.Manufacturer.Length == 0 || device.OemManufacturerName == row.Manufacturer);

    internal static bool Identifies(PartnerCenterBatchDeviceResult device, AutopilotDevice row) =>
        (row.HardwareHash.Length > 0 && device.HardwareHash == row.HardwareHash) ||
        (row.WindowsProductId != null && string.Equals(device.ProductKey, row.WindowsProductId, StringComparison.OrdinalIgnoreCase)) ||
        (row.Serial.Length > 0 && row.Model.Length > 0 && row.Manufacturer.Length > 0 &&
            device.SerialNumber == row.Serial && device.ModelName == row.Model && device.OemManufacturerName == row.Manufacturer);
}

public sealed class DeviceMoveService(PlatformDbContext db, IPartnerCenterAdapter adapter, IObjectStorageService storage,
    IAuditService audit, DeviceOperationQueue jobs, IConfiguration configuration)
{
    public const string JobsDisabled = "Moving devices requires background jobs. Ask your administrator to enable them first.";

    public async Task<object> PrepareAsync(Guid customerId, Guid userId, DeviceMoveRequest request, bool preview,
        CancellationToken token)
    {
        if (!DeviceProviderWrites.AreEnabled(configuration) || !jobs.Enabled)
            throw new PartnerCenterDeviceGroupOperationException(403, DeviceProviderWrites.DisabledCode,
                jobs.Enabled ? DeviceProviderWrites.DisabledMessage : JobsDisabled);

        var target = request.TargetDeviceGroupId?.Trim();
        if (request.Devices is not { Length: >= 1 and <= 100 } ||
            request.Devices.Any(d => d == null || !ValidSegment(d.DeviceId) || !ValidSegment(d.SourceDeviceGroupId)) ||
            request.Devices.DistinctBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase).Count() != request.Devices.Length ||
            !ValidSegment(target) || request.Devices.Any(d => string.Equals(d.SourceDeviceGroupId, target, StringComparison.OrdinalIgnoreCase)))
            throw new PartnerCenterDeviceGroupOperationException(400, "VALIDATION_FAILED",
                "Select 1 to 100 different devices and choose a different target Device Group.");

        var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customerId, token)
            ?? throw new PartnerCenterDeviceGroupOperationException(404, "CUSTOMER_NOT_FOUND", "Customer not found.");
        if (customer.Status != "active" || !customer.AllowedModules.Contains("autopilot"))
            throw new PartnerCenterDeviceGroupOperationException(403, "FORBIDDEN", "Autopilot is unavailable for this customer.");

        var provider = customer.ProviderId();
        var inventory = await MoveInventory.LoadAsync(adapter, provider, token);
        if (inventory.GroupConflict(target!, request.CreateTarget, request.Devices) is { } reason)
            throw Conflict(reason);

        var selected = request.Devices.Select(d => d.DeviceId).ToHashSet(StringComparer.Ordinal);
        var history = await HistoryAsync(db, customerId, inventory.Members.Where(m => selected.Contains(m.Device.Id))
            .Select(m => m.Device), token);

        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var rows = new List<AutopilotDevice>();
        var unproven = new List<string>();
        foreach (var selection in request.Devices)
        {
            if (inventory.Members.Where(m => m.Device.Id == selection.DeviceId).ToArray() is not [var member]
                || member.Group != selection.SourceDeviceGroupId)
                throw Conflict("A selected device is no longer in its source Device Group. Refresh devices and try again.");
            var device = member.Device;
            if (!device.ProfileReadable)
                throw Conflict("Microsoft did not return a readable deployment profile for every device. Refresh devices and try again.");

            var row = ResolveDevice(device, history);
            var notProven = row.HardwareHash.Length == 0 && row.WindowsProductId == null;
            if (notProven) unproven.Add(device.Id);
            var state = new MoveState(rows.Count + 1, provider, device.Id, member.Group, target!, request.CreateTarget, notProven)
                { ExistingGroupsOnly = true };
            if (inventory.Possible(row, state).Length != 1)
                throw Conflict("A selected device has more than one possible match. Check its registration in Partner Center.");
            row.Id = Guid.NewGuid();
            row.BatchId = id;
            row.CreatedAt = row.UpdatedAt = now;
            row.GraphImportId = state.Encode();
            rows.Add(row);
        }
        if (preview) return new { notProvenDeviceIds = unproven };
        if (unproven.Count > 0 && !request.ConfirmNotProven)
            throw new PartnerCenterDeviceGroupOperationException(409, "CONFIRM_NOT_PROVEN",
                "Microsoft may refuse to register some devices again. Review the move and confirm this risk.");

        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.LockSubmissionAsync(customerId, token);
        if (await db.AutopilotBatches.AnyAsync(b => b.CustomerId == customerId &&
            b.StoragePath.StartsWith(DeviceOperations.MovePrefix) && b.Status == "importing", token))
            throw new PartnerCenterDeviceGroupOperationException(409, "MOVE_RUNNING",
                "Another move is in progress. Check its results in Operations before starting a new move.");

        // A separate removal may already have published its intent under the same lock.
        // Match the one-hour in-flight window used when switching the integration app.
        var removing = await db.AuditEvents.Where(r => r.CustomerId == customerId &&
            r.Action == "autopilot.partner_center.devices.removed" && r.Result == "requested" &&
            r.CreatedAt > DateTimeOffset.UtcNow.AddHours(-1) && !db.AuditEvents.Any(f =>
                f.CustomerId == customerId && f.Action == r.Action && f.TargetId == r.TargetId &&
                (f.Result == "success" || f.Result == "failure"))).Select(r => r.Detail).ToListAsync(token);
        var groups = request.Devices.Select(d => d.SourceDeviceGroupId).Append(target!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var detail in removing)
        {
            using var removal = JsonDocument.Parse(detail!);
            if (groups.Contains(removal.RootElement.GetProperty("deviceGroupId").GetString()!))
                throw Conflict("A removal is using one of these device groups. Wait for it to finish, then refresh devices.");
        }

        var path = $"{DeviceOperations.MovePrefix}{customerId}/{id}/registration.json";
        // Keep an immutable recovery copy. Verify it before making a job visible. After a
        // deletion the worker can finish entirely from PostgreSQL even if storage goes down.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { customerId, operationId = id, rows });
        await storage.UploadAsync(path, new MemoryStream(bytes), "application/json", token);
        await using var saved = await storage.OpenReadAsync(path, token);
        using var buffer = new MemoryStream();
        await saved.CopyToAsync(buffer, token);
        if (!buffer.ToArray().AsSpan().SequenceEqual(bytes)) throw new IOException("The move journal could not be verified.");

        db.AutopilotBatches.Add(new AutopilotBatch
        {
            Id = id, CustomerId = customerId, UploadedBy = userId, Filename = "registration.json",
            StoragePath = path, Total = rows.Count, Status = "importing", CreatedAt = now, UpdatedAt = now
        });
        db.AutopilotDevices.AddRange(rows);
        await db.LockSubmissionAsync(id, token);
        await audit.WriteAsync(customerId, userId, "autopilot.move.requested", "AutopilotMove", id, "success",
            new { target, count = rows.Count, notProven = unproven.Count, request.ConfirmNotProven }, token);
        jobs.Enqueue(id);
        await tx.CommitAsync(CancellationToken.None);
        return new { operationId = id };
    }

    internal static Task<List<AutopilotDevice>> HistoryAsync(PlatformDbContext db, Guid customerId,
        IEnumerable<PartnerCenterBatchDeviceResult> devices, CancellationToken token)
    {
        var serials = devices.Select(d => d.SerialNumber).OfType<string>().ToArray();
        var keys = devices.Select(d => d.ProductKey).OfType<string>().ToArray();
        return (from row in db.AutopilotDevices.AsNoTracking()
                join batch in db.AutopilotBatches.Uploads() on row.BatchId equals batch.Id
                where batch.CustomerId == customerId && (row.ImportStatus == "submitted" || row.ImportStatus == "success")
                    && (serials.Contains(row.Serial) || row.WindowsProductId != null && keys.Contains(row.WindowsProductId))
                select new AutopilotDevice
                {
                    HardwareHash = row.HardwareHash, WindowsProductId = row.WindowsProductId,
                    Serial = row.Serial, Model = row.Model, Manufacturer = row.Manufacturer
                }).ToListAsync(token);
    }

    internal static bool StillValid(PartnerCenterBatchDeviceResult device, AutopilotDevice row, List<AutopilotDevice> history)
    {
        if (!device.ProfileReadable || device.ProfileId != row.ProfileId || !MoveInventory.Agrees(device, row) ||
            !MoveInventory.Identifies(device, row)) return false;
        // A submitted upload could have been rejected while this move was queued.
        var current = ResolveDevice(device, history);
        return current.HardwareHash == row.HardwareHash && current.WindowsProductId == row.WindowsProductId;
    }

    private static AutopilotDevice ResolveDevice(PartnerCenterBatchDeviceResult device, List<AutopilotDevice> history)
    {
        // Never join by serial alone. Refuse ambiguous historical credentials rather than
        // registering a different device. Preserve the OEM spelling exactly.
        var matches = history.Where(h => MoveInventory.Identifies(device, h) && MoveInventory.Agrees(device, h)).ToList();
        string? Unique(IEnumerable<string?> values)
        {
            var distinct = values.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(2).ToArray();
            return distinct.Length < 2 ? distinct.FirstOrDefault() : null;
        }
        var hash = device.HardwareHash ?? Unique(matches.Select(h => h.HardwareHash));
        var product = device.ProductKey ?? Unique(matches.Select(h => h.WindowsProductId));
        if (hash == null && product == null && (string.IsNullOrWhiteSpace(device.SerialNumber)
            || string.IsNullOrWhiteSpace(device.OemManufacturerName) || string.IsNullOrWhiteSpace(device.ModelName)))
            throw Conflict("Registration data is missing for a selected device. Check its identity in Partner Center.");
        return new()
        {
            Serial = device.SerialNumber ?? "", Manufacturer = device.OemManufacturerName ?? "", Model = device.ModelName ?? "",
            HardwareHash = hash ?? "", WindowsProductId = product, ProfileId = device.ProfileId
        };
    }

    private static bool ValidSegment(string? value) => !string.IsNullOrWhiteSpace(value)
        && value is not ("." or "..") && !value.Any(char.IsControl) && value.IndexOfAny(['/', '\\']) < 0;

    private static PartnerCenterDeviceGroupOperationException Conflict(string message) => new(409, "MOVE_PREFLIGHT_FAILED", message);
}

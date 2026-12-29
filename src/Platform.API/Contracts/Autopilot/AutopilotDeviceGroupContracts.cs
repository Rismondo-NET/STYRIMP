namespace Platform.API.Contracts.Autopilot;

public sealed class AutopilotCapabilitiesResponse
{
    public bool CanReadDeviceGroups { get; init; }
    public bool CanReadDevices { get; init; }
    public bool CanUploadToExistingDeviceGroup { get; init; }
    public bool CanCreateDeviceGroup { get; init; }
    public bool CanRemoveDevices { get; init; }
    public bool CanMoveDevicesBetweenGroups { get; init; }
    public bool CanRenameDeviceGroup { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

public sealed class AutopilotDeviceGroupsResponse
{
    public int TotalCount { get; init; }
    public IReadOnlyList<AutopilotDeviceGroupResponse> Items { get; init; } = Array.Empty<AutopilotDeviceGroupResponse>();
}

public sealed class AutopilotDeviceGroupResponse
{
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public DateTimeOffset? CreatedAt { get; init; }
    public int? DeviceCount { get; init; }
    public string Source { get; init; } = "partner_center";
}

public sealed class AutopilotDevicesResponse
{
    public int DeviceGroupCount { get; init; }
    public int TotalCount { get; init; }
    public IReadOnlyList<AutopilotDeviceResponse> Items { get; init; } = Array.Empty<AutopilotDeviceResponse>();
    public string? NextCursor { get; init; }
    public bool HasMore { get; init; }
    public string? Message { get; init; }
    public IReadOnlyList<AutopilotUnavailableDeviceGroupResponse> UnavailableDeviceGroups { get; init; } = Array.Empty<AutopilotUnavailableDeviceGroupResponse>();
}

public sealed class AutopilotUnavailableDeviceGroupResponse
{
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public int SnapshotDeviceCount { get; init; }
    public DateTimeOffset? SnapshotSyncedAt { get; init; }
}

public sealed class AutopilotDeviceResponse
{
    public string Id { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public bool ProductKeyPresent { get; init; }
    public bool HardwareHashPresent { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public string? UploadedBy { get; init; }
    public DateTimeOffset? UploadedDate { get; init; }
    public string? PolicyId { get; init; }
    public string? ProfileId { get; init; }
    public string Source { get; init; } = "partner_center";
    public DateTimeOffset? SnapshotSyncedAt { get; init; }
}

public sealed class CreateAutopilotDeviceGroupRequest
{
    public string? DeviceGroupId { get; init; }
    public string? DeviceGroupName { get; init; }
    public IReadOnlyList<CreateAutopilotDeviceGroupDeviceRequest> Devices { get; init; } = Array.Empty<CreateAutopilotDeviceGroupDeviceRequest>();
}

public sealed class CreateAutopilotDeviceGroupDeviceRequest
{
    public string? SerialNumber { get; init; }
    public string? WindowsProductId { get; init; }
    public string? HardwareHash { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
}

public sealed class DeleteAutopilotDevicesRequest
{
    public IReadOnlyList<string> DeviceIds { get; init; } = Array.Empty<string>();
}

public sealed class MoveAutopilotDevicesRequest
{
    public IReadOnlyList<string> DeviceIds { get; init; } = Array.Empty<string>();
    public string? SourceDeviceGroupId { get; init; }
    public string? TargetDeviceGroupId { get; init; }
}

public sealed class RenameAutopilotDeviceGroupRequest
{
    public string? NewDeviceGroupId { get; init; }
}

public sealed class AutopilotRenameDeviceGroupPreflightResponse
{
    public string SourceDeviceGroupId { get; init; } = string.Empty;
    public string SourceDeviceGroupName { get; init; } = string.Empty;
    public int DeviceCount { get; init; }
    public bool CanRename { get; init; }
    public string? BlockingMessage { get; init; }
}

public sealed class AutopilotTrackedWriteResponse
{
    public Guid OperationId { get; init; }
    public Guid LocalBatchId { get; init; }
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public int RequestedCount { get; init; }
    public string Status { get; init; } = string.Empty;
    public int ProviderStatusCode { get; init; }
    public string? StatusUrl { get; init; }
    public string? RequestId { get; init; }
    public string? CorrelationId { get; init; }
    public string? RetryAfter { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed class DeleteAutopilotDevicesResponse
{
    public Guid OperationId { get; init; }
    public string DeviceGroupId { get; init; } = string.Empty;
    public string DeviceGroupName { get; init; } = string.Empty;
    public int RequestedCount { get; init; }
    public int SucceededCount { get; init; }
    public int? RetryAfterSeconds { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<DeleteAutopilotDeviceResultResponse> Results { get; init; } = Array.Empty<DeleteAutopilotDeviceResultResponse>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

public sealed class DeleteAutopilotDeviceResultResponse
{
    public string DeviceId { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

public sealed class AutopilotDeviceGroupTransitionResponse
{
    public Guid OperationId { get; init; }
    public string SourceDeviceGroupId { get; init; } = string.Empty;
    public string SourceDeviceGroupName { get; init; } = string.Empty;
    public string TargetDeviceGroupId { get; init; } = string.Empty;
    public string TargetDeviceGroupName { get; init; } = string.Empty;
    public int RequestedCount { get; init; }
    public int SucceededCount { get; init; }
    public int FailedCount { get; init; }
    public int SkippedCount { get; init; }
    public bool SourceDeviceGroupRemoved { get; init; }
    public bool SourceDeviceGroupEmpty { get; init; }
    public bool TargetContainsAllExpectedDevices { get; init; }
    public IReadOnlyList<AutopilotDeviceGroupTransitionItemResponse> Results { get; init; } = Array.Empty<AutopilotDeviceGroupTransitionItemResponse>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

public sealed class AutopilotDeviceGroupTransitionItemResponse
{
    public string DeviceId { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public string SourceDeviceGroupId { get; init; } = string.Empty;
    public string TargetDeviceGroupId { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string UserErrorReason { get; init; } = string.Empty;
}

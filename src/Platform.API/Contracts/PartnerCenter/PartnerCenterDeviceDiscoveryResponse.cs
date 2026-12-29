namespace Platform.API.Contracts.PartnerCenter;

public sealed class PartnerCenterDeviceBatchesResponse
{
    public int TotalCount { get; init; }
    public IReadOnlyCollection<PartnerCenterDeviceBatchSummaryResponse> Items { get; init; } = Array.Empty<PartnerCenterDeviceBatchSummaryResponse>();
}

public sealed class PartnerCenterDeviceBatchSummaryResponse
{
    public string Id { get; init; } = string.Empty;
    public DateTimeOffset? CreationDate { get; init; }
    public int? DevicesCount { get; init; }
    public string? DevicesUri { get; init; }
}

public sealed class PartnerCenterDevicesResponse
{
    public int BatchCount { get; init; }
    public int TotalCount { get; init; }
    public IReadOnlyCollection<PartnerCenterDeviceResponse> Items { get; init; } = Array.Empty<PartnerCenterDeviceResponse>();
    public string? NextCursor { get; init; }
    public bool HasMore { get; init; }
    public string? Message { get; init; }
}

public sealed class PartnerCenterDeviceResponse
{
    public string Id { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public string? ProductKey { get; init; }
    public string? ModelName { get; init; }
    public string? OemManufacturerName { get; init; }
    public DateTimeOffset? UploadedDate { get; init; }
    public string BatchId { get; init; } = string.Empty;
    public DateTimeOffset? BatchCreationDate { get; init; }
}

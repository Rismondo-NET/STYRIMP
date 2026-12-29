namespace Platform.Devices.Modules.Autopilot;

public sealed class AutopilotUploadResult
{
    public Guid BatchId { get; set; }
    public string Status { get; set; } = string.Empty;
}

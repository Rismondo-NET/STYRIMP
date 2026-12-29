namespace Platform.API.Contracts.Autopilot;

public sealed class AutopilotBatchResponse
{
    public Guid BatchId { get; set; }
    public string Status { get; set; } = string.Empty;
}

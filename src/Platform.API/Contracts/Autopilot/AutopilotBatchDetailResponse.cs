namespace Platform.API.Contracts.Autopilot;

public sealed class AutopilotBatchDetailResponse
{
    public Guid BatchId { get; set; }
    public Guid CustomerId { get; set; }
    public string Filename { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public int Total { get; set; }
    public int Succeeded { get; set; }
    public int Failed { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

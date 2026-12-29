namespace Platform.Devices.Modules.Autopilot;

public sealed class AutopilotUploadFile
{
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "text/csv";
    public long Length { get; set; }
    public MemoryStream Content { get; set; } = new();
}

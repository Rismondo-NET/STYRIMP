namespace Platform.Devices.Modules.Autopilot;

public sealed class AutopilotCsvRow
{
    public int RowNumber { get; set; }
    public string Serial { get; set; } = string.Empty;
    public string WindowsProductId { get; set; } = string.Empty;
    public string HardwareHash { get; set; } = string.Empty;
    public string Manufacturer { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string? GroupTag { get; set; }
}

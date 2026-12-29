namespace Platform.Devices.Modules.Autopilot;

public static class AutopilotBatchStatuses
{
    public const string Pending = "pending";
    public const string Validating = "validating";
    public const string Validated = "validated";
    public const string ValidationFailed = "validation_failed";
    public const string Importing = "importing";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

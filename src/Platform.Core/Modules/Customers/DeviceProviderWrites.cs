using Microsoft.Extensions.Configuration;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// Whether this installation may register or remove devices in Partner Center. Off unless the setting is exactly "true",
/// so a missing or mistyped value never changes a customer.
/// </summary>
public static class DeviceProviderWrites
{
    public const string SettingName = "DEVICES_PROVIDER_WRITES_ENABLED";
    public const string DisabledCode = "DEVICE_CHANGES_DISABLED";
    public const string DisabledMessage = "Registering and removing devices is turned off in this installation. Devices can only be viewed. Contact your STYRIMP administrator if you need to change devices.";

    public static bool AreEnabled(IConfiguration configuration) =>
        string.Equals(configuration[SettingName], "true", StringComparison.Ordinal);
}

namespace Platform.Core.Models;

/// <summary>App roles of customer users. They come from the Entra token. Each role opens only its own areas; the viewer reads all of them except Billing.</summary>
public static class CustomerRoles
{
    public const string ChangeRequester = "Customer.ChangeRequester"; // Additional right, never an assignable role.
    public const string Viewer = "Customer.Viewer";
    public const string DeviceOperator = "Customer.DeviceOperator";
    public const string LicenseManager = "Customer.LicenseManager";
    public const string BillingReader = "Customer.BillingReader";
    public const string Admin = "Customer.Admin";

    public static readonly string[] All = [Viewer, DeviceOperator, LicenseManager, BillingReader, Admin];

    public static bool IsKnown(IEnumerable<string> roles) => roles.Any(role => All.Contains(role, StringComparer.Ordinal));
    public static bool CanChangeDevices(IEnumerable<string> roles) => Has(roles, DeviceOperator);
    public static bool CanRequestLicenses(IEnumerable<string> roles) => Has(roles, LicenseManager);
    public static bool CanReadBilling(IEnumerable<string> roles) => Has(roles, BillingReader);

    /// <summary>The areas a role may open at all, by module key. A module nobody listed stays closed.</summary>
    public static bool CanView(IReadOnlyCollection<string> roles, string module) => module.ToLowerInvariant() switch
    {
        "autopilot" => HasExact(roles, Viewer) || CanChangeDevices(roles),
        "licenses" or "azure" or "prices" => HasExact(roles, Viewer) || CanRequestLicenses(roles),
        "costs" or "azure-costs" or "invoices" => CanReadBilling(roles),
        _ => false
    };

    public static bool CanSeeUsers(IEnumerable<string> roles) => HasExact(roles, Admin);

    private static bool HasExact(IEnumerable<string> roles, string role) => roles.Contains(role, StringComparer.OrdinalIgnoreCase);

    private static bool Has(IEnumerable<string> roles, string required) => roles.Any(role =>
        role.Equals(required, StringComparison.OrdinalIgnoreCase) || role.Equals(Admin, StringComparison.OrdinalIgnoreCase));
}

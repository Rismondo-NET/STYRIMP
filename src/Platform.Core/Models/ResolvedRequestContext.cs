namespace Platform.Core.Models;

public sealed class ResolvedRequestContext
{
    public Guid UserId { get; init; }
    public Guid? CustomerId { get; init; }
    public string EntraOid { get; init; } = string.Empty;
    public string HomeTenantId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public IReadOnlyCollection<string> Roles { get; init; } = Array.Empty<string>();
    public IReadOnlyCollection<string> AllowedModules { get; init; } = Array.Empty<string>();
    public bool MayRequestChanges { get; init; }
    public bool IsPartnerUser { get; init; }

    /// <summary>Partner staff who work on devices and nothing else.</summary>
    public bool IsDeviceOperatorOnly => HasRole("Partner.DeviceOperator") && !HasRole("Partner.Admin");

    /// <summary>The role includes the area. Administrators open all, device operators only devices, and an unknown partner role nothing.</summary>
    public bool RoleIncludes(string module) => IsPartnerUser
        ? module == "change-requests" ? Roles.Contains("Partner.Admin", StringComparer.Ordinal) : HasRole("Partner.Admin") || (IsDeviceOperatorOnly && module.Equals("autopilot", StringComparison.OrdinalIgnoreCase))
        : module == "change-requests" ? MayRequestChanges && CustomerRoles.IsKnown(Roles)
        : CustomerRoles.CanView(Roles, module);

    /// <summary>The role includes the area and the module is on for the customer. Partner staff work independently of the customer's modules.</summary>
    public bool CanOpen(string module) => RoleIncludes(module) &&
        (IsPartnerUser || AllowedModules.Contains(module, StringComparer.OrdinalIgnoreCase));

    private bool HasRole(string name) => Roles.Contains(name, StringComparer.OrdinalIgnoreCase);
}

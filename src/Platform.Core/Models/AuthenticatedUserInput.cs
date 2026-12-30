namespace Platform.Core.Models;

public class AuthenticatedUserInput
{
    public string EntraOid { get; init; } = string.Empty;
    public string TenantId { get; init; } = string.Empty;
    public bool FreshStaffSignIn { get; init; }
    public string LoginTenantId { get; init; } = string.Empty;
    public IReadOnlyList<string> AccountClaims { get; init; } = [];
    public IReadOnlyList<string> IdentityProviders { get; init; } = [];
    public string DisplayName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string? ContactEmail { get; init; }
    public IReadOnlyCollection<string> TokenRoles { get; init; } = Array.Empty<string>();
}

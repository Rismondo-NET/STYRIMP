using Platform.Core.Models;

namespace Platform.Core.Modules.CustomerIdentity;

public enum IdentityState { Pending, Approved, Suspended, Revoked, Rejected }
public enum IdentityChange { Approve, Reject, ChangeRole, Suspend, Reactivate, Revoke, AllowRequest, ReturnToGuest }

/// <summary>What the database says at the time of one request.</summary>
public sealed record AccessFacts(IdentityState State, string? Role, bool HasUser, bool SameTenant, bool CustomerActive, bool SignInEnabled, bool Hold)
{
    public bool MayRequestChanges { get; init; }
    public Guid CustomerId { get; init; }
    public Guid? UserId { get; init; }
    public string DisplayName { get; init; } = "";
    public string Email { get; init; } = "";
    public string[] Modules { get; init; } = [];
}

public static class IdentityStates
{
    public const int MaxPending = 200;

    /// <summary>The state after a change, or null when the change is not allowed from here.</summary>
    public static IdentityState? After(IdentityState state, IdentityChange change) => (state, change) switch
    {
        (IdentityState.Pending, IdentityChange.Approve) => IdentityState.Approved,
        (IdentityState.Pending, IdentityChange.Reject) => IdentityState.Rejected,
        (IdentityState.Approved, IdentityChange.ChangeRole) => IdentityState.Approved,
        (IdentityState.Approved, IdentityChange.Suspend) => IdentityState.Suspended,
        (IdentityState.Suspended, IdentityChange.Reactivate) => IdentityState.Approved,
        (IdentityState.Approved or IdentityState.Suspended, IdentityChange.Revoke) => IdentityState.Revoked,
        (IdentityState.Revoked or IdentityState.Rejected, IdentityChange.AllowRequest) => IdentityState.Pending,
        // Opens the earlier guest sign-in again, so only for someone who has access now. A suspended, revoked or rejected
        // person needs a new approval first. Whoever saves the change checks that the person was a guest.
        (IdentityState.Approved, IdentityChange.ReturnToGuest) => IdentityState.Revoked,
        _ => null
    };

    /// <summary>The one role of a request, or null for no access. Only an approved person of an open customer has one.</summary>
    public static string? RoleOf(AccessFacts facts) =>
        facts is { State: IdentityState.Approved, HasUser: true, SameTenant: true, CustomerActive: true, SignInEnabled: true, Hold: false }
        && IsAssignable(facts.Role) ? facts.Role : null;

    /// <summary>Exact spelling only, so nothing but a customer role can ever be stored or granted.</summary>
    public static bool IsAssignable(string? role) => CustomerRoles.All.Contains(role, StringComparer.Ordinal);
}

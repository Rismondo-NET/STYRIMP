namespace Platform.Core.Modules.M365;

/// <summary>
/// What STYRIMP may read in a customer's Microsoft 365 tenant before a change. Reads only: this interface has no
/// write method and must never get one. Every method names the tenant it reads, and every answer says which tenant it
/// came from so the caller can refuse an answer that belongs to another customer.
/// </summary>
/// <remarks>
/// An implementation throws <see cref="M365ProviderException"/> when it cannot give a complete answer, including a
/// paged read that stopped early. A null field or list means the provider could not say; the preview treats that as
/// unknown and refuses. Never put raw provider text in an exception.
/// </remarks>
public interface IM365Provider
{
    /// <summary>The object ID of the user that holds the address, or null when no user does. Never <see cref="Guid.Empty"/>.</summary>
    Task<M365Read<Guid?>> FindUserAsync(string tenantId, string address, CancellationToken cancellationToken);

    /// <summary>
    /// Whether any object of the directory holds the address, not only a user: also a group, a contact or any other
    /// recipient, under any of its addresses. A real provider must cover all of them, or answer Unknown.
    /// </summary>
    Task<M365Read<M365AddressUse>> CheckAddressAsync(string tenantId, string address, CancellationToken cancellationToken);

    Task<M365Read<M365UserState>> GetUserStateAsync(string tenantId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Names of the directory roles assigned directly to the user (not through a group).</summary>
    Task<M365Read<IReadOnlyList<string>?>> GetDirectRolesAsync(string tenantId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Names of the role-assignable groups the user belongs to.</summary>
    Task<M365Read<IReadOnlyList<string>?>> GetRoleAssignableGroupsAsync(string tenantId, Guid userId, CancellationToken cancellationToken);

    Task<M365Read<IReadOnlyList<M365Sku>?>> GetSkusAsync(string tenantId, CancellationToken cancellationToken);

    Task<M365Read<IReadOnlyList<M365LicenseAssignment>?>> GetLicenseAssignmentsAsync(string tenantId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Names of the domains of the tenant that Microsoft lists as verified.</summary>
    Task<M365Read<IReadOnlyList<string>?>> GetVerifiedDomainsAsync(string tenantId, CancellationToken cancellationToken);
}

/// <summary>An answer together with the tenant it was read from.</summary>
public sealed record M365Read<T>(string TenantId, T Value);

public enum M365AddressUse { Unknown = 0, Free, InUse }

/// <summary>Anything Microsoft reports besides member or guest is Unknown. The provider does the mapping.</summary>
public enum M365UserType { Unknown = 0, Member, Guest }

/// <summary>Anything Microsoft reports besides these statuses is Unknown. The provider does the mapping.</summary>
public enum M365SkuStatus { Unknown = 0, Enabled, Warning, Suspended, Deleted, LockedOut }

/// <summary>
/// Null means that the provider could not say. A user without a usage location has an empty or null one.
/// <c>OnPremisesSynced</c>: Graph documents a null <c>onPremisesSyncEnabled</c> as "never synced". The real provider must
/// therefore request the property explicitly, map a returned null to false and a missing property to null (unknown).
/// </summary>
public sealed record M365UserState(bool? AccountEnabled, string? UsageLocation, bool? OnPremisesSynced, M365UserType UserType)
{
    // Optional evidence for reconciling creation. An address lookup alone may have matched an alias.
    public string? UserPrincipalName { get; init; }
    public string? DisplayName { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>One subscribed SKU as the tenant reports it. Warning and suspended units are read but never count as free.</summary>
public sealed record M365Sku(Guid SkuId, string PartNumber, string? DisplayName, M365SkuStatus Status,
    int? Enabled, int? Warning, int? Suspended, int? Consumed)
{
    public M365SkuTarget AppliesTo { get; init; }
    public IReadOnlyList<string>? SubscriptionIds { get; init; }
    public int? LockedOut { get; init; }
    // Only when independently known. A SKU can span subscriptions, including trials.
    public bool? IsTrial { get; init; }

    public string Label => string.IsNullOrWhiteSpace(DisplayName) ? PartNumber : DisplayName;
}

/// <summary>A license of the user. It is direct when no group assigned it.</summary>
public sealed record M365LicenseAssignment(Guid SkuId, Guid? AssignedByGroup, string? State, string? Error)
{
    public bool Direct => AssignedByGroup is null;
}

public enum M365FaultKind { Timeout, Throttled, Forbidden, ConsentMissing, SessionEnded }

public sealed class M365ProviderException(M365FaultKind kind, TimeSpan? retryAfter = null)
    : Exception($"Microsoft 365 read failed: {kind}.")
{
    public M365FaultKind Kind { get; } = kind;

    /// <summary>The wait Microsoft asked for, when Kind is Throttled.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

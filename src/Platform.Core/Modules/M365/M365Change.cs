namespace Platform.Core.Modules.M365;

/// <summary>
/// The changes STYRIMP could make in a customer's Microsoft 365 tenant. There is no real implementation: nothing in the
/// product registers or calls one. No method can buy, add or return seats, and none may be added.
/// </summary>
/// <remarks>
/// A method returns only when Microsoft confirmed the change. Otherwise it throws <see cref="M365WriteException"/>,
/// which says whether the change certainly did not happen. Never put raw provider text or a password in an exception.
/// </remarks>
public interface IM365Writer
{
    Task<M365Written> AssignLicenseAsync(string tenantId, Guid userId, Guid skuId, CancellationToken cancellationToken);
    Task<M365Written> RemoveLicenseAsync(string tenantId, Guid userId, Guid skuId, CancellationToken cancellationToken);
    Task<M365Written> SetAccountEnabledAsync(string tenantId, Guid userId, bool enabled, CancellationToken cancellationToken);
    Task<M365Written> RevokeSessionsAsync(string tenantId, Guid userId, CancellationToken cancellationToken);
    Task<M365Written> CreateUserAsync(string tenantId, M365NewUser user, CancellationToken cancellationToken);
}

/// <summary>A confirmed change, the tenant that confirmed it and, for a new user, the object ID.</summary>
public sealed record M365Written(string TenantId, Guid? ObjectId = null, string? RequestId = null);

/// <summary>The initial password must be changed at the first sign-in. It never appears in text output of this record.</summary>
public sealed record M365NewUser(string Address, string DisplayName, string InitialPassword)
{
    public override string ToString() => $"{nameof(M365NewUser)} {{ Address = {Address} }}";
}

/// <summary>Only <c>Unconfirmed</c> leaves open whether the change happened. It must be read back and never repeated blindly.</summary>
public enum M365WriteFault { Unconfirmed = 0, Throttled, Forbidden, ConsentMissing, NoFreeSeat, Rejected }

public sealed class M365WriteException(M365WriteFault fault, TimeSpan? retryAfter = null)
    : Exception($"Microsoft 365 change failed: {fault}.")
{
    public M365WriteFault Fault { get; } = fault;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>What a read after the change shows. <c>Unknown</c> covers a failed, incomplete or contradictory read.</summary>
public enum M365ReadBack { Unknown = 0, Done, NotDone }

/// <summary>
/// One kind of change. The runner owns order, freshness, duplicates, the journal and results. A change knows only how to
/// check, make and confirm its own kind. <c>SendAsync</c> is called at most once per execution.
/// </summary>
public interface IM365Change
{
    string Kind { get; }

    /// <summary>A fresh read-only check. The runner compares it with the approved preview before sending.</summary>
    Task<M365PreviewSnapshot> CheckAsync(M365PreviewRequest request, CancellationToken cancellationToken);

    Task<M365Written> SendAsync(M365PreviewRequest request, M365PreviewSnapshot check, CancellationToken cancellationToken);

    /// <summary>Reads whether the change is in place. <paramref name="sentAt"/> is when sending began.</summary>
    Task<M365ReadBack> ReadBackAsync(M365PreviewRequest request, M365PreviewSnapshot check, DateTimeOffset sentAt, CancellationToken cancellationToken);
}

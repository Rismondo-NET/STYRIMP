using System.Text.Json.Serialization;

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
public sealed record M365Written(string TenantId, Guid? ObjectId = null, string? RequestId = null)
{
    // The primary write succeeded. Never retry a block because its second step was not confirmed.
    public bool RevocationUnconfirmed { get; init; }
    public string? Warning => RevocationUnconfirmed ? BlockSignInChange.RevocationWarning : null;

    // Only the immediate caller receives this handle. Never journal it or reconstruct it on readback.
    [JsonIgnore] public M365OneTimePassword? InitialPassword { get; internal init; }
}

/// <summary>The writer takes the initial password once and must require a change at the first sign-in.</summary>
public sealed class M365NewUser(string address, string displayName, string initialPassword)
{
    public string Address { get; } = address;
    public string DisplayName { get; } = displayName;
    public bool ForceChangePasswordNextSignIn => true;
    [JsonIgnore] public M365OneTimePassword InitialPassword { get; } = new(initialPassword);
}

/// <summary>Separate handles for the writer and the confirmed handover. No readable property for structured logging.</summary>
public sealed class M365OneTimePassword
{
    private readonly object gate = new();
    private string? value;

    internal M365OneTimePassword(string password) => value = password;

    public string? Take()
    {
        lock (gate)
        {
            var password = value;
            value = null;
            return password;
        }
    }

    public override string ToString() => "[redacted]";
}

/// <summary>Only <c>Unconfirmed</c> leaves open whether the change happened. It must be read back and never repeated blindly.</summary>
public enum M365WriteFault { Unconfirmed = 0, Throttled, Forbidden, ConsentMissing, NoFreeSeat, Rejected }

public sealed class M365WriteException : Exception
{
    public M365WriteException(M365WriteFault fault, TimeSpan? retryAfter = null)
        : base($"Microsoft 365 change failed: {fault}.") => (Fault, RetryAfter) = (fault, retryAfter);

    private M365WriteException() : base(CreateUserChange.PasswordLostMessage) => Fault = M365WriteFault.Unconfirmed;

    internal static M365WriteException UnconfirmedCreation() => new();

    public M365WriteFault Fault { get; }
    public TimeSpan? RetryAfter { get; }
}

/// <summary>What a read after the change shows. <c>Unknown</c> covers a failed, incomplete or contradictory read.</summary>
public enum M365ReadBack { Unknown = 0, Done, NotDone, BlockedRevocationUnconfirmed }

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

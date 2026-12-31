using Platform.Core.Modules.M365;

namespace Platform.Tests;

internal sealed class FakeM365UserWriter : IM365Writer
{
    internal List<(string TenantId, Guid? UserId, string Action)> Calls { get; } = [];
    internal Func<M365Written>? AccountAnswer { get; init; }
    internal Func<M365Written>? RevokeAnswer { get; init; }
    internal Func<M365NewUser, M365Written>? CreateAnswer { get; init; }

    public Task<M365Written> SetAccountEnabledAsync(string tenantId, Guid userId, bool enabled, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add((tenantId, userId, enabled ? "enable" : "disable"));
        return Task.FromResult(AccountAnswer?.Invoke() ?? new(tenantId, userId));
    }

    public Task<M365Written> RevokeSessionsAsync(string tenantId, Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add((tenantId, userId, "revoke"));
        return Task.FromResult(RevokeAnswer?.Invoke() ?? new(tenantId, userId));
    }

    public Task<M365Written> CreateUserAsync(string tenantId, M365NewUser user, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add((tenantId, null, "create"));
        return Task.FromResult(CreateAnswer?.Invoke(user) ?? new(tenantId, Guid.NewGuid()));
    }

    public Task<M365Written> AssignLicenseAsync(string tenantId, Guid userId, Guid skuId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("User changes cannot assign licenses.");

    public Task<M365Written> RemoveLicenseAsync(string tenantId, Guid userId, Guid skuId, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("User changes cannot remove licenses.");
}

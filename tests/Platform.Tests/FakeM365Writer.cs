using Platform.Core.Modules.M365;

namespace Platform.Tests;

public enum FakeWriteFault
{
    None, TimeoutBeforeCommit, TimeoutAfterCommit, Throttled, Forbidden, ConsentMissing, NoFreeSeat, Rejected, WrongTenant
}

/// <summary>One script entry per send. A lost acknowledgement leaves the changed tenant visible to read-back.</summary>
public sealed class FakeM365Writer(FakeM365Provider provider) : IM365Writer, IM365AssignmentHistory
{
    private readonly Queue<FakeWriteFault> faults = [];
    private readonly Dictionary<Guid, M365LicenseAssignment> originals = [];
    public List<string> Calls { get; } = [];
    public Func<Task>? BeforeCommit { get; set; }
    public Action? AfterCommit { get; set; }
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(42);

    public void Script(params FakeWriteFault[] script)
    {
        foreach (var fault in script) faults.Enqueue(fault);
    }

    public Task<M365Written> AssignLicenseAsync(string tenantId, Guid userId, Guid skuId, CancellationToken cancellationToken) =>
        SendAsync("assign_license", tenantId, cancellationToken, receipt =>
        {
            var user = provider.CurrentUser(tenantId, userId);
            if (user.Assignments is not { } assignments || assignments.Any(a => a.SkuId == skuId))
                throw new M365WriteException(M365WriteFault.Rejected);
            provider.UpdateSku(tenantId, skuId, sku =>
                sku.Consumed >= 0 && sku.Enabled > sku.Consumed
                    ? sku with { Consumed = sku.Consumed + 1 }
                    : throw new M365WriteException(M365WriteFault.NoFreeSeat));
            var direct = new M365LicenseAssignment(skuId, null, "Active", null);
            originals.Add(receipt, direct);
            provider.ReplaceUser(tenantId, user with { Assignments = [.. assignments, direct] });
            return null;
        });

    public bool IsCurrentDirectAssignment(string tenantId, Guid userId, Guid skuId, Guid providerRequestId) =>
        originals.TryGetValue(providerRequestId, out var original) && original.SkuId == skuId &&
        provider.CurrentUser(tenantId, userId).Assignments?.Any(a => ReferenceEquals(a, original)) == true;

    public Task<M365Written> RemoveLicenseAsync(string tenantId, Guid userId, Guid skuId, CancellationToken cancellationToken) =>
        SendAsync("remove_license", tenantId, cancellationToken, _ =>
        {
            var user = provider.CurrentUser(tenantId, userId);
            if (user.Assignments is not { } assignments || !assignments.Any(a => a.SkuId == skuId && a.Direct))
                throw new M365WriteException(M365WriteFault.Rejected);
            var remaining = assignments.Where(a => a.SkuId != skuId || !a.Direct).ToArray();
            if (!remaining.Any(a => a.SkuId == skuId))
                provider.UpdateSku(tenantId, skuId, sku => sku.Consumed > 0 ? sku with { Consumed = sku.Consumed - 1 } : sku);
            provider.ReplaceUser(tenantId, user with { Assignments = remaining });
            return null;
        });

    public Task<M365Written> SetAccountEnabledAsync(string tenantId, Guid userId, bool enabled, CancellationToken cancellationToken) =>
        SendAsync("set_account_enabled", tenantId, cancellationToken, _ =>
        {
            provider.ReplaceUser(tenantId, provider.CurrentUser(tenantId, userId) with { AccountEnabled = enabled });
            return null;
        });

    public Task<M365Written> RevokeSessionsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        SendAsync("revoke_sessions", tenantId, cancellationToken, _ =>
        {
            provider.CurrentUser(tenantId, userId);
            return null;
        });

    public Task<M365Written> CreateUserAsync(string tenantId, M365NewUser user, CancellationToken cancellationToken) =>
        SendAsync("create_user", tenantId, cancellationToken, _ =>
        {
            var id = Guid.NewGuid();
            provider.AddUser(tenantId, new(id, user.Address));
            return id;
        });

    private async Task<M365Written> SendAsync(string kind, string tenantId, CancellationToken token, Func<Guid, Guid?> commit)
    {
        token.ThrowIfCancellationRequested();
        Calls.Add(kind);
        var fault = faults.Count == 0 ? FakeWriteFault.None : faults.Dequeue();
        if (BeforeCommit is not null) await BeforeCommit();
        token.ThrowIfCancellationRequested();
        switch (fault)
        {
            case FakeWriteFault.TimeoutBeforeCommit: throw new M365WriteException(M365WriteFault.Unconfirmed);
            case FakeWriteFault.Throttled: throw new M365WriteException(M365WriteFault.Throttled, RetryAfter);
            case FakeWriteFault.Forbidden: throw new M365WriteException(M365WriteFault.Forbidden);
            case FakeWriteFault.ConsentMissing: throw new M365WriteException(M365WriteFault.ConsentMissing);
            case FakeWriteFault.NoFreeSeat: throw new M365WriteException(M365WriteFault.NoFreeSeat);
            case FakeWriteFault.Rejected: throw new M365WriteException(M365WriteFault.Rejected);
            case FakeWriteFault.WrongTenant: return new(Guid.NewGuid().ToString("D"));
        }

        var receipt = Guid.NewGuid();
        var id = commit(receipt);
        AfterCommit?.Invoke();
        if (fault == FakeWriteFault.TimeoutAfterCommit) throw new M365WriteException(M365WriteFault.Unconfirmed);
        return new(tenantId, id, receipt.ToString("D"));
    }
}

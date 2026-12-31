using Platform.Core.Modules.M365;

namespace Platform.Tests;

public enum FakeOperation { Any, FindUser, Address, UserState, Roles, Groups, Skus, Assignments, Domains }

/// <summary>A healthy, enabled, cloud-only user without roles, groups or licenses. Set null to make a field unknown.</summary>
public sealed record FakeUser(Guid Id, string Address)
{
    public string? UserPrincipalName { get; init; }
    public string? DisplayName { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public bool? AccountEnabled { get; init; } = true;
    public string? UsageLocation { get; init; } = "US";
    public bool? Synced { get; init; } = false;
    public M365UserType Type { get; init; } = M365UserType.Member;
    public string[]? Roles { get; init; } = [];
    public string[]? Groups { get; init; } = [];
    public M365LicenseAssignment[]? Assignments { get; init; } = [];
}

public sealed record FakeCall(string TenantId, FakeOperation Operation);

/// <summary>
/// An in-memory Microsoft 365 provider for tests. It has no network, only reads, and one separate set of data per tenant.
/// Faults are scripted per tenant and operation and are used up as they fire.
/// </summary>
public sealed class FakeM365Provider : IM365Provider
{
    private sealed class FakeTenant
    {
        // A user or another object (group, contact) that holds an address. Hidden entries show up after some lookups.
        public readonly List<Entry> Entries = [];
        public readonly List<M365Sku> Skus = [];
        public readonly List<string> Domains = [];
        public bool SkusUnknown, DomainsUnknown, AddressUnknown;
    }

    private sealed class Entry(string address, FakeUser? user, int hidden)
    {
        public readonly string Address = address;
        public FakeUser? User = user;
        public int Hidden = hidden;

        /// <summary>True when a lookup for this address sees the entry now. A hidden entry counts down instead.</summary>
        public bool Sees(string address, bool usersOnly)
        {
            if (!string.Equals(Address, address, StringComparison.OrdinalIgnoreCase) || (usersOnly && User is null)) return false;
            if (Hidden > 0) { Hidden--; return false; }
            return true;
        }
    }

    private sealed record Fault(string TenantId, FakeOperation Operation, M365FaultKind Kind, TimeSpan? RetryAfter, int Remaining);

    private readonly Dictionary<string, FakeTenant> tenants = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Fault> faults = [];
    private readonly List<(string TenantId, FakeOperation Operation, string From)> wrongTenant = [];
    private (CancellationTokenSource Source, int Calls)? cancelAfter;

    public List<FakeCall> Calls { get; } = [];

    public FakeM365Provider AddTenant(string tenantId, params string[] verifiedDomains)
    {
        var tenant = new FakeTenant();
        tenant.Domains.AddRange(verifiedDomains);
        tenants.Add(tenantId, tenant);
        return this;
    }

    /// <param name="visibleAfterReads">
    /// Address lookups that still answer "not found" before the user shows up, like a new object that another replica
    /// does not know yet (404 after creation).
    /// </param>
    public FakeM365Provider AddUser(string tenantId, FakeUser user, int visibleAfterReads = 0)
    {
        Tenant(tenantId).Entries.Add(new(user.Address, user, visibleAfterReads));
        return this;
    }

    /// <summary>
    /// Another object (a group, say) already holds the address, from the <paramref name="appearsAfterReads"/>-th lookup on.
    /// Only the address check sees it, as a user lookup would not.
    /// </summary>
    public FakeM365Provider ScriptDuplicateAddress(string tenantId, string address, int appearsAfterReads = 0)
    {
        Tenant(tenantId).Entries.Add(new(address, null, appearsAfterReads));
        return this;
    }

    public FakeM365Provider AddSku(string tenantId, M365Sku sku)
    {
        Tenant(tenantId).Skus.Add(sku);
        return this;
    }

    /// <summary>The next <paramref name="times"/> matching reads of the tenant throw this fault.</summary>
    public FakeM365Provider ScriptFault(string tenantId, M365FaultKind kind, FakeOperation operation = FakeOperation.Any,
        TimeSpan? retryAfter = null, int times = 1)
    {
        faults.Add(new(tenantId, operation, kind, retryAfter, times));
        return this;
    }

    public FakeM365Provider ScriptTimeout(string tenantId, FakeOperation operation = FakeOperation.Any) =>
        ScriptFault(tenantId, M365FaultKind.Timeout, operation);

    public FakeM365Provider ScriptTooManyRequests(string tenantId, TimeSpan retryAfter, FakeOperation operation = FakeOperation.Any) =>
        ScriptFault(tenantId, M365FaultKind.Throttled, operation, retryAfter);

    public FakeM365Provider ScriptForbidden(string tenantId, FakeOperation operation = FakeOperation.Any) =>
        ScriptFault(tenantId, M365FaultKind.Forbidden, operation);

    public FakeM365Provider ScriptMissingConsent(string tenantId, FakeOperation operation = FakeOperation.Any) =>
        ScriptFault(tenantId, M365FaultKind.ConsentMissing, operation);

    /// <summary>A broken provider: the answers of the operation claim to come from another tenant.</summary>
    public FakeM365Provider ScriptAnswersFrom(string tenantId, string otherTenantId, FakeOperation operation = FakeOperation.Any)
    {
        wrongTenant.Add((tenantId, operation, otherTenantId));
        return this;
    }

    /// <summary>Cancels the source once this many reads have been made. The read that made it still answers.</summary>
    public FakeM365Provider ScriptCancelAfter(CancellationTokenSource source, int calls)
    {
        cancelAfter = (source, calls);
        return this;
    }

    /// <summary>The provider cannot say: the list of SKUs, of verified domains, or whether an address is free.</summary>
    public FakeM365Provider ScriptUnknown(string tenantId, FakeOperation operation)
    {
        if (operation == FakeOperation.Skus) Tenant(tenantId).SkusUnknown = true;
        else if (operation == FakeOperation.Domains) Tenant(tenantId).DomainsUnknown = true;
        else if (operation == FakeOperation.Address) Tenant(tenantId).AddressUnknown = true;
        else throw new ArgumentOutOfRangeException(nameof(operation));
        return this;
    }

    public Task<M365Read<Guid?>> FindUserAsync(string tenantId, string address, CancellationToken cancellationToken) =>
        Run<Guid?>(tenantId, FakeOperation.FindUser, cancellationToken,
            t => t.Entries.FirstOrDefault(e => e.Sees(address, usersOnly: true))?.User?.Id);

    public Task<M365Read<M365AddressUse>> CheckAddressAsync(string tenantId, string address, CancellationToken cancellationToken) =>
        Run(tenantId, FakeOperation.Address, cancellationToken, t => t.AddressUnknown ? M365AddressUse.Unknown :
            t.Entries.Any(e => e.Sees(address, usersOnly: false)) ? M365AddressUse.InUse : M365AddressUse.Free);

    public Task<M365Read<M365UserState>> GetUserStateAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run(tenantId, FakeOperation.UserState, cancellationToken, t =>
        {
            var user = User(t, userId);
            return new M365UserState(user.AccountEnabled, user.UsageLocation, user.Synced, user.Type)
            {
                UserPrincipalName = user.UserPrincipalName, DisplayName = user.DisplayName, CreatedAt = user.CreatedAt
            };
        });

    public Task<M365Read<IReadOnlyList<string>?>> GetDirectRolesAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<string>?>(tenantId, FakeOperation.Roles, cancellationToken, t => User(t, userId).Roles);

    public Task<M365Read<IReadOnlyList<string>?>> GetRoleAssignableGroupsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<string>?>(tenantId, FakeOperation.Groups, cancellationToken, t => User(t, userId).Groups);

    public Task<M365Read<IReadOnlyList<M365Sku>?>> GetSkusAsync(string tenantId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<M365Sku>?>(tenantId, FakeOperation.Skus, cancellationToken, t => t.SkusUnknown ? null : t.Skus.ToArray());

    public Task<M365Read<IReadOnlyList<M365LicenseAssignment>?>> GetLicenseAssignmentsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<M365LicenseAssignment>?>(tenantId, FakeOperation.Assignments, cancellationToken, t => User(t, userId).Assignments);

    public Task<M365Read<IReadOnlyList<string>?>> GetVerifiedDomainsAsync(string tenantId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<string>?>(tenantId, FakeOperation.Domains, cancellationToken, t => t.DomainsUnknown ? null : t.Domains.ToArray());

    // Test setup and commits by the separate fake writer. These make no scripted provider reads.
    internal FakeUser CurrentUser(string tenantId, Guid id) => User(Tenant(tenantId), id);

    internal void ReplaceUser(string tenantId, FakeUser user) =>
        Tenant(tenantId).Entries.Single(e => e.User?.Id == user.Id).User = user;

    internal void UpdateSku(string tenantId, Guid skuId, Func<M365Sku, M365Sku> update)
    {
        var skus = Tenant(tenantId).Skus;
        var sku = skus.Single(x => x.SkuId == skuId);
        skus[skus.IndexOf(sku)] = update(sku);
    }

    private FakeTenant Tenant(string tenantId)
    {
        if (!tenants.TryGetValue(tenantId, out var tenant)) throw new InvalidOperationException("The test did not add this tenant.");
        return tenant;
    }

    // Users that the test hid are still users of the tenant for reads by object ID: the caller only has the ID from a lookup.
    private static FakeUser User(FakeTenant tenant, Guid id) =>
        tenant.Entries.Select(x => x.User).SingleOrDefault(x => x?.Id == id) ?? throw new InvalidOperationException("The preview read a user it never found.");

    private Task<M365Read<T>> Run<T>(string tenantId, FakeOperation operation, CancellationToken cancellationToken, Func<FakeTenant, T> read)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(new(tenantId, operation));
        var tenant = Tenant(tenantId);
        var fault = faults.FirstOrDefault(f => f.Remaining > 0 && string.Equals(f.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) &&
            (f.Operation == FakeOperation.Any || f.Operation == operation));
        if (fault is not null)
        {
            faults[faults.IndexOf(fault)] = fault with { Remaining = fault.Remaining - 1 };
            throw new M365ProviderException(fault.Kind, fault.RetryAfter);
        }
        var value = read(tenant);
        if (cancelAfter is { } c && Calls.Count >= c.Calls) c.Source.Cancel();
        var from = wrongTenant.FirstOrDefault(w => string.Equals(w.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) &&
            (w.Operation == FakeOperation.Any || w.Operation == operation)).From ?? tenantId;
        return Task.FromResult(new M365Read<T>(from, value));
    }
}

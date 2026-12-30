using Platform.Core.Modules.M365;

namespace Platform.Tests;

public enum FakeOperation { Any, FindUser, UserState, Roles, Groups, Skus, Assignments, Domains }

/// <summary>A healthy, enabled, cloud-only user without roles, groups or licenses. Set null to make a field unknown.</summary>
public sealed record FakeUser(Guid Id, string Address)
{
    public bool? AccountEnabled { get; init; } = true;
    public string? UsageLocation { get; init; } = "US";
    public bool? Synced { get; init; } = false;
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
        public readonly List<(FakeUser User, int HiddenReads)> Users = [];
        public readonly List<M365Sku> Skus = [];
        public readonly List<string> Domains = [];
        public bool SkusUnknown, DomainsUnknown;
    }

    private sealed record Fault(string TenantId, FakeOperation Operation, M365FaultKind Kind, TimeSpan? RetryAfter, int Remaining);

    private readonly Dictionary<string, FakeTenant> tenants = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Fault> faults = [];
    private readonly Dictionary<string, string> wrongTenant = new(StringComparer.OrdinalIgnoreCase);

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
        Tenant(tenantId).Users.Add((user, visibleAfterReads));
        return this;
    }

    /// <summary>The address already belongs to somebody else from the <paramref name="appearsAfterReads"/>-th lookup on.</summary>
    public FakeM365Provider ScriptDuplicateAddress(string tenantId, string address, Guid holder, int appearsAfterReads = 0) =>
        AddUser(tenantId, new FakeUser(holder, address), appearsAfterReads);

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

    /// <summary>A broken provider: every answer for the tenant claims to come from another tenant.</summary>
    public FakeM365Provider ScriptAnswersFrom(string tenantId, string otherTenantId)
    {
        wrongTenant[tenantId] = otherTenantId;
        return this;
    }

    /// <summary>The provider cannot say (null): the list of SKUs or of verified domains.</summary>
    public FakeM365Provider ScriptUnknown(string tenantId, FakeOperation operation)
    {
        if (operation == FakeOperation.Skus) Tenant(tenantId).SkusUnknown = true;
        else if (operation == FakeOperation.Domains) Tenant(tenantId).DomainsUnknown = true;
        else throw new ArgumentOutOfRangeException(nameof(operation));
        return this;
    }

    public Task<M365Read<Guid?>> FindUserAsync(string tenantId, string address, CancellationToken cancellationToken) =>
        Run<Guid?>(tenantId, FakeOperation.FindUser, t =>
        {
            for (var i = 0; i < t.Users.Count; i++)
            {
                var (user, hidden) = t.Users[i];
                if (!string.Equals(user.Address, address, StringComparison.OrdinalIgnoreCase)) continue;
                if (hidden > 0)
                {
                    t.Users[i] = (user, hidden - 1);
                    continue;
                }
                return user.Id;
            }
            return null;
        });

    public Task<M365Read<M365UserState>> GetUserStateAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run(tenantId, FakeOperation.UserState, t =>
        {
            var user = User(t, userId);
            return new M365UserState(user.AccountEnabled, user.UsageLocation, user.Synced);
        });

    public Task<M365Read<IReadOnlyList<string>?>> GetDirectRolesAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<string>?>(tenantId, FakeOperation.Roles, t => User(t, userId).Roles);

    public Task<M365Read<IReadOnlyList<string>?>> GetRoleAssignableGroupsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<string>?>(tenantId, FakeOperation.Groups, t => User(t, userId).Groups);

    public Task<M365Read<IReadOnlyList<M365Sku>?>> GetSkusAsync(string tenantId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<M365Sku>?>(tenantId, FakeOperation.Skus, t => t.SkusUnknown ? null : t.Skus.ToArray());

    public Task<M365Read<IReadOnlyList<M365LicenseAssignment>?>> GetLicenseAssignmentsAsync(string tenantId, Guid userId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<M365LicenseAssignment>?>(tenantId, FakeOperation.Assignments, t => User(t, userId).Assignments);

    public Task<M365Read<IReadOnlyList<string>?>> GetVerifiedDomainsAsync(string tenantId, CancellationToken cancellationToken) =>
        Run<IReadOnlyList<string>?>(tenantId, FakeOperation.Domains, t => t.DomainsUnknown ? null : t.Domains.ToArray());

    private FakeTenant Tenant(string tenantId)
    {
        if (!tenants.TryGetValue(tenantId, out var tenant)) throw new InvalidOperationException("The test did not add this tenant.");
        return tenant;
    }

    // Users that the test hid are still users of the tenant for reads by object ID: the caller only has the ID from a lookup.
    private static FakeUser User(FakeTenant tenant, Guid id) =>
        tenant.Users.Select(x => x.User).SingleOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("The preview read a user it never found.");

    private Task<M365Read<T>> Run<T>(string tenantId, FakeOperation operation, Func<FakeTenant, T> read)
    {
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
        return Task.FromResult(new M365Read<T>(wrongTenant.GetValueOrDefault(tenantId, tenantId), value));
    }
}

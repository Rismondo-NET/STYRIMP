using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Platform.Core.Modules.Customers;

namespace Platform.Core.Modules.M365;

/// <summary>
/// What to preview. <c>TenantId</c> is the customer's Entra tenant, resolved by the caller from the customer record.
/// <c>RequesterObjectId</c> is the signed-in staff member's object ID in that tenant (disable_user only).
/// <c>ApprovedAdminObjectIds</c> are the object IDs of the customer's approved STYRIMP administrators in that tenant,
/// or null when unknown (disable_user only).
/// </summary>
public sealed record M365PreviewRequest(Guid CustomerId, string TenantId, string Kind, string TargetAddress,
    Guid? SkuId = null, Guid? RequesterObjectId = null, IReadOnlyList<Guid>? ApprovedAdminObjectIds = null);

/// <summary>A reason not to run. <c>Code</c> is stable and machine readable, <c>Message</c> is for people.</summary>
public sealed record M365Refusal(string Code, string Message);

public sealed record M365PreviewComparison(bool DiffersMaterially, bool FirstIsStale, bool SafeToRun);

/// <summary>
/// The result of one preview. The hash covers the customer, tenant, kind, target, decision and the facts the decision
/// rests on, in a fixed order. It does not cover the read time, the wording or the wait that Microsoft asked for.
/// </summary>
public sealed record M365PreviewSnapshot(Guid CustomerId, string TenantId, string Kind, string TargetAddress,
    DateTimeOffset ReadAt, bool Allowed, IReadOnlyList<M365Refusal> Refusals, string? Impact,
    IReadOnlyDictionary<string, string> Facts, string Hash)
{
    /// <summary>A snapshot older than this is not used to run a change.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>True when the stored hash still matches the content, so an edited stored snapshot is detected.</summary>
    public bool IsIntact => string.Equals(Hash,
        M365PreviewService.ComputeHash(CustomerId, TenantId, Kind, TargetAddress, Allowed, Refusals, Facts), StringComparison.Ordinal);

    /// <summary>Whether a later preview of the same change differs materially, and whether the first is too old to rely on.</summary>
    public static M365PreviewComparison Compare(M365PreviewSnapshot first, M365PreviewSnapshot later, DateTimeOffset now)
    {
        var differs = !first.IsIntact || !later.IsIntact || !string.Equals(first.Hash, later.Hash, StringComparison.Ordinal);
        var age = now - first.ReadAt;
        // A read time in the future cannot be trusted either.
        var stale = age > MaxAge || age < TimeSpan.Zero;
        return new(differs, stale, !differs && !stale && first.Allowed && later.Allowed);
    }
}

/// <summary>
/// Read-only eligibility check and impact text for assign_license, disable_user and create_user. It keeps no state between
/// calls: every preview reads the one tenant it was asked about and refuses answers from any other tenant. Missing or
/// unreadable data refuses with its own reason; it is never assumed to be fine.
/// </summary>
public sealed class M365PreviewService(IM365Provider provider, TimeProvider? clock = null)
{
    private const string HashVersion = "m365-preview-1";
    private static readonly string[] Kinds = ["assign_license", "disable_user", "create_user"];

    public async Task<M365PreviewSnapshot> PreviewAsync(M365PreviewRequest request, CancellationToken cancellationToken)
    {
        // The oldest moment the data can come from, so the age check never flatters a slow read.
        var readAt = (clock ?? TimeProvider.System).GetUtcNow();
        var address = request.TargetAddress;
        var tenantOk = Guid.TryParse(request.TenantId, out var tenant) && tenant != Guid.Empty;
        var state = new Evaluation(tenantOk ? tenant.ToString("D") : request.TenantId.Trim().ToLowerInvariant(), cancellationToken);

        if (!Kinds.Contains(request.Kind, StringComparer.Ordinal))
            state.Refuse("kind_not_supported", "STYRIMP cannot preview this kind of change yet.");
        if (!tenantOk) state.Refuse("tenant_invalid", "The customer's Microsoft 365 tenant is not known. Check the customer record.");
        if (request.CustomerId == Guid.Empty) state.Refuse("customer_invalid", "The customer is not known.");
        if (!AccountRequestPolicy.ValidAddress(address)) state.Refuse("address_invalid", "The address is not valid. Use the form name@domain.");

        if (state.Refusals.Count == 0)
        {
            switch (request.Kind)
            {
                case "assign_license": await AssignLicenseAsync(state, request, address); break;
                case "disable_user": await DisableUserAsync(state, request, address); break;
                default: await CreateUserAsync(state, address); break;
            }
        }

        var allowed = state.Refusals.Count == 0;
        var facts = new ReadOnlyDictionary<string, string>(new SortedDictionary<string, string>(state.Facts, StringComparer.Ordinal));
        var refusals = state.Refusals.ToArray();
        var hash = ComputeHash(request.CustomerId, state.Tenant, request.Kind, address, allowed, refusals, facts);
        return new(request.CustomerId, state.Tenant, request.Kind, address, readAt, allowed, refusals,
            allowed ? state.Impact : null, facts, hash);
    }

    private async Task AssignLicenseAsync(Evaluation s, M365PreviewRequest r, string address)
    {
        var userId = await s.Read(t => provider.FindUserAsync(s.Tenant, address, t));
        if (s.Failed) return;
        if (userId is not { } user)
            s.Refuse("user_not_found", $"{address} is not a user of this customer's Microsoft 365 tenant.");
        else
        {
            s.Facts["user_id"] = user.ToString("D");
            var details = await s.Read(t => provider.GetUserStateAsync(s.Tenant, user, t));
            if (s.Failed) return;
            if (details?.AccountEnabled is not { } enabled)
                s.Refuse("account_state_unknown", $"Microsoft did not say whether {address} is enabled.");
            else
            {
                s.Facts["account_enabled"] = Yes(enabled);
                if (!enabled) s.Refuse("account_disabled", $"{address} is blocked from signing in. Unblock the account first.");
            }
            var location = details?.UsageLocation?.Trim();
            s.Facts["usage_location"] = location ?? "";
            if (location is not { Length: 2 } || !location.All(char.IsAsciiLetter))
                s.Refuse("usage_location_missing", "Set the user's usage location in the Microsoft 365 admin center first.");

            if (r.SkuId is { } chosen && chosen != Guid.Empty)
            {
                var assignments = await s.Read(t => provider.GetLicenseAssignmentsAsync(s.Tenant, user, t));
                if (s.Failed) return;
                if (assignments is null)
                    s.Refuse("assignments_unknown", $"Microsoft did not list the licenses of {address}.");
                else
                {
                    var direct = assignments.Any(a => a.SkuId == chosen && a.Direct);
                    var group = assignments.Any(a => a.SkuId == chosen && !a.Direct);
                    s.Facts["direct_assignment"] = Yes(direct);
                    s.Facts["group_assignment"] = Yes(group);
                    if (direct) s.Refuse("already_assigned", $"{address} already has this license assigned directly.");
                    // Whether a direct assignment next to a group assignment is useful is not settled. Refuse until it is.
                    else if (group) s.Refuse("assigned_by_group", $"{address} already gets this license through a group.");
                }
            }
        }

        if (r.SkuId is not { } skuId || skuId == Guid.Empty)
        {
            s.Refuse("sku_not_chosen", "Choose which Microsoft 365 license to assign.");
            return;
        }
        var skus = await s.Read(t => provider.GetSkusAsync(s.Tenant, t));
        if (s.Failed) return;
        s.Facts["sku_id"] = skuId.ToString("D");
        if (skus is null)
        {
            s.Refuse("seats_unknown", "Microsoft did not list the licenses of this customer, so free seats are unknown.");
            return;
        }
        var matches = skus.Where(x => x.SkuId == skuId).ToArray();
        if (matches.Length != 1)
        {
            s.Refuse(matches.Length == 0 ? "sku_not_found" : "sku_ambiguous",
                matches.Length == 0 ? "This customer has no such license." : "Microsoft listed this license more than once, so its seats are unclear.");
            return;
        }
        var sku = matches[0];
        var status = sku.CapabilityStatus?.Trim();
        s.Facts["sku_status"] = status ?? "";
        if (string.IsNullOrEmpty(status))
            s.Refuse("sku_status_unknown", $"Microsoft did not say whether {sku.Label} is active.");
        else if (!status.Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            s.Refuse("sku_not_enabled", $"{sku.Label} is not active for this customer ({status}).");

        // Warning and suspended units are never counted: only enabled minus consumed from this read.
        if (sku.Enabled is not >= 0 || sku.Consumed is not >= 0)
        {
            s.Refuse("seats_unknown", $"Microsoft did not give a usable seat count for {sku.Label}.");
            return;
        }
        var free = (long)sku.Enabled.Value - sku.Consumed.Value;
        s.Facts["seats_enabled"] = sku.Enabled.Value.ToString(CultureInfo.InvariantCulture);
        s.Facts["seats_consumed"] = sku.Consumed.Value.ToString(CultureInfo.InvariantCulture);
        s.Facts["seats_free"] = Math.Max(free, 0).ToString(CultureInfo.InvariantCulture);
        if (free <= 0) s.Refuse("no_free_seat", $"No free seat of {sku.Label}. STYRIMP never buys licenses.");
        s.Impact = $"Assigns one {sku.Label} seat to {address}. {free} of {sku.Enabled} seats free before, {free - 1} after. Nothing is bought.";
    }

    private async Task DisableUserAsync(Evaluation s, M365PreviewRequest r, string address)
    {
        var userId = await s.Read(t => provider.FindUserAsync(s.Tenant, address, t));
        if (s.Failed) return;
        s.Impact = $"{address} cannot sign in afterwards. Open sessions end within minutes, at most about an hour. Mailbox, files and licenses stay. Undo: unblock.";
        if (userId is not { } user)
        {
            s.Refuse("user_not_found", $"{address} is not a user of this customer's Microsoft 365 tenant.");
            return;
        }
        s.Facts["user_id"] = user.ToString("D");

        var details = await s.Read(t => provider.GetUserStateAsync(s.Tenant, user, t));
        if (s.Failed) return;
        if (details?.AccountEnabled is not { } enabled)
            s.Refuse("account_state_unknown", $"Microsoft did not say whether {address} is enabled.");
        else
        {
            s.Facts["account_enabled"] = Yes(enabled);
            if (!enabled) s.Refuse("already_disabled", $"{address} is already blocked from signing in.");
        }
        if (details?.OnPremisesSynced is not { } synced)
            s.Refuse("sync_state_unknown", $"Microsoft did not say whether {address} is synchronised from an on-premises directory.");
        else
        {
            s.Facts["synced"] = Yes(synced);
            if (synced) s.Refuse("synced_from_onprem", $"{address} is managed in the customer's on-premises directory. Block the account there.");
        }

        var roles = await s.Read(t => provider.GetDirectRolesAsync(s.Tenant, user, t));
        if (s.Failed) return;
        if (roles is null) s.Refuse("roles_unknown", $"Microsoft did not list the directory roles of {address}.");
        else
        {
            s.Facts["roles"] = JsonSerializer.Serialize(roles.Order(StringComparer.Ordinal).ToArray());
            if (roles.Count > 0) s.Refuse("has_directory_role", $"{address} holds a directory role. Blocking an administrator needs a person with the right to do so in Microsoft 365.");
        }

        var groups = await s.Read(t => provider.GetRoleAssignableGroupsAsync(s.Tenant, user, t));
        if (s.Failed) return;
        if (groups is null) s.Refuse("groups_unknown", $"Microsoft did not list the role-assignable groups of {address}.");
        else
        {
            s.Facts["role_groups"] = JsonSerializer.Serialize(groups.Order(StringComparer.Ordinal).ToArray());
            if (groups.Count > 0) s.Refuse("in_role_assignable_group", $"{address} belongs to a group that grants directory roles.");
        }

        if (r.RequesterObjectId is not { } requester)
            s.Refuse("requester_unknown", "STYRIMP cannot tell which account you use in this tenant, so it cannot rule out blocking yourself.");
        else
        {
            s.Facts["requester_is_target"] = Yes(requester == user);
            if (requester == user) s.Refuse("requester_is_target", "You cannot block the account you are signed in with.");
        }

        if (r.ApprovedAdminObjectIds is null)
            s.Refuse("admins_unknown", "STYRIMP could not list the customer's approved administrators.");
        else
        {
            var admins = r.ApprovedAdminObjectIds.Distinct().ToArray();
            var last = admins.Length == 1 && admins[0] == user;
            s.Facts["last_administrator"] = Yes(last);
            if (last) s.Refuse("last_administrator", $"{address} is the customer's last approved STYRIMP administrator.");
        }
    }

    private async Task CreateUserAsync(Evaluation s, string address)
    {
        var domain = address[(address.IndexOf('@') + 1)..];
        var reserved = AccountRequestPolicy.Reserved(address);
        s.Facts["address_reserved"] = Yes(reserved);
        if (reserved) s.Refuse("address_reserved", $"{address} is a reserved name. Choose another address.");

        var domains = await s.Read(t => provider.GetVerifiedDomainsAsync(s.Tenant, t));
        if (s.Failed) return;
        if (domains is null) s.Refuse("domains_unknown", "Microsoft did not list the verified domains of this customer.");
        else
        {
            var verified = domains.Contains(domain, StringComparer.OrdinalIgnoreCase);
            s.Facts["domain_verified"] = Yes(verified);
            if (!verified) s.Refuse("domain_not_verified", $"{domain} is not a verified domain of this customer.");
        }

        var holder = await s.Read(t => provider.FindUserAsync(s.Tenant, address, t));
        if (s.Failed) return;
        s.Facts["address_in_use"] = Yes(holder is not null);
        if (holder is { } id)
        {
            s.Facts["holder_id"] = id.ToString("D");
            s.Refuse("address_in_use", $"{address} already belongs to a user. Choose another address.");
        }
        s.Impact = $"Creates {address} without a license. The account can sign in after the password handover.";
    }

    private static string Yes(bool value) => value ? "yes" : "no";

    internal static string ComputeHash(Guid customerId, string tenantId, string kind, string address, bool allowed,
        IEnumerable<M365Refusal> refusals, IReadOnlyDictionary<string, string> facts)
    {
        var material = new
        {
            Version = HashVersion,
            CustomerId = customerId.ToString("D"),
            TenantId = tenantId.ToLowerInvariant(),
            Kind = kind,
            Address = address.ToLowerInvariant(),
            Allowed = allowed,
            Refusals = refusals.Select(x => x.Code).Order(StringComparer.Ordinal).ToArray(),
            Facts = new SortedDictionary<string, string>(facts.ToDictionary(x => x.Key, x => x.Value), StringComparer.Ordinal)
        };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(material))));
    }

    /// <summary>Collects reads, facts and refusals of one preview. A failed read ends the preview: nothing more is read.</summary>
    private sealed class Evaluation(string tenant, CancellationToken cancellationToken)
    {
        public string Tenant { get; } = tenant;
        public List<M365Refusal> Refusals { get; } = [];
        public Dictionary<string, string> Facts { get; } = [];
        public string? Impact { get; set; }
        public bool Failed { get; private set; }

        public void Refuse(string code, string message) => Refusals.Add(new(code, message));

        public async Task<T?> Read<T>(Func<CancellationToken, Task<M365Read<T>>> read)
        {
            if (Failed) return default;
            try
            {
                var answer = await read(cancellationToken);
                if (answer is null) return Fail<T>("read_unusable", "Microsoft gave an answer STYRIMP cannot use. Try the preview again.");
                // An answer from another tenant is never used, whatever the provider says it is.
                if (!Guid.TryParse(answer.TenantId, out var from) || !Guid.TryParse(Tenant, out var wanted) || from != wanted)
                    return Fail<T>("tenant_mismatch", "An answer came from a different tenant than this customer's. Nothing was used.");
                return answer.Value;
            }
            catch (M365ProviderException e)
            {
                return e.Kind switch
                {
                    M365FaultKind.Forbidden => Fail<T>("provider_forbidden", "Microsoft refused: your partner access to this customer lacks the needed role. Ask a Partner Center admin to check the GDAP relationship."),
                    M365FaultKind.ConsentMissing => Fail<T>("consent_missing", "This customer has not approved the STYRIMP Microsoft 365 app yet."),
                    M365FaultKind.Throttled => Fail<T>("provider_throttled", $"Microsoft asked us to wait. Try the preview again {RetryAdvice.Describe(RetryAdvice.Bound(e.RetryAfter))}."),
                    _ => Fail<T>("provider_timeout", "Microsoft did not answer in time. Try the preview again.")
                };
            }
        }

        private T? Fail<T>(string code, string message)
        {
            Failed = true;
            Refuse(code, message);
            return default;
        }
    }
}

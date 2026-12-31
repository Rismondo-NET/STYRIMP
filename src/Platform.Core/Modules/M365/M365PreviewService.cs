using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Platform.Core.Modules.Customers;

namespace Platform.Core.Modules.M365;

/// <summary>
/// What to preview. <c>TenantId</c> is the customer's Entra tenant, resolved by the caller from the customer record.
/// <c>AuthorObjectId</c> is the object ID, in that tenant, of the person who wrote the change request. The author is
/// protected, not the staff member who runs the change (disable_user only; null or empty means unknown).
/// <c>ApprovedAdminObjectIds</c> are the object IDs of the customer's approved STYRIMP administrators in that tenant.
/// An empty list is an answer; null, or a list with an empty ID, means unknown (disable_user only).
/// <c>DisplayName</c> is the name of the new user (create_user only).
/// </summary>
public sealed partial record M365PreviewRequest(Guid CustomerId, string TenantId, string Kind, string TargetAddress,
    Guid? SkuId = null, Guid? AuthorObjectId = null, IReadOnlyList<Guid>? ApprovedAdminObjectIds = null, string? DisplayName = null);

/// <summary>A reason not to run. The code is stable and the message is a fixed text: it never contains tenant or provider data.</summary>
public sealed record M365Refusal(string Code, string Message);

public sealed record M365PreviewComparison(bool DiffersMaterially, bool FirstIsStale, bool SafeToRun);

/// <summary>
/// The result of one preview. <c>Hash</c> covers the customer, tenant, kind, target, decision and the facts the decision
/// rests on, in a fixed order. It does not cover the read time or any wording, so two previews can be compared.
/// <c>Seal</c> covers the hash, the read time, the impact text and the refusals. Both detect accidental edits of a stored
/// snapshot. They are no signature: anyone who can write the snapshot can recompute them.
/// </summary>
public sealed record M365PreviewSnapshot(Guid CustomerId, string TenantId, string Kind, string TargetAddress,
    DateTimeOffset ReadAt, bool Allowed, IReadOnlyList<M365Refusal> Refusals, string? Impact,
    IReadOnlyDictionary<string, string> Facts, string Hash, string Seal)
{
    /// <summary>A snapshot older than this is not used to run a change.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    public bool IsIntact =>
        string.Equals(Hash, M365PreviewService.ComputeHash(CustomerId, TenantId, Kind, TargetAddress, Allowed, Refusals, Facts), StringComparison.Ordinal) &&
        string.Equals(Seal, M365PreviewService.ComputeSeal(Hash, ReadAt, Impact, Refusals), StringComparison.Ordinal);

    /// <summary>
    /// Whether a later preview of the same change differs materially, and whether the first is too old to rely on.
    /// The read times must satisfy first &lt;= later &lt;= now; otherwise the pair counts as different.
    /// </summary>
    public static M365PreviewComparison Compare(M365PreviewSnapshot first, M365PreviewSnapshot later, DateTimeOffset now)
    {
        var ordered = first.ReadAt <= later.ReadAt && later.ReadAt <= now;
        var differs = !ordered || !first.IsIntact || !later.IsIntact || !string.Equals(first.Hash, later.Hash, StringComparison.Ordinal);
        var age = now - first.ReadAt;
        var stale = age > MaxAge || age < TimeSpan.Zero;
        return new(differs, stale, !differs && !stale && first.Allowed && later.Allowed);
    }
}

/// <summary>
/// Read-only eligibility check and impact text for license and user changes. It keeps no state between
/// calls: every preview reads the one tenant it was asked about and refuses answers from any other tenant. Missing or
/// unreadable data refuses with its own reason; it is never assumed to be fine. Refusal texts are fixed; only the impact
/// text of an allowed preview names the person and the product.
/// </summary>
public sealed partial class M365PreviewService(IM365Provider provider, TimeProvider? clock = null)
{
    private const string HashVersion = "m365-preview-1";
    private static readonly string[] Kinds = ["assign_license", "remove_license", "disable_user", "create_user"];

    public Task<M365PreviewSnapshot> PreviewAsync(M365PreviewRequest request, CancellationToken cancellationToken) =>
        EvaluateAsync(request, null, cancellationToken);

    // The offline changes check only their own kind. Keep enable_user out of the general preview.
    internal async Task<M365PreviewSnapshot> EvaluateAsync(M365PreviewRequest request, string? requiredKind, CancellationToken cancellationToken)
    {
        // The oldest moment the data can come from, so the age check never flatters a slow read.
        var readAt = (clock ?? TimeProvider.System).GetUtcNow();
        var address = request.TargetAddress;
        var tenantOk = Guid.TryParse(request.TenantId, out var tenant) && tenant != Guid.Empty;
        var state = new Evaluation(tenantOk ? tenant.ToString("D") : request.TenantId.Trim().ToLowerInvariant(), cancellationToken);

        if (requiredKind is null ? !Kinds.Contains(request.Kind, StringComparer.Ordinal) : request.Kind != requiredKind)
            state.Refuse("kind_not_supported", "STYRIMP cannot preview this kind of change yet.");
        if (!tenantOk) state.Refuse("tenant_invalid", "The customer's Microsoft 365 tenant is not known. Check the customer record.");
        if (request.CustomerId == Guid.Empty) state.Refuse("customer_invalid", "The customer is not known.");
        if (!AccountRequestPolicy.ValidAddress(address)) state.Refuse("address_invalid", "The address is not valid. Use the form name@domain.");
        var name = request.DisplayName?.Trim();
        if (request.Kind == "create_user")
        {
            if (string.IsNullOrEmpty(name)) state.Refuse("display_name_missing", "Enter a display name for the new user.");
            else if (!AccountRequestPolicy.ValidName(name)) state.Refuse("display_name_invalid", "The display name is too long or contains characters that are not allowed. Use up to 120 characters.");
        }

        if (state.Refusals.Count == 0)
        {
            switch (request.Kind)
            {
                case "assign_license": await AssignLicenseAsync(state, request, address); break;
                case "remove_license": await RemoveLicenseAsync(state, request, address); break;
                case "disable_user" or "enable_user": await SignInAsync(state, request, address); break;
                case "create_user": await CreateUserAsync(state, address, name!); break;
                default: state.Refuse("kind_not_supported", "STYRIMP cannot preview this kind of change yet."); break;
            }
        }

        var allowed = state.Refusals.Count == 0;
        var facts = new ReadOnlyDictionary<string, string>(new SortedDictionary<string, string>(state.Facts, StringComparer.Ordinal));
        var refusals = state.Refusals.ToArray();
        var impact = allowed ? state.Impact : null;
        var hash = ComputeHash(request.CustomerId, state.Tenant, request.Kind, address, allowed, refusals, facts);
        return new(request.CustomerId, state.Tenant, request.Kind, address, readAt, allowed, refusals, impact, facts, hash,
            ComputeSeal(hash, readAt, impact, refusals));
    }

    private async Task AssignLicenseAsync(Evaluation s, M365PreviewRequest r, string address)
    {
        var userId = await s.Read(t => provider.FindUserAsync(s.Tenant, address, t));
        if (s.Failed) return;
        if (userId == Guid.Empty) { s.Unusable(); return; }
        if (userId is not { } user)
            s.Refuse("user_not_found", "This address is not a user of the customer's Microsoft 365 tenant.");
        else
        {
            s.Facts["user_id"] = user.ToString("D");
            var details = await s.Read(t => provider.GetUserStateAsync(s.Tenant, user, t));
            if (s.Failed) return;
            var type = details?.UserType ?? M365UserType.Unknown;
            s.Facts["user_type"] = type.ToString();
            if (type == M365UserType.Guest) s.Refuse("user_is_guest", "The user is a guest. Licenses are only assigned to members of the customer's directory.");
            else if (type != M365UserType.Member) s.Refuse("user_type_unknown", "Microsoft did not say whether the user is a member or a guest.");
            if (details?.AccountEnabled is not { } enabled)
                s.Refuse("account_state_unknown", "Microsoft did not say whether the account is enabled.");
            else
            {
                s.Facts["account_enabled"] = Yes(enabled);
                if (!enabled) s.Refuse("account_disabled", "The account is blocked from signing in. Unblock it first.");
            }
            var location = details?.UsageLocation?.Trim();
            var locationOk = location is { Length: 2 } && location.All(char.IsAsciiLetter);
            s.Facts["usage_location"] = locationOk ? location! : "";
            if (!locationOk) s.Refuse("usage_location_missing", "Set the user's usage location in the Microsoft 365 admin center first.");

            if (r.SkuId is { } chosen && chosen != Guid.Empty)
            {
                var assignments = await s.Read(t => provider.GetLicenseAssignmentsAsync(s.Tenant, user, t));
                if (s.Failed) return;
                if (assignments is null || assignments.Any(a => a.SkuId == Guid.Empty || a.AssignedByGroup == Guid.Empty))
                    s.Refuse("assignments_unknown", "Microsoft did not list the user's licenses.");
                else
                {
                    var direct = assignments.Any(a => a.SkuId == chosen && a.Direct);
                    var group = assignments.Any(a => a.SkuId == chosen && !a.Direct);
                    s.Facts["direct_assignment"] = Yes(direct);
                    s.Facts["group_assignment"] = Yes(group);
                    if (direct) s.Refuse("already_assigned", "The user already has this license assigned directly.");
                    // Whether a direct assignment next to a group assignment is useful is not settled. Refuse until it is.
                    else if (group) s.Refuse("assigned_by_group", "The user already gets this license through a group.");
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
        if (skus is null || skus.Any(x => x.SkuId == Guid.Empty))
        {
            s.Refuse("seats_unknown", "Microsoft did not list the customer's licenses, so free seats are unknown.");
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
        s.Facts["sku_status"] = sku.Status.ToString();
        if (sku.Status == M365SkuStatus.Unknown) s.Refuse("sku_status_unknown", "Microsoft did not say whether the license is active.");
        else if (sku.Status != M365SkuStatus.Enabled) s.Refuse("sku_not_enabled", "The license is not active for this customer.");

        if (sku.AppliesTo == M365SkuTarget.Company)
        {
            s.Refuse("company_sku", "This license applies to the company. Choose a license for users.");
            return;
        }

        var seats = M365Seats.Count(sku);
        if (seats.Enabled is not { } enabledSeats || seats.Assigned is not { } assigned)
        {
            s.Refuse("seats_unknown", "Microsoft did not give a usable seat count for the license.");
            return;
        }
        // Preserve the preview's existing refusal and snapshot facts for an over-assigned SKU.
        // This is the number we can grant, not a reading to display in the overview.
        var free = seats.NotAssigned ?? 0;
        s.Facts["seats_enabled"] = enabledSeats.ToString(CultureInfo.InvariantCulture);
        s.Facts["seats_consumed"] = assigned.ToString(CultureInfo.InvariantCulture);
        s.Facts["seats_free"] = free.ToString(CultureInfo.InvariantCulture);
        if (free == 0)
        {
            s.Refuse("no_free_seat", seats.NotAssigned is null
                ? "More seats are assigned than enabled. The number of free seats is unknown. STYRIMP never buys licenses."
                : "No free seat of this license. STYRIMP never buys licenses.");
            return;
        }
        s.Impact = $"Assigns one {sku.Label} seat to {address}. {free} of {sku.Enabled} seats free before, {free - 1} after. Nothing is bought.";
    }

    private async Task SignInAsync(Evaluation s, M365PreviewRequest r, string address)
    {
        var userId = await s.Read(t => provider.FindUserAsync(s.Tenant, address, t));
        if (s.Failed) return;
        if (userId == Guid.Empty) { s.Unusable(); return; }
        var unblock = r.Kind == "enable_user";
        s.Impact = unblock
            ? $"{address} can sign in to this customer's tenant again. Mailbox, files and licenses stay."
            : $"{address} cannot sign in to this customer's tenant afterwards. Apps that are already open can keep working for a while. Mailbox, files and licenses stay. Undo: unblock.";
        if (userId is not { } user)
        {
            s.Refuse("user_not_found", "This address is not a user of the customer's Microsoft 365 tenant.");
            return;
        }
        s.Facts["user_id"] = user.ToString("D");

        var details = await s.Read(t => provider.GetUserStateAsync(s.Tenant, user, t));
        if (s.Failed) return;
        if (unblock)
        {
            var type = details?.UserType ?? M365UserType.Unknown;
            s.Facts["user_type"] = type.ToString();
            if (type == M365UserType.Guest) s.Refuse("user_is_guest", "Only members of this customer's directory can be unblocked here.");
            else if (type != M365UserType.Member) s.Refuse("user_type_unknown", "Microsoft did not say whether the user is a member or a guest.");
        }
        if (details?.AccountEnabled is not { } enabled)
            s.Refuse("account_state_unknown", "Microsoft did not say whether the account is enabled.");
        else
        {
            s.Facts["account_enabled"] = Yes(enabled);
            if (unblock && enabled) s.Refuse("already_enabled", "The account is already enabled for sign-in.");
            if (!unblock && !enabled) s.Refuse("already_disabled", "The account is already blocked from signing in.");
        }
        if (details?.OnPremisesSynced is not { } synced)
            s.Refuse("sync_state_unknown", "Microsoft did not say whether the account is synchronised from an on-premises directory.");
        else
        {
            s.Facts["synced"] = Yes(synced);
            if (synced) s.Refuse("synced_from_onprem", unblock
                ? "The account is managed in the customer's on-premises directory. Unblock it there."
                : "The account is managed in the customer's on-premises directory. Block it there.");
        }

        var roles = await s.Read(t => provider.GetDirectRolesAsync(s.Tenant, user, t));
        if (s.Failed) return;
        if (roles is null) s.Refuse("roles_unknown", "Microsoft did not list the user's directory roles.");
        else
        {
            s.Facts["roles"] = JsonSerializer.Serialize(roles.Order(StringComparer.Ordinal).ToArray());
            if (roles.Count > 0) s.Refuse("has_directory_role", unblock
                ? "The user holds a directory role. Ask an authorised administrator to review access in Microsoft 365."
                : "The user holds a directory role. Blocking an administrator needs a person with the right to do so in Microsoft 365.");
        }

        var groups = await s.Read(t => provider.GetRoleAssignableGroupsAsync(s.Tenant, user, t));
        if (s.Failed) return;
        if (groups is null) s.Refuse("groups_unknown", "Microsoft did not list the user's role-assignable groups.");
        else
        {
            s.Facts["role_groups"] = JsonSerializer.Serialize(groups.Order(StringComparer.Ordinal).ToArray());
            if (groups.Count > 0) s.Refuse("in_role_assignable_group", "The user belongs to a group that grants directory roles.");
        }

        if (unblock) return;

        if (r.AuthorObjectId is not { } author || author == Guid.Empty)
            s.Refuse("author_unknown", "STYRIMP cannot tell which account wrote this request, so it cannot rule out blocking its author.");
        else
        {
            s.Facts["author_is_target"] = Yes(author == user);
            if (author == user) s.Refuse("author_is_target", "The person who wrote this request cannot have their own account blocked by it.");
        }

        if (r.ApprovedAdminObjectIds is null || r.ApprovedAdminObjectIds.Any(a => a == Guid.Empty))
            s.Refuse("admins_unknown", "STYRIMP could not list the customer's approved administrators.");
        else
        {
            var admins = r.ApprovedAdminObjectIds.Distinct().ToArray();
            var last = admins.Length == 1 && admins[0] == user;
            s.Facts["last_administrator"] = Yes(last);
            if (last) s.Refuse("last_administrator", "The user is the customer's last approved STYRIMP administrator.");
        }
    }

    private async Task CreateUserAsync(Evaluation s, string address, string name)
    {
        var domain = address[(address.IndexOf('@') + 1)..];
        var reserved = AccountRequestPolicy.Reserved(address);
        s.Facts["display_name"] = name;
        s.Facts["address_reserved"] = Yes(reserved);
        if (reserved) s.Refuse("address_reserved", "This is a reserved name. Choose another address.");

        var domains = await s.Read(t => provider.GetVerifiedDomainsAsync(s.Tenant, t));
        if (s.Failed) return;
        if (domains is null) s.Refuse("domains_unknown", "Microsoft did not list the customer's verified domains.");
        else
        {
            var verified = domains.Contains(domain, StringComparer.OrdinalIgnoreCase);
            s.Facts["domain_verified"] = Yes(verified);
            if (!verified) s.Refuse("domain_not_verified", "The domain is not a verified domain of this customer.");
        }

        var use = await s.Read(t => provider.CheckAddressAsync(s.Tenant, address, t));
        if (s.Failed) return;
        s.Facts["address_use"] = use.ToString();
        if (use == M365AddressUse.InUse) s.Refuse("address_in_use", "The address already belongs to an object in the directory. Choose another address.");
        else if (use != M365AddressUse.Free) s.Refuse("address_use_unknown", "Microsoft did not say whether the address is free.");
        s.Impact = $"Creates {name} ({address}) without a license. The account can sign in after the password handover.";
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

    internal static string ComputeSeal(string hash, DateTimeOffset readAt, string? impact, IEnumerable<M365Refusal> refusals) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            new { Version = HashVersion, Hash = hash, ReadAt = readAt.UtcTicks, Impact = impact, Refusals = refusals.Select(x => new[] { x.Code, x.Message }).ToArray() }))));

    /// <summary>Collects reads, facts and refusals of one preview. A failed read ends the preview: nothing more is read.</summary>
    private sealed class Evaluation(string tenant, CancellationToken cancellationToken)
    {
        public string Tenant { get; } = tenant;
        public List<M365Refusal> Refusals { get; } = [];
        public Dictionary<string, string> Facts { get; } = [];
        public string? Impact { get; set; }
        public bool Failed { get; private set; }

        public void Refuse(string code, string message) => Refusals.Add(new(code, message));

        /// <summary>An answer that cannot be right, such as an empty object ID. It ends the preview.</summary>
        public void Unusable() => Fail<bool>("read_unusable", "Microsoft gave an answer STYRIMP cannot use. Try the preview again.");

        public async Task<T?> Read<T>(Func<CancellationToken, Task<M365Read<T>>> read)
        {
            if (Failed) return default;
            try
            {
                var answer = await read(cancellationToken);
                if (answer is null) { Unusable(); return default; }
                // An answer from another tenant is never used, whatever the provider says it is.
                if (!Guid.TryParse(answer.TenantId, out var from) || !Guid.TryParse(Tenant, out var wanted) || from != wanted)
                    return Fail<T>("tenant_mismatch", "An answer came from a different tenant than this customer's. Nothing was used.");
                return answer.Value;
            }
            catch (M365ProviderException e)
            {
                return e.Kind switch
                {
                    M365FaultKind.SessionEnded => Fail<T>("session_ended", "Your Microsoft 365 session ended. Sign in again."),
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

namespace Platform.Core.Modules.Customers;

public enum AccountAction
{
    CreateUser, DisableUser, EnableUser, CreateSharedMailbox, AddMailboxMember, RemoveMailboxMember,
    CreateDistributionGroup, AddGroupMember, RemoveGroupMember, AddGroupOwner, RemoveGroupOwner
}

public enum AccountVerdict { Unknown, Refused, Allowed }
public sealed record AccountScope(Guid CustomerId, Guid TenantId);
public sealed record AccountIdentity(Guid ObjectId, Guid HomeTenantId);
// PersonId identifies the user, delegate, member or owner (including the initial group owner).
public sealed record AccountTarget(AccountScope Scope, AccountAction Action, Guid? PersonId = null,
    Guid? ContainerId = null, string? Address = null);
public sealed record AccountRequest(Guid Id, AccountIdentity Requester, AccountTarget Target);
public sealed record AccountActor(AccountScope Scope, AccountIdentity Identity, string? Role, bool? IsPartner,
    bool? IsGuest);

// Look up the key across history, including closed requests. Check competing requests
// by case-insensitive address across creation types or by object, including opposite actions.
public enum AccountKeyState { Unused, OpenForThisRequest, Closed, BoundElsewhere }
public sealed record AccountHistory(AccountKeyState? Key, bool? OtherOpen);
public sealed record AccountFacts(AccountFact<AccountActor>? Actor, AccountFact<AccountDirectoryRead>? Directory,
    AccountFact<AccountHistory>? History, AccountFact<bool?>? OperatorHandsOverPassword = null,
    AccountFact<bool?>? OperatorWillBlockSignIn = null);
public sealed record AccountDecision(AccountRequest Request, DateTimeOffset CheckedAt, AccountVerdict Verdict,
    string Code, string Message);

public static class AccountRequestPolicy
{
    private const string MailboxLimits = "Keep sign-in blocked. The limit is 50 GB without a license or 100 GB with Exchange Online Plan 2. Archive and hold features may require extra licensing.";

    public static AccountDecision Check(AccountRequest request, AccountFacts facts, DateTimeOffset now) =>
        Evaluate(request, facts, now, null);

    public static AccountDecision Recheck(AccountDecision approved, AccountFacts facts, DateTimeOffset startedAt,
        DateTimeOffset now) => Evaluate(approved.Request, facts, now, (approved, startedAt));

    private static AccountDecision Evaluate(AccountRequest request, AccountFacts facts, DateTimeOffset now,
        (AccountDecision Decision, DateTimeOffset Start)? review)
    {
        AccountDecision Refuse(string code, string message) => new(request, now, AccountVerdict.Refused, code, message);
        AccountDecision Allow(string message) => new(request, now, AccountVerdict.Allowed, "allowed", message);
        AccountDecision Missing() => new(request, now, AccountVerdict.Unknown, "missing_data",
            "Refresh the missing information before continuing.");
        AccountDecision Mismatch() => Refuse("target_mismatch", "The information belongs to another request or object.");
        AccountDecision Synced() => Refuse("synchronised", "Manage synchronised objects in the on-premises directory.");

        var target = request.Target;
        var action = target.Action;
        var scope = target.Scope;
        var create = action is AccountAction.CreateUser or AccountAction.CreateSharedMailbox or AccountAction.CreateDistributionGroup;
        var user = action is AccountAction.DisableUser or AccountAction.EnableUser;
        var mailbox = action is AccountAction.AddMailboxMember or AccountAction.RemoveMailboxMember;
        var owner = action is AccountAction.AddGroupOwner or AccountAction.RemoveGroupOwner;
        var needsPerson = !create || action == AccountAction.CreateDistributionGroup;
        if (!Enum.IsDefined(action) || request.Id == Guid.Empty || scope.CustomerId == Guid.Empty ||
            scope.TenantId == Guid.Empty || request.Requester.ObjectId == Guid.Empty || request.Requester.HomeTenantId == Guid.Empty ||
            target.PersonId.HasValue != needsPerson || target.PersonId == Guid.Empty ||
            target.ContainerId.HasValue != (!create && !user) || target.ContainerId == Guid.Empty ||
            (target.ContainerId.HasValue && target.ContainerId == target.PersonId) || (!create && target.Address != null))
            return Refuse("invalid_request", "Select the customer and the objects required for this action.");
        if (review is { } prior && (prior.Decision.Verdict != AccountVerdict.Allowed || prior.Start <= prior.Decision.CheckedAt))
            return Refuse("invalid_review", "Obtain an allowed decision before fulfilment.");

        AccountDecision? Validate<T>(AccountFact<T>? fact)
        {
            if (fact is null || !fact.Complete || fact.Value is null || fact.ReadAt == default) return Missing();
            if (fact.Request != request) return Mismatch();
            if (fact.ReadAt > now || now - fact.ReadAt > TimeSpan.FromMinutes(5) ||
                (review is { } check && fact.ReadAt < check.Start))
                return new(request, now, AccountVerdict.Unknown, "stale_data", "Read the information again before continuing.");
            return null;
        }

        if ((Validate(facts.Actor) ?? Validate(facts.Directory) ?? Validate(facts.History) ??
             (action == AccountAction.CreateUser ? Validate(facts.OperatorHandsOverPassword) : null) ??
             (action == AccountAction.CreateSharedMailbox ? Validate(facts.OperatorWillBlockSignIn) : null)) is { } error)
            return error;

        var actor = facts.Actor!.Value;
        if (actor.IsPartner is null || actor.IsGuest is null || string.IsNullOrWhiteSpace(actor.Role)) return Missing();
        if (actor.Scope != scope || actor.Identity != request.Requester || actor.IsPartner.Value || actor.IsGuest.Value ||
            actor.Role != "Customer.AccountRequester")
            return Refuse("access_denied", "Only an account requester for this customer can submit the request.");

        var history = facts.History!.Value;
        if (history.Key is not { } key || !Enum.IsDefined(key) || history.OtherOpen is null) return Missing();
        if (key == AccountKeyState.BoundElsewhere || (review is null && key != AccountKeyState.Unused))
            return Refuse("duplicate_request", "This request identifier has already been used.");
        if (review is not null && key != AccountKeyState.OpenForThisRequest)
            return Refuse("request_closed", "This request is no longer open.");
        if (history.OtherOpen.Value)
            return Refuse("request_pending", "Another request is open for this address or object.");

        AccountDecision? Protect(AccountProtection? protection) => protection switch
        {
            { Privileged: false, Partner: false, Emergency: false, LastAdministrator: false } => null,
            { Privileged: true } or { Partner: true } or { Emergency: true } or { LastAdministrator: true } =>
                Refuse("protected_object", "Partner, privileged, emergency and administrator accounts are protected."),
            _ => Missing()
        };

        var directory = facts.Directory!.Value;
        if (create)
        {
            if (!ValidAddress(target.Address))
                return Refuse("invalid_address", "Enter a valid address in a verified customer domain.");
            var address = directory.Address;
            if (address is null || string.IsNullOrWhiteSpace(address.Address)) return Missing();
            if (address.Scope != scope || !string.Equals(address.Address, target.Address, StringComparison.OrdinalIgnoreCase))
                return Mismatch();
            if (address.VerifiedDomain is null || address.InUse is null || address.Reserved is null ||
                (action != AccountAction.CreateUser && address.AcceptedDomain is null)) return Missing();
            if (!address.VerifiedDomain.Value || (action != AccountAction.CreateUser && address.AcceptedDomain == false))
                return Refuse("invalid_domain", "Choose a verified customer domain accepted for this service.");
            if (address.Reserved.Value || Reserved(target.Address!))
                return Refuse("reserved_address", "Choose a name that is not reserved.");
            if (address.InUse.Value) return Refuse("address_taken", "This address is already in use.");
            if (action == AccountAction.CreateUser)
                return facts.OperatorHandsOverPassword!.Value == true
                    ? Allow("The operator hands over the initial password separately. No license is assigned or purchased.")
                    : Refuse("handover_required", "Arrange separate password handover by the operator.");
            if (action == AccountAction.CreateSharedMailbox)
                return facts.OperatorWillBlockSignIn!.Value == true
                    ? Allow("Create a shared mailbox and verify that sign-in is blocked. " + MailboxLimits)
                    : Refuse("block_required", "Arrange to block and verify sign-in for the shared mailbox.");
        }

        var person = directory.Person;
        if (person?.Kind is not { } kind || !Enum.IsDefined(kind) || person.Synced is null) return Missing();
        if (person.Scope != scope || person.Id != target.PersonId) return Mismatch();
        if (Protect(person.Protection) is { } denied) return denied;
        if (person.Synced.Value) return Synced();
        var external = kind == AccountPersonKind.ExternalMailContact &&
            action is AccountAction.AddGroupMember or AccountAction.RemoveGroupMember;
        if (!external && kind != AccountPersonKind.Member)
            return Refuse("non_member", "Select an internal member account.");
        if (user)
        {
            if (person.Enabled is null) return Missing();
            if (person.Enabled == (action == AccountAction.EnableUser))
                return Refuse("unchanged", "Sign-in is already in the requested state.");
            return action == AccountAction.EnableUser ? Allow("Sign-in can be enabled.") :
                Allow("Blocking sign-in does not free a license or delete data.");
        }

        if (action is AccountAction.CreateDistributionGroup or AccountAction.AddGroupOwner or AccountAction.AddGroupMember or AccountAction.AddMailboxMember)
        {
            if (person.MailEnabled is null || (mailbox && person.LicensedMailbox is null)) return Missing();
            if (!person.MailEnabled.Value || (mailbox && person.LicensedMailbox == false))
                return Refuse("ineligible_recipient", "Select a mail recipient with the required mailbox license for this action.");
        }
        if (action == AccountAction.CreateDistributionGroup)
            return Allow("Create a distribution group with the selected initial owner.");

        var container = directory.Container;
        if (container?.Synced is null || (!owner && container.IsMember is null)) return Missing();
        if (container.Scope != scope || container.Id != target.ContainerId) return Mismatch();
        if (Protect(container.Protection) is { } blocked) return blocked;
        if (container.Synced.Value) return Synced();
        if (container is { Mailbox: not null, Group: not null }) return Missing();
        if (mailbox)
        {
            var box = container.Mailbox;
            if (box?.IsShared is null || box.SignInBlocked is null || box.SizeBytes is null or < 0 ||
                box.HasPlan2 is null || box.RequiresAdditionalLicensing is null) return Missing();
            if (!box.IsShared.Value || !box.SignInBlocked.Value)
                return Refuse("unsafe_mailbox", "Select a shared mailbox with sign-in blocked.");
            if (box.SizeBytes > (box.HasPlan2.Value ? 100L : 50L) * 1024 * 1024 * 1024 || box.RequiresAdditionalLicensing.Value)
                return Refuse("mailbox_limit", MailboxLimits);
        }
        else
        {
            var group = container.Group;
            if (group?.Kind is not { } type || !Enum.IsDefined(type) || group.Dynamic is null || group.RoleAssignable is null)
                return Missing();
            if (type != AccountGroupKind.Distribution || group.Dynamic.Value || group.RoleAssignable.Value)
                return Refuse("unsupported_group", "Select a static distribution group without security or directory roles.");
            if (external && action == AccountAction.AddGroupMember)
            {
                if (group.AllowExternalMembers is null) return Missing();
                if (!group.AllowExternalMembers.Value)
                    return Refuse("external_denied", "External members are not allowed for this group.");
            }
            if (owner)
            {
                if (group.IsOwner is null || group.OwnerCount is null or < 0 || (group.IsOwner.Value && group.OwnerCount == 0))
                    return Missing();
                if (group.IsOwner == (action == AccountAction.AddGroupOwner))
                    return Refuse("unchanged", "Ownership is already in the requested state.");
                if (action == AccountAction.RemoveGroupOwner && group.OwnerCount == 1)
                    return Refuse("last_owner", "Add another owner before removing the last owner.");
                return Allow("The distribution group owner can be changed.");
            }
        }

        if (container.IsMember == (action is AccountAction.AddMailboxMember or AccountAction.AddGroupMember))
            return Refuse("unchanged", "Membership is already in the requested state.");
        return Allow(mailbox ? "Only Full Access changes. " + MailboxLimits : "Distribution group membership can be changed.");
    }

    // Intentionally narrow subset shared by user principal names and Exchange addresses.
    private static bool ValidAddress(string? value)
    {
        if (value is null or { Length: > 113 } || value.Split('@') is not [var name, var domain]) return false;
        return name.Length is > 0 and <= 64 && name[0] != '.' && name[^1] != '.' && !name.Contains("..") &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') &&
            domain.Length <= 48 && domain.Contains('.') && domain.Split('.').All(label =>
                label.Length > 0 && label[0] != '-' && label[^1] != '-' && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
    }

    private static bool Reserved(string value) => value.Split('@')[0].ToLowerInvariant() is
        "admin" or "administrator" or "postmaster" or "abuse" or "hostmaster" or "webmaster" or "root";
}

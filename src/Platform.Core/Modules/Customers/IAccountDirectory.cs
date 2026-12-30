namespace Platform.Core.Modules.Customers;

public interface IAccountDirectory
{
    Task<AccountFact<AccountDirectoryRead>?> ReadAsync(AccountRequest request, CancellationToken cancellationToken);
}

// Use the oldest contributing read time. Incomplete pages, unavailable role eligibility,
// unresolved recipients or uncertain source of authority must never count as a complete read.
public sealed record AccountFact<T>(AccountRequest Request, DateTimeOffset ReadAt, T Value, bool Complete);

public sealed record AccountDirectoryRead(AccountAddress? Address = null, AccountPerson? Person = null,
    AccountContainer? Container = null);

// Address use includes UPNs, primary and proxy addresses across all recipient types.
// Reserved includes customer-specific exclusions. Exchange creations need an accepted domain too.
public sealed record AccountAddress(AccountScope Scope, string Address, bool? VerifiedDomain,
    bool? InUse, bool? Reserved, bool? AcceptedDomain = null);

public enum AccountPersonKind { Member, Guest, ExternalMailContact, SharedMailbox, Other }
public sealed record AccountProtection(bool? Privileged, bool? Partner, bool? Emergency, bool? LastAdministrator);
public sealed record AccountPerson(AccountScope Scope, Guid Id, AccountPersonKind? Kind, bool? Synced,
    AccountProtection? Protection, bool? Enabled = null, bool? MailEnabled = null, bool? LicensedMailbox = null);

// For mailbox changes membership means Full Access only. For group changes it means direct membership.
public sealed record AccountContainer(AccountScope Scope, Guid Id, bool? Synced, bool? IsMember,
    AccountProtection? Protection, AccountMailbox? Mailbox = null, AccountGroup? Group = null);
public sealed record AccountMailbox(bool? IsShared, bool? SignInBlocked, long? SizeBytes,
    bool? HasPlan2, bool? RequiresAdditionalLicensing);
public enum AccountGroupKind { Distribution, MailEnabledSecurity, Microsoft365, Security, Other }
public sealed record AccountGroup(AccountGroupKind? Kind, bool? Dynamic, bool? RoleAssignable,
    bool? IsOwner = null, int? OwnerCount = null, bool? AllowExternalMembers = null);

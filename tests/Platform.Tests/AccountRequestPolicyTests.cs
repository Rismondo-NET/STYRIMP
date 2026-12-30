using Platform.Core.Modules.Customers;
using static Platform.Core.Modules.Customers.AccountAction;
using static Platform.Core.Modules.Customers.AccountVerdict;

namespace Platform.Tests;

public sealed class AccountRequestPolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly AccountScope Scope = new(Guid.NewGuid(), Guid.NewGuid());
    private static readonly AccountIdentity Identity = new(Guid.NewGuid(), Scope.TenantId);
    private static readonly AccountActor Actor = new(Scope, Identity, "Customer.AccountRequester", false, false);
    private static readonly AccountProtection Ordinary = new(false, false, false, false);
    private static readonly AccountPerson Person = new(Scope, Guid.NewGuid(), AccountPersonKind.Member, false, Ordinary, true, true, true);
    private static readonly AccountContainer Container = new(Scope, Guid.NewGuid(), false, false, Ordinary);
    private static readonly AccountMailbox Box = new(true, true, 50L << 30, false, false);
    private static readonly AccountGroup Group = new(AccountGroupKind.Distribution, false, false, false, 2);
    private static readonly AccountAddress Address = new(Scope, "team@example.test", true, false, false, true);

    private static AccountRequest Request(AccountAction action)
    {
        var create = action is CreateUser or CreateSharedMailbox or CreateDistributionGroup;
        return new(Guid.NewGuid(), Identity, new(Scope, action,
            action is CreateUser or CreateSharedMailbox ? null : Person.Id,
            create || action is DisableUser or EnableUser ? null : Container.Id, create ? Address.Address : null));
    }

    private static AccountFacts Facts(AccountRequest request, DateTimeOffset at, AccountKeyState key = AccountKeyState.Unused)
    {
        var action = request.Target.Action;
        return new(new(request, at, Actor, true),
            new(request, at, new(Address, Person with { Enabled = action != EnableUser },
                Container with
                {
                    IsMember = action is RemoveGroupMember or RemoveMailboxMember,
                    Mailbox = action is AddMailboxMember or RemoveMailboxMember ? Box : null,
                    Group = action is AddMailboxMember or RemoveMailboxMember ? null : Group with { IsOwner = action == RemoveGroupOwner }
                }), true),
            new(request, at, new(key, false), true), new(request, at, true, true), new(request, at, true, true));
    }

    private static void Expect(AccountDecision result, string code, AccountVerdict verdict = Refused)
    {
        Assert.Equal(verdict, result.Verdict);
        Assert.Equal(code, result.Code);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    private static AccountDecision Check(AccountAction action, Func<AccountDirectoryRead, AccountDirectoryRead> change)
    {
        var request = Request(action);
        var facts = Facts(request, Now);
        return AccountRequestPolicy.Check(request, facts with
        {
            Directory = facts.Directory! with { Value = change(facts.Directory.Value) }
        }, Now);
    }

    [Theory]
    [InlineData(CreateUser, "No license is assigned or purchased")]
    [InlineData(DisableUser, "does not free a license or delete data")]
    [InlineData(EnableUser, "enabled")]
    [InlineData(CreateSharedMailbox, "50 GB")]
    [InlineData(AddMailboxMember, "Full Access")]
    [InlineData(RemoveMailboxMember, "Keep sign-in blocked")]
    [InlineData(CreateDistributionGroup, "initial owner")]
    [InlineData(AddGroupMember, "membership")]
    [InlineData(RemoveGroupMember, "membership")]
    [InlineData(AddGroupOwner, "owner")]
    [InlineData(RemoveGroupOwner, "owner")]
    public void Allows_each_supported_action_at_the_freshness_boundary(AccountAction action, string impact)
    {
        var request = Request(action);
        var result = AccountRequestPolicy.Check(request, Facts(request, Now.AddMinutes(-5)), Now);
        Expect(result, "allowed", Allowed);
        Assert.Contains(impact, result.Message);
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("tenant")]
    [InlineData("requester")]
    [InlineData("role")]
    [InlineData("partner")]
    [InlineData("guest")]
    public void Requires_the_original_customer_requester(string fault)
    {
        var request = Request(DisableUser);
        var actor = fault switch
        {
            "customer" => Actor with { Scope = Scope with { CustomerId = Guid.NewGuid() } },
            "tenant" => Actor with { Scope = Scope with { TenantId = Guid.NewGuid() } },
            "requester" => Actor with { Identity = Identity with { HomeTenantId = Guid.NewGuid() } },
            "role" => Actor with { Role = "Customer.Admin" },
            "partner" => Actor with { IsPartner = true },
            "guest" => Actor with { IsGuest = true },
            _ => throw new ArgumentException()
        };
        Expect(AccountRequestPolicy.Check(request, Facts(request, Now) with { Actor = new(request, Now, actor, true) }, Now), "access_denied");
    }

    [Theory]
    [InlineData("partial", "missing_data")]
    [InlineData("missing", "missing_data")]
    [InlineData("old", "stale_data")]
    [InlineData("future", "stale_data")]
    [InlineData("handover", "handover_required")]
    [InlineData("key", "target_mismatch")]
    [InlineData("other", "request_pending")]
    [InlineData("open", "duplicate_request")]
    [InlineData("closed", "duplicate_request")]
    public void Validates_each_source_and_request_history(string fault, string code)
    {
        var request = Request(CreateUser);
        var facts = Facts(request, Now);
        var changed = fault switch
        {
            "partial" => facts with { Directory = facts.Directory! with { Complete = false } },
            "missing" => facts with { OperatorHandsOverPassword = null },
            "old" => facts with { History = facts.History! with { ReadAt = Now.AddMinutes(-5).AddTicks(-1) } },
            "future" => facts with { Actor = facts.Actor! with { ReadAt = Now.AddTicks(1) } },
            "handover" => facts with { OperatorHandsOverPassword = new(request, Now, false, true) },
            "key" => facts with { Directory = facts.Directory! with { Request = Request(CreateUser) } },
            "other" => facts with { History = new(request, Now, new(AccountKeyState.Unused, true), true) },
            "open" => Facts(request, Now, AccountKeyState.OpenForThisRequest),
            "closed" => Facts(request, Now, AccountKeyState.Closed),
            _ => throw new ArgumentException()
        };
        Expect(AccountRequestPolicy.Check(request, changed, Now), code, code is "missing_data" or "stale_data" ? Unknown : Refused);
    }

    [Theory]
    [InlineData("team..one@example.test", "invalid_address")]
    [InlineData("team@-example.test", "invalid_address")]
    [InlineData("team@example.test\n", "invalid_address")]
    [InlineData("team@@example.test", "invalid_address")]
    [InlineData("AdMiN@example.test", "reserved_address")]
    public void Validates_the_requested_address(string value, string code)
    {
        var original = Request(CreateUser);
        var request = original with { Target = original.Target with { Address = value } };
        var facts = Facts(request, Now);
        Expect(AccountRequestPolicy.Check(request, facts with
        {
            Directory = new(request, Now, new(Address with { Address = value }), true)
        }, Now), code);
    }

    [Theory]
    [InlineData("tenant", "target_mismatch")]
    [InlineData("address", "target_mismatch")]
    [InlineData("verified", "invalid_domain")]
    [InlineData("accepted", "invalid_domain")]
    [InlineData("reserved", "reserved_address")]
    [InlineData("used", "address_taken")]
    [InlineData("incomplete", "missing_data")]
    public void Checks_the_tenant_recipient_namespace(string fault, string code)
    {
        var address = fault switch
        {
            "tenant" => Address with { Scope = Scope with { TenantId = Guid.NewGuid() } },
            "address" => Address with { Address = "other@example.test" },
            "verified" => Address with { VerifiedDomain = false },
            "accepted" => Address with { AcceptedDomain = false },
            "reserved" => Address with { Reserved = true },
            "used" => Address with { InUse = true },
            "incomplete" => Address with { InUse = null },
            _ => throw new ArgumentException()
        };
        Expect(Check(CreateSharedMailbox, d => d with { Address = address }), code, code == "missing_data" ? Unknown : Refused);
    }

    [Theory]
    [InlineData("privileged", "protected_object")]
    [InlineData("partner", "protected_object")]
    [InlineData("emergency", "protected_object")]
    [InlineData("last", "protected_object")]
    [InlineData("unknown", "missing_data")]
    [InlineData("guest", "non_member")]
    [InlineData("mailbox", "non_member")]
    [InlineData("synced", "synchronised")]
    [InlineData("id", "target_mismatch")]
    [InlineData("scope", "target_mismatch")]
    [InlineData("disabled", "unchanged")]
    public void Checks_the_actual_account(string fault, string code)
    {
        var person = fault switch
        {
            "privileged" => Person with { Protection = Ordinary with { Privileged = true } },
            "partner" => Person with { Protection = Ordinary with { Partner = true } },
            "emergency" => Person with { Protection = Ordinary with { Emergency = true } },
            "last" => Person with { Protection = Ordinary with { LastAdministrator = true } },
            "unknown" => Person with { Protection = Ordinary with { Privileged = null } },
            "guest" => Person with { Kind = AccountPersonKind.Guest },
            "mailbox" => Person with { Kind = AccountPersonKind.SharedMailbox },
            "synced" => Person with { Synced = true },
            "id" => Person with { Id = Guid.NewGuid() },
            "scope" => Person with { Scope = Scope with { CustomerId = Guid.NewGuid() } },
            "disabled" => Person with { Enabled = false },
            _ => throw new ArgumentException()
        };
        Expect(Check(DisableUser, d => d with { Person = person }), code, code == "missing_data" ? Unknown : Refused);
    }

    [Fact]
    public void Creation_requires_a_commitment_to_block_mailbox_sign_in()
    {
        var request = Request(CreateSharedMailbox);
        Expect(AccountRequestPolicy.Check(request, Facts(request, Now) with
        {
            OperatorWillBlockSignIn = new(request, Now, false, true)
        }, Now), "block_required");
    }

    [Theory]
    [InlineData("regular", "unsafe_mailbox")]
    [InlineData("enabled", "unsafe_mailbox")]
    [InlineData("unlicensed", "mailbox_limit")]
    [InlineData("licensed", "allowed")]
    [InlineData("large", "mailbox_limit")]
    [InlineData("hold", "mailbox_limit")]
    [InlineData("unknown", "missing_data")]
    public void Checks_mailbox_type_sign_in_and_capacity(string fault, string code)
    {
        var box = fault switch
        {
            "regular" => Box with { IsShared = false },
            "enabled" => Box with { SignInBlocked = false },
            "unlicensed" => Box with { SizeBytes = (50L << 30) + 1 },
            "licensed" => Box with { HasPlan2 = true, SizeBytes = 100L << 30 },
            "large" => Box with { HasPlan2 = true, SizeBytes = (100L << 30) + 1 },
            "hold" => Box with { RequiresAdditionalLicensing = true },
            "unknown" => Box with { SizeBytes = null },
            _ => throw new ArgumentException()
        };
        Expect(Check(AddMailboxMember, d => d with { Container = d.Container! with { Mailbox = box } }), code,
            code == "missing_data" ? Unknown : code == "allowed" ? Allowed : Refused);
    }

    [Theory]
    [InlineData("id", "target_mismatch")]
    [InlineData("scope", "target_mismatch")]
    [InlineData("synced", "synchronised")]
    [InlineData("protected", "protected_object")]
    [InlineData("duplicate", "unchanged")]
    public void Checks_the_actual_container(string fault, string code)
    {
        var container = fault switch
        {
            "id" => Container with { Id = Guid.NewGuid() },
            "scope" => Container with { Scope = Scope with { TenantId = Guid.NewGuid() } },
            "synced" => Container with { Synced = true },
            "protected" => Container with { Protection = Ordinary with { Privileged = true } },
            "duplicate" => Container with { IsMember = true },
            _ => throw new ArgumentException()
        };
        Expect(Check(AddGroupMember, d => d with { Container = container with { Group = Group } }), code);
    }

    [Theory]
    [InlineData(AccountGroupKind.Microsoft365, false, false)]
    [InlineData(AccountGroupKind.MailEnabledSecurity, false, false)]
    [InlineData(AccountGroupKind.Security, false, false)]
    [InlineData(AccountGroupKind.Distribution, true, false)]
    [InlineData(AccountGroupKind.Distribution, false, true)]
    public void Rejects_unsupported_groups(AccountGroupKind kind, bool dynamic, bool roles) =>
        Expect(Check(AddGroupOwner, d => d with { Container = d.Container! with { Group = new(kind, dynamic, roles, false, 1) } }), "unsupported_group");

    [Theory]
    [InlineData(1, true, "last_owner")]
    [InlineData(0, true, "missing_data")]
    [InlineData(null, true, "missing_data")]
    [InlineData(2, false, "unchanged")]
    public void Requires_a_remaining_owner(int? count, bool owns, string code) =>
        Expect(Check(RemoveGroupOwner, d => d with { Container = d.Container! with { Group = Group with { IsOwner = owns, OwnerCount = count } } }),
            code, code == "missing_data" ? Unknown : Refused);

    [Theory]
    [InlineData(AddGroupMember, true, "allowed", Allowed)]
    [InlineData(AddGroupMember, false, "external_denied", Refused)]
    [InlineData(AddGroupMember, null, "missing_data", Unknown)]
    [InlineData(RemoveGroupMember, false, "allowed", Allowed)]
    [InlineData(AddMailboxMember, true, "non_member", Refused)]
    [InlineData(CreateDistributionGroup, true, "non_member", Refused)]
    public void External_contacts_are_only_distribution_members(AccountAction action, bool? permitted, string code, AccountVerdict verdict) =>
        Expect(Check(action, d => d with
        {
            Person = Person with { Kind = AccountPersonKind.ExternalMailContact },
            Container = d.Container! with { Group = Group with { AllowExternalMembers = permitted } }
        }), code, verdict);

    [Fact]
    public void Ambiguous_container_type_requires_another_read() =>
        Expect(Check(RemoveGroupMember, d => d with { Container = d.Container! with { Mailbox = Box } }), "missing_data", Unknown);

    [Fact]
    public void Distribution_group_creation_requires_an_initial_owner()
    {
        var original = Request(CreateDistributionGroup);
        var request = original with { Target = original.Target with { PersonId = null } };
        Expect(AccountRequestPolicy.Check(request, Facts(request, Now), Now), "invalid_request");
    }

    [Fact]
    public void Cannot_remove_an_absent_delegate() =>
        Expect(Check(RemoveMailboxMember, d => d with { Container = d.Container! with { IsMember = false } }), "unchanged");

    [Fact]
    public void Delegate_needs_a_licensed_mailbox() =>
        Expect(Check(AddMailboxMember, d => d with { Person = Person with { LicensedMailbox = false } }), "ineligible_recipient");

    [Theory]
    [InlineData("fresh", "allowed", Allowed)]
    [InlineData("old", "stale_data", Unknown)]
    [InlineData("closed", "request_closed", Refused)]
    [InlineData("rebound", "duplicate_request", Refused)]
    [InlineData("revoked", "access_denied", Refused)]
    [InlineData("promotion", "protected_object", Refused)]
    [InlineData("start", "invalid_review", Refused)]
    public async Task Rechecks_the_original_request_at_fulfilment(string change, string code, AccountVerdict verdict)
    {
        var request = Request(DisableUser);
        var initial = Facts(request, Now);
        var approved = AccountRequestPolicy.Check(request, initial, Now);
        var start = Now.AddSeconds(1);
        var facts = Facts(request, start, change switch
        {
            "closed" => AccountKeyState.Closed,
            "rebound" => AccountKeyState.BoundElsewhere,
            _ => AccountKeyState.OpenForThisRequest
        });
        if (change == "revoked") facts = facts with { Actor = new(request, start, Actor with { Role = "Customer.Viewer" }, true) };
        IAccountDirectory directory = new FakeDirectory(change == "old" ? Now : start,
            change == "promotion" ? Person with { Protection = Ordinary with { Privileged = true } } : Person);
        var read = await directory.ReadAsync(request, TestContext.Current.CancellationToken);
        Expect(AccountRequestPolicy.Recheck(approved, facts with { Directory = read }, change == "start" ? Now : start, start), code, verdict);
    }

    private sealed class FakeDirectory(DateTimeOffset readAt, AccountPerson person) : IAccountDirectory
    {
        public Task<AccountFact<AccountDirectoryRead>?> ReadAsync(AccountRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<AccountFact<AccountDirectoryRead>?>(new(request, readAt, new(Person: person), true));
        }
    }
}

using System.Security.Claims;
using Platform.Core.Models;
using Platform.Core.Modules.CustomerIdentity;
using static Platform.Core.Modules.CustomerIdentity.IdentityChange;
using static Platform.Core.Modules.CustomerIdentity.IdentityState;

namespace Platform.Tests;

public sealed class CustomerIdentityRulesTests
{
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static readonly Guid App = Id(1), StaffApp = Id(2), Partner = Id(3), Contoso = Id(4), Fabrikam = Id(5), Person = Id(6);

    private static List<Claim> Valid(Guid tenant) =>
    [
        new("ver", "2.0"), new("iss", $"https://login.microsoftonline.com/{tenant}/v2.0"), new("aud", App.ToString()), new("azp", App.ToString()),
        new("tid", tenant.ToString()), new("oid", Person.ToString()), new("scp", "access_as_user"), new("acct", "0"),
        new("amr", "pwd"), new("amr", "mfa"), new("name", "Ava Richter"), new("email", "ava@contoso.example")
    ];

    private static TokenRefusal? Refusal(List<Claim> claims)
    {
        var (person, refusal) = CustomerToken.Read(claims, App, Partner);
        Assert.Equal(refusal is null, person is not null);
        return refusal;
    }

    [Fact]
    public void The_same_object_id_in_two_tenants_is_two_people()
    {
        var first = CustomerToken.Read(Valid(Contoso), App, Partner).Person;
        var second = CustomerToken.Read(Valid(Fabrikam), App, Partner).Person;
        Assert.Equal(new CustomerPerson(Contoso, Person, "Ava Richter", "ava@contoso.example"), first);
        Assert.Equal(Fabrikam, second!.TenantId);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("ver", TokenRefusal.Invalid)]
    [InlineData("iss", TokenRefusal.Invalid)]
    [InlineData("tid", TokenRefusal.Invalid)]
    [InlineData("oid", TokenRefusal.Invalid)]
    [InlineData("aud", TokenRefusal.WrongApplication)]
    [InlineData("azp", TokenRefusal.WrongApplication)]
    [InlineData("scp", TokenRefusal.NotAPerson)]
    [InlineData("acct", TokenRefusal.Guest)]
    [InlineData("amr", TokenRefusal.NoMfa)]
    public void Missing_evidence_is_refused(string type, TokenRefusal expected)
    {
        var claims = Valid(Contoso);
        claims.RemoveAll(claim => claim.Type == type);
        Assert.Equal(expected, Refusal(claims));
    }

    [Theory]
    [InlineData("ver")]
    [InlineData("iss")]
    [InlineData("tid")]
    [InlineData("oid")]
    [InlineData("aud")]
    [InlineData("azp")]
    [InlineData("scp")]
    [InlineData("acct")]
    public void A_claim_sent_twice_is_refused(string type)
    {
        var claims = Valid(Contoso);
        claims.Add(new(type, claims.Single(claim => claim.Type == type).Value));
        Assert.NotNull(Refusal(claims));
    }

    public static TheoryData<string, string, TokenRefusal> Wrong => new()
    {
        { "ver", "1.0", TokenRefusal.Invalid },
        { "iss", $"https://sts.windows.net/{Contoso}/", TokenRefusal.Invalid },
        { "iss", $"https://login.microsoftonline.com/{Fabrikam}/v2.0", TokenRefusal.Invalid },
        { "iss", $"https://login.microsoftonline.com/{Contoso}/v2.0/", TokenRefusal.Invalid },
        { "iss", "https://login.microsoftonline.com/{tenantid}/v2.0", TokenRefusal.Invalid },
        { "tid", Fabrikam.ToString(), TokenRefusal.Invalid },
        { "tid", Guid.Empty.ToString(), TokenRefusal.Invalid },
        { "oid", "ava@contoso.example", TokenRefusal.Invalid },
        { "aud", StaffApp.ToString(), TokenRefusal.WrongApplication },
        { "aud", $"api://{App}", TokenRefusal.WrongApplication },
        { "azp", StaffApp.ToString(), TokenRefusal.WrongApplication },
        { "scp", "openid access_as_user_admin", TokenRefusal.NotAPerson },
        { "acct", "1", TokenRefusal.Guest },
        { "acct", "", TokenRefusal.Guest },
        { "amr", "pwd", TokenRefusal.NoMfa },
        { "amr", "rsa", TokenRefusal.NoMfa },
        { "amr", "MFA", TokenRefusal.NoMfa },
        { "amr", "pwd mfa", TokenRefusal.NoMfa },
    };

    [Theory, MemberData(nameof(Wrong))]
    public void Wrong_evidence_is_refused(string type, string value, TokenRefusal expected)
    {
        var claims = Valid(Contoso);
        claims.RemoveAll(claim => claim.Type == type);
        claims.Add(new(type, value));
        Assert.Equal(expected, Refusal(claims));
    }

    [Fact]
    public void Applications_partner_staff_and_personal_accounts_are_refused()
    {
        Assert.Equal(TokenRefusal.NotAPerson, Refusal([.. Valid(Contoso), new("idtyp", "app")]));
        Assert.Equal(TokenRefusal.PartnerTenant, Refusal(Valid(Partner)));
        Assert.Equal(TokenRefusal.PersonalAccount, Refusal(Valid(new("9188040d-6c67-4c5b-b112-36a304b66dad"))));
        Assert.Equal(TokenRefusal.Invalid, CustomerToken.Read(Valid(Contoso), Guid.Empty, Partner).Refusal);
        Assert.Equal(TokenRefusal.Invalid, CustomerToken.Read(Valid(Contoso), App, Guid.Empty).Refusal);
    }

    [Fact]
    public void Several_scopes_and_partner_roles_in_the_token_change_nothing()
    {
        var claims = Valid(Contoso);
        claims.RemoveAll(claim => claim.Type == "scp");
        claims.AddRange([new("scp", "openid access_as_user"), new("roles", "Partner.Admin"), new("idp", Partner.ToString())]);
        Assert.Equal(CustomerToken.Read(Valid(Contoso), App, Partner), CustomerToken.Read(claims, App, Partner));
    }

    [Fact]
    public void Only_the_listed_changes_are_possible()
    {
        var allowed = new Dictionary<(IdentityState, IdentityChange), IdentityState>
        {
            [(Pending, Approve)] = Approved, [(Pending, Reject)] = Rejected, [(Approved, ChangeRole)] = Approved,
            [(Approved, Suspend)] = Suspended, [(Suspended, Reactivate)] = Approved, [(Approved, Revoke)] = Revoked,
            [(Suspended, Revoke)] = Revoked, [(Revoked, AllowRequest)] = Pending, [(Rejected, AllowRequest)] = Pending,
            [(Approved, ReturnToGuest)] = Revoked
        };
        foreach (var state in Enum.GetValues<IdentityState>())
            foreach (var change in Enum.GetValues<IdentityChange>())
                Assert.Equal(allowed.TryGetValue((state, change), out var next) ? next : null, IdentityStates.After(state, change));
    }

    [Fact]
    public void Turning_sign_in_off_returns_nobody_and_blocked_people_need_an_approval_first()
    {
        var off = new AccessFacts(Approved, CustomerRoles.Viewer, true, true, true, false, false);
        Assert.Null(IdentityStates.RoleOf(off));
        foreach (var state in new[] { Pending, Suspended, Revoked, Rejected }) Assert.Null(IdentityStates.After(state, ReturnToGuest));
        // The way back for a revoked person: ask again, approval, then the return.
        Assert.Equal(Revoked, IdentityStates.After(IdentityStates.After(IdentityStates.After(Revoked, AllowRequest)!.Value, Approve)!.Value, ReturnToGuest));
    }

    [Fact]
    public void Every_condition_is_needed_for_access()
    {
        var open = new AccessFacts(Approved, CustomerRoles.Viewer, true, true, true, true, false);
        Assert.Equal(CustomerRoles.Viewer, IdentityStates.RoleOf(open));
        foreach (var state in Enum.GetValues<IdentityState>().Except([Approved])) Assert.Null(IdentityStates.RoleOf(open with { State = state }));
        Assert.All(new[]
        {
            open with { HasUser = false }, open with { SameTenant = false }, open with { CustomerActive = false },
            open with { SignInEnabled = false }, open with { Hold = true }, open with { Role = null }, open with { Role = "Partner.Admin" },
            open with { Role = "Partner.DeviceOperator" }, open with { Role = "customer.admin" }
        }, facts => Assert.Null(IdentityStates.RoleOf(facts)));
        Assert.All(CustomerRoles.All, role => Assert.Equal(role, IdentityStates.RoleOf(open with { Role = role })));
    }

    private static readonly RestoreFacts Running = new(false, true, Id(7), 7, true, Id(7), 7, false);
    private static readonly RestoreFacts Unused = new(false, false, null, null, false, null, null, false);

    [Fact]
    public void A_running_installation_stays_open_and_catches_up_after_a_crash()
    {
        Assert.Equal(RestoreResult.Normal, RestoreCheck.Evaluate(Running));
        Assert.Equal(RestoreResult.Normal, RestoreCheck.Evaluate(Running with { HasData = false, DatabaseCounter = 0, RecordCounter = 0 }));
        Assert.Equal(RestoreResult.CatchUp, RestoreCheck.Evaluate(Running with { DatabaseCounter = 8 }));
        var first = Unused with { DatabaseInstallation = Id(7), DatabaseCounter = 0 };
        Assert.Equal(RestoreResult.CatchUp, RestoreCheck.Evaluate(first));
        Assert.All(new[] { first with { HasData = true }, first with { DatabaseCounter = 1 }, first with { RecordExists = true }, first with { DatabaseInstallation = Guid.Empty } },
            facts => Assert.Equal(RestoreResult.Hold, RestoreCheck.Evaluate(facts)));
    }

    [Fact]
    public void Only_an_unused_database_or_a_proven_update_starts_counting()
    {
        var failed = Unused with { RecordExists = true, RecordInstallation = Id(7), RecordCounter = 0 };
        Assert.All(new[] { Unused, failed, Unused with { HasData = true, UpdateInPlace = true }, failed with { HasData = true, UpdateInPlace = true } },
            facts => Assert.Equal(RestoreResult.Initialize, RestoreCheck.Evaluate(facts)));
    }

    [Fact]
    public void A_restored_database_or_doubtful_record_keeps_customers_out()
    {
        var early = Running with { DatabaseInstallation = null, DatabaseCounter = null };
        Assert.All(new[]
        {
            // Older backup on the same server, with and without a counter. An update is no excuse.
            Running with { DatabaseCounter = 6 }, early, early with { UpdateInPlace = true }, early with { HasData = false }, early with { RecordCounter = 0 },
            // Backup from before the counter on a fresh server.
            Unused with { HasData = true },
            // Record lost, damaged, replaced by an older one or from another installation.
            Running with { RecordExists = false, RecordInstallation = null, RecordCounter = null },
            Running with { RecordExists = false, RecordInstallation = null, RecordCounter = null, UpdateInPlace = true },
            Running with { RecordInstallation = null, RecordCounter = null }, Running with { DatabaseCounter = 9 },
            Running with { RecordExists = false }, Unused with { RecordInstallation = Id(7), RecordCounter = 0 },
            Unused with { RecordExists = true, RecordInstallation = Guid.Empty, RecordCounter = 0 },
            Running with { RecordInstallation = Id(8) }, Unused with { RecordExists = true }, Unused with { RecordExists = true, HasData = true, UpdateInPlace = true },
            // Values that cannot be right.
            Running with { DatabaseCounter = -1, RecordCounter = -1 }, Running with { DatabaseCounter = null }, Running with { DatabaseInstallation = null },
            Running with { DatabaseInstallation = Guid.Empty, RecordInstallation = Guid.Empty }, Running with { DatabaseCounter = long.MaxValue, RecordCounter = 0 },
        }, facts => Assert.Equal(RestoreResult.Hold, RestoreCheck.Evaluate(facts)));
    }

    [Fact]
    public void A_set_hold_beats_every_counter()
    {
        Assert.All(new[] { Running, Running with { DatabaseCounter = 8 }, Unused, Unused with { HasData = true, UpdateInPlace = true } },
            facts => Assert.Equal(RestoreResult.Hold, RestoreCheck.Evaluate(facts with { HoldSet = true })));
    }
}

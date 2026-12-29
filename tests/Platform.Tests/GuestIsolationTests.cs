using System.Text.Json;
using System.Text.RegularExpressions;
using Platform.Core.Modules.GuestIsolation;
using static Platform.Core.Modules.GuestIsolation.Status;

namespace Platform.Tests;

public sealed class GuestIsolationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static readonly Guid User = Id(1), Group = Id(2), Nested = Id(3), App = Id(4), Other = Id(5);
    private static Read<T> Good<T>(T value) => new Read<T>.Success(Now, value);
    private static readonly Targets None = new(false, [], [], [], []);
    private static readonly Policy Block = new(PolicyState.On, None with { Groups = [Group] }, None,
        ["All"], [App.ToString()], ["all"], Condition.Unrestricted, Operator.Or, ["block"], null, false);
    private static readonly Policy Mfa = Block with { Resources = [App.ToString()], Exceptions = [], Grants = ["mfa"] };
    private static readonly Policy Legacy = Block with { Exceptions = [], Clients = ["exchangeActiveSync", "other"] };
    private static readonly Assignment Customer = new(User, "Customer.Viewer");
    private static readonly Application Portal = new(App, true, true, Good<Assignment[]>([Customer]));
    private static readonly Application Second = new(Other, true, true, Good<Assignment[]>([]));
    private static readonly Guest Account = new(true, true, true, true, GuestType.B2BCollaborationGuest);
    private static readonly Confirmation Statement = new(Baseline.EnableEnforcement, "tester", Now);
    private static readonly Evidence Valid = new(User, Group, App, Good(Account), Good<Guid[]>([Group, Nested]),
        Good<DirectoryRole[]>([]), Good<DirectoryRole[]>([]), Good(true), Good<Application[]>([Portal, Second]),
        Good<Policy[]>([Block, Mfa, Legacy]), Statement);

    private static Assessment Run(Evidence evidence) => Isolation.Evaluate(evidence, Now);

    [Fact]
    public void Guide_templates_parse_and_start_in_report_only()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Platform.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var guide = File.ReadAllText(Path.Combine(root.FullName, "docs", "GUEST-ISOLATION.md"));
        var policies = Regex.Matches(guide, "```json(.*?)```", RegexOptions.Singleline);
        Assert.Equal(3, policies.Count);
        foreach (Match policy in policies)
        {
            using var json = JsonDocument.Parse(policy.Groups[1].Value);
            Assert.Equal("enabledForReportingButNotEnforced", json.RootElement.GetProperty("state").GetString());
        }
    }

    [Fact]
    public void Every_required_read_must_be_complete_and_recent()
    {
        void Exercise<T>(T data, Func<Read<T>?, Evidence> replace, Control control)
        {
            Assert.True(Run(replace(new Read<T>.Success(Now.AddDays(-1), data))).ActivationAllowed);
            Read<T>?[] bad = [null, new Read<T>.Incomplete(Now), new Read<T>.Success(Now.AddTicks(1), data),
                new Read<T>.Success(Now.AddDays(-1).AddTicks(-1), data),
                .. Enum.GetValues<Failure>().Select(kind => new Read<T>.Failed(Now, kind))];
            foreach (var read in bad)
            {
                var result = Run(replace(read));
                Assert.False(result.ActivationAllowed);
                Assert.Equal(NotVerifiable, result.Controls[control].Status);
            }
        }

        Exercise(Account, r => Valid with { Account = r }, Control.Account);
        Exercise<Guid[]>([Group], r => Valid with { TransitiveGroups = r }, Control.Membership);
        Exercise<DirectoryRole[]>([], r => Valid with { Active = r }, Control.ActiveRoles);
        Exercise<DirectoryRole[]>([], r => Valid with { Eligible = r }, Control.EligibleRoles);
        Exercise(true, r => Valid with { RestrictedVisibility = r }, Control.Visibility);
        Exercise<Application[]>([Portal, Second], r => Valid with { Applications = r }, Control.OtherApps);
        Exercise<Assignment[]>([Customer], r => Valid with
            { Applications = Good<Application[]>([Portal with { Assignments = r }, Second]) }, Control.Portal);
        Exercise<Assignment[]>([], r => Valid with
            { Applications = Good<Application[]>([Portal, Second with { Assignments = r }]) }, Control.OtherApps);
        Exercise<Policy[]>([Block, Mfa, Legacy], r => Valid with { Policies = r }, Control.Block);
        // A null strength means that the policy has none.
        Exercise<Combination[]>([Combination.MultiFactor], r => Valid with
            { Policies = Good<Policy[]>([Block, Mfa with { Grants = [], Strength = r ?? new Read<Combination[]>.Incomplete(Now) }, Legacy]) }, Control.Mfa);
    }

    [Fact]
    public void Manual_statement_and_blind_spots_stay_separate()
    {
        var result = Run(Valid with { Baseline = Statement with { At = Now.AddDays(-90) } });
        Assert.True(result.ActivationAllowed);
        Assert.Equal("Simulated", result.EvidenceSource);
        Assert.Equal([Nested], result.OtherGroups);
        Assert.All(result.Controls.Values, r => Assert.Equal(Enforced, r.Status));
        foreach (var label in new[] { "Hidden", "PIM", "ownership", "Azure", "SharePoint", "Teams", "own accounts" })
            Assert.Contains(result.NotChecked, item => item.Contains(label));
        Confirmation?[] invalid = [null, Statement with { By = " " }, Statement with { At = Now.AddTicks(1) },
            Statement with { At = Now.AddDays(-90).AddTicks(-1) }, Statement with { Setting = Baseline.Disable },
            Statement with { Setting = Baseline.Customize }, Statement with { Setting = Baseline.Unknown }];
        foreach (var statement in invalid)
            Assert.False(Run(Valid with { Baseline = statement }).ActivationAllowed);
    }

    [Fact]
    public void Audience_is_resolved_for_the_guest_and_exclusions_win()
    {
        foreach (var target in new[] { None with { All = true }, None with { Users = [User] },
            None with { Groups = [Group] }, None with { Groups = [Nested] }, None with { Guests = [Account.Type] },
            None with { Roles = [Other] } })
        {
            var evidence = Valid with { Active = Good<DirectoryRole[]>([new(Nested, Other)]) };
            foreach (var exclude in new[] { true, false })
            {
                var policy = Block with { Include = target, Exclude = exclude ? target : None };
                var result = Run(evidence with { Policies = Good<Policy[]>([policy]) });
                Assert.Equal(exclude ? NotEnforced : Enforced, result.Controls[Control.Block].Status);
            }
        }
    }

    [Fact]
    public void Policy_traps_do_not_prove_coverage()
    {
        (Control Control, Policy Policy, Status Status)[] cases = [
            (Control.Block, Block with { State = PolicyState.Off }, NotEnforced),
            (Control.Block, Block with { Include = None with { Groups = [Other] } }, NotEnforced),
            (Control.Block, Block with { Include = None with { Unknown = true } }, NotVerifiable),
            (Control.Block, Block with { Exclude = None with { Unknown = true } }, NotVerifiable),
            (Control.Block, Block with { Exceptions = [App.ToString(), Other.ToString()] }, NotEnforced),
            (Control.Block, Block with { Exceptions = ["Office365"] }, NotEnforced),
            (Control.Block, Block with { Resources = [] }, NotEnforced),
            (Control.Block, Block with { Clients = ["browser"] }, NotVerifiable),
            (Control.Block, Block with { Clients = ["all", "future"] }, NotVerifiable),
            (Control.Block, Block with { Condition = Condition.AppFilter }, NotVerifiable),
            (Control.Block, Block with { Condition = Condition.Unknown }, NotVerifiable),
            (Control.Block, Block with { Condition = Condition.Narrowed }, NotVerifiable),
            (Control.Block, Block with { State = (PolicyState)99 }, NotVerifiable),
            (Control.Mfa, Mfa with { Grants = ["mfa", "compliantDevice"] }, NotEnforced),
            (Control.Mfa, Mfa with { Grants = [] }, NotEnforced),
            (Control.Mfa, Mfa with { Grants = [], Strength = Good<Combination[]>([]) }, NotVerifiable),
            (Control.Mfa, Mfa with { Grants = [], 
                Strength = Good<Combination[]>([Combination.MultiFactor, Combination.SingleFactor]) }, NotEnforced),
            (Control.Legacy, Block, NotEnforced),
            (Control.Legacy, Legacy with { Clients = ["other"] }, NotVerifiable)
        ];
        foreach (var (control, policy, expected) in cases)
            Assert.Equal(expected, Run(Valid with { Policies = Good<Policy[]>([policy]) }).Controls[control].Status);
        foreach (var (control, policy) in new[] { (Control.Block, Block), (Control.Mfa, Mfa), (Control.Legacy, Legacy) })
        {
            var report = policy with { State = PolicyState.ReportOnly };
            Assert.Equal(ReportOnly, Run(Valid with { Policies = Good<Policy[]>([report]) }).Controls[control].Status);
            foreach (var pair in new Policy[][] { [policy, report], [report, policy] })
                Assert.Equal(Enforced, Run(Valid with { Policies = Good(pair) }).Controls[control].Status);
        }
    }

    [Fact]
    public void Account_memberships_and_assignments_are_checked_individually()
    {
        foreach (var guest in new[] { Account with { IsGuest = false }, Account with { Enabled = false },
            Account with { Accepted = false }, Account with { EntraIssuer = false } })
            Assert.False(Run(Valid with { Account = Good(guest) }).ActivationAllowed);
        foreach (var principal in new[] { User, Nested })
        {
            var roles = Good<DirectoryRole[]>([new(principal, Other)]);
            Assert.False(Run(Valid with { Active = roles }).ActivationAllowed);
            Assert.False(Run(Valid with { Eligible = roles }).ActivationAllowed);
            var grants = Good<Assignment[]>([Customer, new(principal, "Partner.Admin")]);
            Assert.False(Run(Valid with { Applications = Good<Application[]>([Portal with { Assignments = grants }, Second]) }).ActivationAllowed);
            Assert.False(Run(Valid with { Applications = Good<Application[]>([Portal,
                Second with { Assignments = Good<Assignment[]>([new(principal, null)]) }]) }).ActivationAllowed);
        }
        foreach (var app in new[] { Portal with { Enabled = false }, Portal with { AssignmentRequired = false },
            Portal with { Assignments = Good<Assignment[]>([]) } })
            Assert.False(Run(Valid with { Applications = Good<Application[]>([app, Second]) }).ActivationAllowed);
        var groupOnly = Portal with { Assignments = Good<Assignment[]>([Customer with { Principal = Nested }]) };
        Assert.Equal(NotVerifiable, Run(Valid with { Applications = Good<Application[]>([groupOnly, Second]) }).Controls[Control.Portal].Status);
        Assert.False(Run(Valid with { RestrictedVisibility = Good(false) }).ActivationAllowed);
        Assert.False(Run(Valid with { Applications = Good<Application[]>([]) }).ActivationAllowed);
        Assert.False(Run(Valid with { Policies = Good<Policy[]>([]) }).ActivationAllowed);
        Assert.False(Run(Valid with { TransitiveGroups = Good<Guid[]>([]) }).ActivationAllowed);
    }

    [Fact]
    public void The_full_policy_set_names_the_real_gap()
    {
        Result Of(Control control, params Policy[] policies) => Run(Valid with { Policies = Good(policies) }).Controls[control];
        var strength = Mfa with { Grants = [], Strength = Good<Combination[]>([Combination.MultiFactor]) };
        var wide = Block with { Exceptions = [App.ToString(), Other.ToString()] };
        foreach (var mfa in new[] { Mfa, strength, strength with { Exclude = None with { Unknown = true } } })
        {
            Assert.Equal("resources.scope", Of(Control.Block, wide, mfa, Legacy).Reason);
            Assert.Equal("resources.scope", Of(Control.Block, mfa, Legacy, wide).Reason);
            Assert.Equal("policy.absent", Of(Control.Block, mfa, Legacy).Reason);
        }
        var device = Block with { Grants = ["compliantDevice"] };
        Assert.Equal("resources.scope", Of(Control.Block, device, wide).Reason);
        Assert.Equal(Enforced, Of(Control.Mfa, Block, strength, Legacy).Status);
        Assert.Contains("Hidden", Of(Control.Block, Block).Message);
    }

    [Fact]
    public void Attached_strength_and_unsupported_settings_never_pass_silently()
    {
        var weak = Mfa with { Operator = Operator.And, Strength = Good<Combination[]>([Combination.SingleFactor]) };
        foreach (var mfa in new[] { weak, weak with { Operator = Operator.Or }, Mfa with { Unsupported = true } })
            Assert.False(Run(Valid with { Policies = Good<Policy[]>([Block, mfa, Legacy]) }).ActivationAllowed);
        Assert.False(Run(Valid with { Policies = Good<Policy[]>([Block with { Unsupported = true }, Mfa, Legacy]) }).ActivationAllowed);
    }

    [Fact]
    public void Broken_evidence_is_closed_and_does_not_crash()
    {
        Evidence[] broken = [
            Valid with { Active = Good<DirectoryRole[]>([null!]) },
            Valid with { Eligible = Good<DirectoryRole[]>([null!]) },
            Valid with { Active = Good<DirectoryRole[]>([new(Guid.Empty, Other)]) },
            Valid with { Eligible = Good<DirectoryRole[]>([new(Guid.Empty, Other)]) },
            Valid with { Applications = Good<Application[]>([null!]) },
            Valid with { Applications = Good<Application[]>([Portal]) },
            Valid with { Applications = Good<Application[]>([Portal with { Assignments = Good<Assignment[]>([null!]) }, Second]) },
            Valid with { Policies = Good<Policy[]>([null!]) },
            Valid with { TransitiveGroups = Good<Guid[]>(null!) },
            Valid with { Account = Good(Account with { Type = GuestType.Unknown }) },
            Valid with { Account = Good(Account with { Type = (GuestType)99 }) },
            Valid with { Account = Good(Account with { Type = GuestType.B2BDirectConnectUser }) },
            Valid with { PortalAppId = Group },
            .. new[] { Block with { Include = null! }, Block with { Exclude = None with { Users = null! } }, Block with { Resources = null! },
                Block with { Exceptions = [null!] }, Block with { Clients = null! }, Block with { Grants = null! } }
                .Select(policy => Valid with { Policies = Good<Policy[]>([policy, Mfa, Legacy]) })];
        foreach (var evidence in broken) Assert.False(Run(evidence).ActivationAllowed);
        Assert.True(Run(Valid with { Policies = Good<Policy[]>([Block with { Grants = null! }, Block, Mfa, Legacy]) }).ActivationAllowed);

        var hiddenRole = Valid with { Active = Good<DirectoryRole[]>([new(Guid.Empty, Other)]),
            Policies = Good<Policy[]>([Block with { Exclude = None with { Roles = [Other] } }, Mfa, Legacy]) };
        Assert.Equal(NotVerifiable, Run(hiddenRole).Controls[Control.Block].Status);
        Assert.Empty(Run(Valid with { TransitiveGroups = Good<Guid[]>([Guid.Empty, Group]) }).OtherGroups);
        Assert.Empty(Run(Valid with { PortalAppId = Group }).OtherGroups);
        var open = new Application(App, false, false, Good<Assignment[]>([Customer with { Principal = Nested }]));
        Assert.Equal("portal.assignment", Run(Valid with { Applications = Good<Application[]>([open, Second]) }).Controls[Control.Portal].Reason);
    }
}

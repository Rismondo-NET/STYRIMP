using Platform.Core.Services;

namespace Platform.Tests;

public sealed class MspAppTrialTests
{
    private const string Partner = "00000000-0000-0000-0000-000000000001";
    private const string NewApp = "00000000-0000-0000-0000-00000000000a";
    private const string OldApp = "00000000-0000-0000-0000-00000000000b";
    private const string Person = "00000000-0000-0000-0000-0000000000c1";
    private const string Other = "00000000-0000-0000-0000-0000000000c2";
    private const string Foreign = "https://sts.windows.net/00000000-0000-0000-0000-000000000003/";
    private static readonly DateTimeOffset Start = new(2027, 1, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly MspTrialTicket Ticket = new(Guid.Parse(NewApp), Guid.Parse(Person), Start);

    private static string[] List(string values) => values == "" ? [] : values.Split(',');

    private static MspTrialClaims Token(string aud = NewApp, string client = NewApp, string tid = Partner, string oid = Person,
        string roles = "Partner.Admin", string scp = "access_as_user", string idtyp = "", string acct = "0", string idp = "",
        string? iat = null) => new(List(aud), List(client), List(tid), List(oid), List(roles), List(scp), List(idtyp),
        List(acct), List(idp), List(iat ?? Start.AddSeconds(20).ToUnixTimeSeconds().ToString()));

    private static MspTrialRefusal? Check(MspTrialClaims token, int afterSeconds = 60, string partner = Partner) =>
        MspAppTrial.Check(token, Ticket, Guid.Parse(partner), Start.AddSeconds(afterSeconds));

    [Fact]
    public void Fresh_member_administrator_of_the_new_app_passes()
    {
        Assert.Null(Check(Token()));
        Assert.Null(Check(Token(aud: "api://" + NewApp)));
        Assert.Null(Check(Token(roles: "Partner.DeviceOperator,Partner.Admin", scp: "openid access_as_user", idtyp: "user",
            idp: "https://sts.windows.net/" + Partner + "/")));
    }

    [Theory]
    [InlineData(OldApp)]
    [InlineData("api://" + OldApp)]
    [InlineData("")]
    [InlineData(NewApp + "," + OldApp)]
    [InlineData(NewApp + "," + NewApp)]
    [InlineData("api://" + NewApp + "/")]
    [InlineData("API://" + NewApp)]
    [InlineData("00000000-0000-0000-0000-00000000000A")]
    [InlineData("https://graph.microsoft.com")]
    public void Token_for_another_audience_is_refused(string audience) =>
        Assert.Equal(MspTrialRefusal.WrongApp, Check(Token(aud: audience)));

    [Theory]
    [InlineData(OldApp)]
    [InlineData("")]
    [InlineData(NewApp + "," + OldApp)]
    [InlineData("not-an-id")]
    public void Token_requested_by_another_client_is_refused(string client) =>
        Assert.Equal(MspTrialRefusal.WrongClient, Check(Token(client: client)));

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000003")]
    [InlineData("")]
    [InlineData(Partner + "," + Partner)]
    [InlineData("9188040d-6c67-4c5b-b112-36a304b66dad")]
    public void Token_of_another_directory_is_refused(string tenant) =>
        Assert.Equal(MspTrialRefusal.WrongTenant, Check(Token(tid: tenant)));

    [Fact]
    public void Unconfigured_partner_directory_is_refused() =>
        Assert.Equal(MspTrialRefusal.WrongTenant, Check(Token(tid: Guid.Empty.ToString()), partner: "00000000-0000-0000-0000-000000000000"));

    [Theory]
    [InlineData(Other)]
    [InlineData("")]
    [InlineData(Person + "," + Other)]
    public void Another_account_is_refused(string oid) =>
        Assert.Equal(MspTrialRefusal.OtherPerson, Check(Token(oid: oid)));

    [Theory]
    [InlineData("1", "")]
    [InlineData("0", Foreign)]
    [InlineData("0", "live.com")]
    [InlineData("0,1", "")]
    [InlineData("", Foreign)]
    public void Guest_is_refused_whatever_role_it_holds(string acct, string idp) =>
        Assert.Equal(MspTrialRefusal.Guest, Check(Token(acct: acct, idp: idp)));

    [Theory]
    [InlineData("")]
    [InlineData("0,0")]
    [InlineData("00")]
    [InlineData("true")]
    public void App_without_a_usable_acct_claim_is_refused(string acct) =>
        Assert.Equal(MspTrialRefusal.MembershipUnknown, Check(Token(acct: acct)));

    [Theory]
    [InlineData("")]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("partner.admin")]
    [InlineData("Partner.Admin ")]
    [InlineData("Customer.Admin")]
    public void Exact_administrator_role_is_required(string roles) =>
        Assert.Equal(MspTrialRefusal.NoAdminRole, Check(Token(roles: roles)));

    [Theory]
    [InlineData("", "")]
    [InlineData("openid", "")]
    [InlineData("access_as_user,access_as_user", "")]
    [InlineData("Access_As_User", "")]
    [InlineData("access_as_user", "app")]
    [InlineData("access_as_user", "user,app")]
    public void App_only_or_unscoped_token_is_refused(string scp, string idtyp) =>
        Assert.Equal(MspTrialRefusal.NotDelegated, Check(Token(scp: scp, idtyp: idtyp)));

    [Theory]
    [InlineData(-601, 60, false)] // issued before this trial could have produced it
    [InlineData(-600, 60, true)]
    [InlineData(0, 60, true)]
    [InlineData(360, 60, true)]   // five minutes ahead of this server
    [InlineData(361, 60, false)]
    public void Only_a_token_of_this_trial_counts(int issuedAfterStart, int checkedAfterStart, bool accepted)
    {
        var result = Check(Token(iat: Start.AddSeconds(issuedAfterStart).ToUnixTimeSeconds().ToString()), checkedAfterStart);
        Assert.Equal(accepted ? null : MspTrialRefusal.NotFresh, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,2")]
    [InlineData("-5")]
    [InlineData("12.5")]
    [InlineData("soon")]
    [InlineData("99999999999999999999")]
    [InlineData("9223372036854775807")]
    public void Unreadable_issue_time_is_refused(string iat) =>
        Assert.Equal(MspTrialRefusal.NotFresh, Check(Token(iat: iat)));

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(900, true)]
    [InlineData(901, false)]
    public void Trial_ends_after_fifteen_minutes(int afterSeconds, bool accepted) =>
        Assert.Equal(accepted ? null : MspTrialRefusal.Expired, Check(Token(), afterSeconds));

    [Fact]
    public void Ticket_without_app_or_person_never_passes()
    {
        var now = Start.AddMinutes(1);
        Assert.Equal(MspTrialRefusal.Expired, MspAppTrial.Check(Token(), Ticket with { ClientId = Guid.Empty }, Guid.Parse(Partner), now));
        Assert.Equal(MspTrialRefusal.Expired, MspAppTrial.Check(Token(), Ticket with { Actor = Guid.Empty }, Guid.Parse(Partner), now));
    }

    [Fact]
    public void Wrong_app_is_reported_before_role_and_membership() =>
        Assert.Equal(MspTrialRefusal.WrongApp, Check(Token(aud: OldApp, roles: "", acct: "1")));

    [Fact]
    public void Every_refusal_has_a_plain_text_with_a_next_step()
    {
        foreach (var refusal in Enum.GetValues<MspTrialRefusal>())
        {
            var text = MspAppTrial.Message(refusal);
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain("Oops", text);
            Assert.EndsWith(".", text);
        }
        Assert.Equal(Enum.GetValues<MspTrialRefusal>().Length,
            Enum.GetValues<MspTrialRefusal>().Select(MspAppTrial.Message).Distinct().Count());
    }

    [Fact]
    public void Audience_rule_never_accepts_an_empty_app() =>
        Assert.False(MspAppTrial.IsAudience([Guid.Empty.ToString()], Guid.Empty));

    // State machine. Actor is the Entra object ID of the signed-in administrator, null over SSH.
    private static readonly Guid Admin = Guid.Parse(Person);
    private static readonly Guid Colleague = Guid.Parse(Other);
    private static readonly MspAppFacts None = new(false, false);
    private static readonly MspAppFacts Prepared = new(true, false);
    private static readonly MspAppFacts Proven = new(true, false, new("prepared", Admin, Start));
    private static readonly MspAppFacts Waiting = new(false, true, ConfirmBy: Start.AddMinutes(30));
    private static readonly MspAppFacts Active = new(false, true);
    private static readonly MspAppFacts BackProven = new(false, true, new("previous", Admin, Start));

    private static string? InConsole(string step, MspAppFacts app, Guid? actor = null, int afterSeconds = 60) =>
        MspAppTrial.Refuse(step, app, actor ?? Admin, false, Start.AddSeconds(afterSeconds));

    private static string? OverSsh(string step, MspAppFacts app, int afterSeconds = 60) =>
        MspAppTrial.Refuse(step, app, null, true, Start.AddSeconds(afterSeconds));

    [Fact]
    public void Switch_needs_a_passed_trial_of_the_prepared_app()
    {
        Assert.Equal(MspAppTrial.TrialRequired, InConsole("switch", Prepared));
        Assert.Equal(MspAppTrial.TrialRequired, InConsole("switch", Prepared with { Proof = new("previous", Admin, Start) }));
        Assert.Equal(MspAppTrial.TrialRequired, InConsole("switch", Prepared with { Proof = new("prepared", Guid.Empty, Start) }, Guid.Empty));
        Assert.Null(InConsole("switch", Proven));
        Assert.Equal(MspAppTrial.Conflict, InConsole("switch", None));
        Assert.Equal(MspAppTrial.Conflict, InConsole("switch", BackProven));
    }

    [Fact]
    public void Proof_belongs_to_one_administrator_for_fifteen_minutes()
    {
        Assert.Equal(MspAppTrial.TrialOtherPerson, InConsole("switch", Proven, Colleague));
        Assert.Null(InConsole("switch", Proven, afterSeconds: 900));
        Assert.Equal(MspAppTrial.TrialExpired, InConsole("switch", Proven, afterSeconds: 901));
        Assert.Equal(MspAppTrial.TrialExpired, InConsole("switch", Proven, afterSeconds: -1));
        Assert.Equal(MspAppTrial.TrialOtherPerson, InConsole("back", BackProven, Colleague));
        Assert.Equal(MspAppTrial.TrialExpired, InConsole("back", BackProven, afterSeconds: 901));
    }

    [Fact]
    public void Ssh_cannot_use_a_trial_and_has_its_own_steps()
    {
        Assert.Equal(MspAppTrial.TrialRequired, OverSsh("switch", Proven));
        Assert.Equal(MspAppTrial.ConsoleOnly, OverSsh("trial", Prepared));
        Assert.Null(OverSsh("force-switch", Prepared));
        Assert.Null(OverSsh("force-back", Active));
        Assert.Null(OverSsh("force-back", Waiting));
        Assert.Null(OverSsh("back", Waiting));
        Assert.Equal(MspAppTrial.SshOnly, InConsole("force-switch", Proven));
        Assert.Equal(MspAppTrial.SshOnly, InConsole("force-back", BackProven));
        Assert.Equal(MspAppTrial.Conflict, OverSsh("force-switch", Active));
        Assert.Equal(MspAppTrial.Conflict, OverSsh("force-back", Prepared));
    }

    [Fact]
    public void Going_back_in_the_console_needs_a_trial_of_the_previous_app()
    {
        Assert.Equal(MspAppTrial.TrialRequired, InConsole("back", Active));
        Assert.Equal(MspAppTrial.TrialRequired, InConsole("back", Active with { Proof = new("prepared", Admin, Start) }));
        Assert.Null(InConsole("back", BackProven));
        Assert.Equal(MspAppTrial.Conflict, InConsole("back", Proven));
        Assert.Equal(MspAppTrial.Conflict, InConsole("back", None));
    }

    [Fact]
    public void Unconfirmed_switch_blocks_everything_but_confirmation_and_recovery()
    {
        foreach (var step in new[] { "prepare", "trial", "back", "finish" })
            Assert.Equal(MspAppTrial.Unconfirmed, InConsole(step, Waiting));
        Assert.Equal(MspAppTrial.Unconfirmed, OverSsh("finish", Waiting));
        Assert.Null(InConsole("confirm", Waiting));
        Assert.Null(InConsole("confirm", Waiting, afterSeconds: 3600));
        Assert.Null(InConsole("review", Waiting));
        Assert.Equal(MspAppTrial.Conflict, InConsole("confirm", Active));
        Assert.Equal(MspAppTrial.Conflict, InConsole("confirm", Prepared));
    }

    [Theory]
    [InlineData(1799, false)]
    [InlineData(1800, false)]
    [InlineData(1801, true)]
    public void Unconfirmed_switch_returns_only_after_its_deadline(int afterSeconds, bool reverts) =>
        Assert.Equal(reverts ? null : MspAppTrial.Conflict, InConsole("revert", Waiting, afterSeconds: afterSeconds));

    [Fact]
    public void Nothing_returns_without_a_waiting_switch_and_a_previous_app()
    {
        Assert.Equal(MspAppTrial.Conflict, InConsole("revert", Active, afterSeconds: 7200));
        Assert.Equal(MspAppTrial.Conflict, InConsole("revert", new(false, false, ConfirmBy: Start), afterSeconds: 7200));
    }

    [Fact]
    public void Only_a_console_switch_waits_for_a_sign_in()
    {
        Assert.Equal(Start + MspAppTrial.ConfirmWindow, MspAppTrial.ConfirmDeadline("switch", false, Start));
        Assert.Null(MspAppTrial.ConfirmDeadline("switch", true, Start));
        Assert.Null(MspAppTrial.ConfirmDeadline("force-switch", true, Start));
        Assert.Null(MspAppTrial.ConfirmDeadline("back", false, Start));
    }

    [Fact]
    public void Remaining_steps_follow_the_stored_pairs()
    {
        Assert.Null(InConsole("prepare", None));
        Assert.Equal(MspAppTrial.Conflict, InConsole("prepare", Prepared));
        Assert.Equal(MspAppTrial.Conflict, InConsole("prepare", Active));
        Assert.Null(InConsole("discard", Proven));
        Assert.Equal(MspAppTrial.Conflict, InConsole("discard", Active));
        Assert.Null(InConsole("trial", Prepared));
        Assert.Null(InConsole("trial", Active));
        Assert.Equal(MspAppTrial.Conflict, InConsole("trial", None));
        Assert.Equal(MspAppTrial.ConsoleOnly, MspAppTrial.Refuse("trial", Prepared, null, false, Start));
        Assert.Null(InConsole("finish", Active));
        Assert.Equal(MspAppTrial.Conflict, InConsole("finish", Prepared));
        Assert.Equal(MspAppTrial.Conflict, InConsole("review", None));
        Assert.Equal(MspAppTrial.Conflict, InConsole("delete-everything", Active));
        Assert.Equal("prepared", MspAppTrial.Target(Prepared));
        Assert.Equal("previous", MspAppTrial.Target(Active));
        Assert.Null(MspAppTrial.Target(None));
    }

    [Fact]
    public void Entry_with_a_prepared_and_a_previous_pair_allows_nothing()
    {
        var broken = new MspAppFacts(true, true, new("prepared", Admin, Start));
        foreach (var step in new[] { "review", "prepare", "discard", "trial", "switch", "back", "finish", "confirm", "revert" })
            Assert.Equal(MspAppTrial.Conflict, InConsole(step, broken));
        Assert.Equal(MspAppTrial.Conflict, OverSsh("force-switch", broken));
        Assert.Equal(MspAppTrial.Conflict, OverSsh("force-back", broken));
    }
}

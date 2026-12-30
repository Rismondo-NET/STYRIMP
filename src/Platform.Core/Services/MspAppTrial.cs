namespace Platform.Core.Services;

public enum MspTrialRefusal
{
    Expired, WrongApp, WrongClient, WrongTenant, OtherPerson, Guest, MembershipUnknown, NoAdminRole, NotDelegated, NotFresh
}

/// <summary>
/// Claims of an access token whose signature, issuer and lifetime the caller has already validated for the
/// partner directory. Each list holds every value of that claim, so a repeated claim stays visible.
/// </summary>
public sealed record MspTrialClaims(
    IReadOnlyList<string> Audience, IReadOnlyList<string> Client, IReadOnlyList<string> Tenant,
    IReadOnlyList<string> ObjectId, IReadOnlyList<string> Roles, IReadOnlyList<string> Scopes,
    IReadOnlyList<string> TokenType, IReadOnlyList<string> Acct, IReadOnlyList<string> Idp, IReadOnlyList<string> IssuedAt);

/// <summary>One trial sign-in: the app pair under test and the administrator who started it.</summary>
public sealed record MspTrialTicket(Guid ClientId, Guid Actor, DateTimeOffset StartedAt);

/// <summary>A passed trial. Target is "prepared" or "previous". Actor is the Entra object ID.</summary>
public sealed record MspProof(string Target, Guid Actor, DateTimeOffset At);

/// <summary>What the stored entry says. A prepared and a previous pair never exist together.</summary>
public sealed record MspAppFacts(bool Prepared, bool Previous, MspProof? Proof = null, DateTimeOffset? ConfirmBy = null);

/// <summary>Rules for replacing STYRIMP - MSP. No storage, no clock and no token parsing.</summary>
public static class MspAppTrial
{
    public const string Admin = "Partner.Admin";
    public const string Scope = "access_as_user";
    public const string Conflict = "APP_REPLACEMENT_CONFLICT";
    public const string TrialRequired = "APP_TRIAL_REQUIRED";
    public const string TrialExpired = "APP_TRIAL_EXPIRED";
    public const string TrialOtherPerson = "APP_TRIAL_OTHER_PERSON";
    public const string Unconfirmed = "APP_SWITCH_UNCONFIRMED";
    public const string ConsoleOnly = "APP_CONSOLE_ONLY";
    public const string SshOnly = "APP_SSH_ONLY";

    public static readonly TimeSpan TrialLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ProofLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ConfirmWindow = TimeSpan.FromMinutes(30);
    // The same tolerances as the staff proof. How far Entra sets iat back is not documented.
    public static readonly TimeSpan IssuedBefore = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>The one audience rule for the active app and for the app under trial.</summary>
    public static bool IsAudience(IEnumerable<string> audiences, Guid clientId)
    {
        if (clientId == Guid.Empty || audiences.ToArray() is not [var audience]) return false;
        var id = clientId.ToString("D");
        return audience == id || audience == "api://" + id;
    }

    public static MspTrialRefusal? Check(MspTrialClaims token, MspTrialTicket ticket, Guid partnerTenant, DateTimeOffset now)
    {
        if (ticket.ClientId == Guid.Empty || ticket.Actor == Guid.Empty ||
            now < ticket.StartedAt || now > ticket.StartedAt + TrialLifetime) return MspTrialRefusal.Expired;
        if (!IsAudience(token.Audience, ticket.ClientId)) return MspTrialRefusal.WrongApp;
        if (!Only(token.Client, ticket.ClientId)) return MspTrialRefusal.WrongClient;
        if (partnerTenant == Guid.Empty || !Only(token.Tenant, partnerTenant)) return MspTrialRefusal.WrongTenant;
        if (!Only(token.ObjectId, ticket.Actor)) return MspTrialRefusal.OtherPerson;
        switch (StaffMembership.Classify(token.Acct, token.Idp, partnerTenant.ToString("D")))
        {
            case StaffMembershipClass.Guest: return MspTrialRefusal.Guest;
            case StaffMembershipClass.Unknown: return MspTrialRefusal.MembershipUnknown;
        }
        if (!token.Roles.Contains(Admin, StringComparer.Ordinal)) return MspTrialRefusal.NoAdminRole;
        if (token.TokenType.Count != 0 && token.TokenType is not ["user"] ||
            token.Scopes is not [var scopes] || !scopes.Split(' ').Contains(Scope, StringComparer.Ordinal))
            return MspTrialRefusal.NotDelegated;
        if (token.IssuedAt is not [var text] || !long.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) ||
            seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) return MspTrialRefusal.NotFresh;
        var issued = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return issued < ticket.StartedAt - IssuedBefore || issued > now + ClockSkew ? MspTrialRefusal.NotFresh : null;
    }

    private static bool Only(IReadOnlyList<string> values, Guid expected) =>
        values is [var value] && Guid.TryParseExact(value, "D", out var id) && id == expected;

    /// <summary>Which pair a trial sign-in would test.</summary>
    public static string? Target(MspAppFacts app) => app.Prepared ? "prepared" : app.Previous ? "previous" : null;

    /// <summary>A console switch waits for the first administrator sign-in. Recovery over SSH never waits.</summary>
    public static DateTimeOffset? ConfirmDeadline(string step, bool ssh, DateTimeOffset now) =>
        step == "switch" && !ssh ? now + ConfirmWindow : null;

    /// <summary>Returns null when the step may run, otherwise the error code. actor is the Entra object ID.</summary>
    public static string? Refuse(string step, MspAppFacts app, Guid? actor, bool ssh, DateTimeOffset now)
    {
        if (app.Prepared && app.Previous) return Conflict;
        var waiting = app.ConfirmBy.HasValue;
        return step switch
        {
            "review" => app.Prepared || app.Previous ? null : Conflict,
            "prepare" => waiting ? Unconfirmed : app.Prepared || app.Previous ? Conflict : null,
            "discard" => app.Prepared ? null : Conflict,
            "trial" => ssh || actor is null ? ConsoleOnly : waiting ? Unconfirmed : Target(app) is null ? Conflict : null,
            "switch" => !app.Prepared ? Conflict : ssh ? TrialRequired : Proven(app, "prepared", actor, now),
            "back" => !app.Previous ? Conflict : ssh ? null : waiting ? Unconfirmed : Proven(app, "previous", actor, now),
            "force-switch" => !ssh ? SshOnly : app.Prepared ? null : Conflict,
            "force-back" => !ssh ? SshOnly : app.Previous ? null : Conflict,
            "finish" => !app.Previous ? Conflict : waiting ? Unconfirmed : null,
            "confirm" => waiting ? null : Conflict,
            "revert" => waiting && app.Previous && now > app.ConfirmBy ? null : Conflict,
            _ => Conflict
        };
    }

    private static string? Proven(MspAppFacts app, string target, Guid? actor, DateTimeOffset now) =>
        app.Proof is not { } proof || proof.Target != target || proof.Actor == Guid.Empty ? TrialRequired
        : actor != proof.Actor ? TrialOtherPerson
        : now < proof.At || now > proof.At + ProofLifetime ? TrialExpired : null;

    public static string Message(MspTrialRefusal refusal) => refusal switch
    {
        MspTrialRefusal.Expired => "The trial sign-in took longer than 15 minutes. Start the trial sign-in again.",
        MspTrialRefusal.WrongApp => "Microsoft issued the token for a different app. On the new app, check the Application ID URI api://<client ID> and the scope access_as_user, then start the trial sign-in again.",
        MspTrialRefusal.WrongClient => "The sign-in did not come from the new app. Start the trial sign-in again from App registrations.",
        MspTrialRefusal.WrongTenant => "The sign-in came from a different directory. Register the new app in your partner directory as a single-tenant app.",
        MspTrialRefusal.OtherPerson => "A different account signed in. Start again and sign in with the account you use in STYRIMP now.",
        MspTrialRefusal.Guest => "This account is a guest in the partner directory. Only a member with the Partner.Admin role can confirm the new app.",
        MspTrialRefusal.MembershipUnknown => "The token does not say whether you are a member. In Entra, open the new app > Token configuration and add the optional claim acct to the access token, then start the trial sign-in again.",
        MspTrialRefusal.NoAdminRole => "Your account has no Partner.Admin role on the new app. In Entra > Enterprise apps > the new app > Users and groups, assign Partner Admin to your account, then start the trial sign-in again.",
        MspTrialRefusal.NotDelegated => "The token carries no access_as_user scope for a signed-in person. Check Expose an API on the new app, then start the trial sign-in again.",
        _ => "The sign-in is older than this trial. Start the trial sign-in again."
    };
}

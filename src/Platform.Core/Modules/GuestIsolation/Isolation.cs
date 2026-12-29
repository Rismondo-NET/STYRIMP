using System.Collections;
using Platform.Core.Models;
using static Platform.Core.Modules.GuestIsolation.Status;

namespace Platform.Core.Modules.GuestIsolation;

public enum Status { NotVerifiable, NotEnforced, ReportOnly, Enforced }
public enum Control { Block, Mfa, Legacy, Visibility, Portal, OtherApps, Account, Membership, ActiveRoles, EligibleRoles }
public sealed record Result(Status Status, string Reason, string Message, string NextStep);
public sealed record ManualCheck(bool Confirmed, Confirmation? Statement, string Message);
public sealed record Assessment(IReadOnlyDictionary<Control, Result> Controls, ManualCheck Baseline,
    IReadOnlyList<string> NotChecked, IReadOnlyList<Guid> OtherGroups)
{
    public string EvidenceSource => "Simulated";
    public bool ActivationAllowed => Baseline.Confirmed &&
        Enum.GetValues<Control>().All(c => Controls.TryGetValue(c, out var r) && r.Status == Enforced);
}

public static partial class Isolation
{
    private const string Hidden = " Hidden group memberships were not checked.";
    private static Result Unknown(string code, string message) =>
        new(NotVerifiable, code, message, "Review the evidence and repeat the complete check.");
    private static Result Check(bool passes, string reason, string good, string bad, string fix) =>
        passes ? new(Enforced, "verified", good, "Recheck after changes.") : new(NotEnforced, reason, bad, fix);

    private static Result? Problem<T>(Read<T>? read, DateTimeOffset now) => read switch
    {
        null => Unknown("missing", "This information was not read."),
        Read<T>.Failed f => Unknown($"failed.{(Enum.IsDefined(f.Kind) ? f.Kind : Failure.Unknown)}", "The read failed. Check access and service availability."),
        Read<T>.Incomplete => Unknown("incomplete", "Some pages were not read."),
        { At: var at } when at > now => Unknown("future", "The read time is in the future."),
        { At: var at } when now - at > TimeSpan.FromDays(1) => Unknown("stale", "The information is over 24 hours old."),
        Read<T>.Success { Value: IEnumerable items } when items.Cast<object?>().Contains(null) =>
            Unknown("invalid", "The data is incomplete."),
        Read<T>.Success { Value: not null } => null,
        _ => Unknown("invalid", "The data is incomplete.")
    };

    private static T Value<T>(Read<T>? read) => ((Read<T>.Success)read!).Value;

    public static Assessment Evaluate(Evidence e, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(e);
        var results = new Dictionary<Control, Result>();
        var invalid = e.GuestId == Guid.Empty || e.BlockGroupId == Guid.Empty ||
            e.PortalAppId == Guid.Empty || new[] { e.GuestId, e.BlockGroupId, e.PortalAppId }.Distinct().Count() != 3;
        var membership = Problem(e.TransitiveGroups, now);
        Guid[] groups = membership is null ? Value(e.TransitiveGroups) : [];
        if (groups.Contains(Guid.Empty) || groups.Contains(e.GuestId))
            membership = Unknown("group.invalid", "A group identifier is invalid.");
        var principals = groups.Append(e.GuestId).ToHashSet();
        var account = Problem(e.Account, now);
        if (account is null && (Value(e.Account).Type == GuestType.Unknown || !Enum.IsDefined(Value(e.Account).Type)))
            account = Unknown("account.type", "The type of guest is not known.");
        // A role without a principal could belong to the guest.
        Result? RoleProblem(Read<DirectoryRole[]>? roles) => Problem(roles, now) ??
            (Value(roles).Any(r => r.Principal == Guid.Empty)
                ? Unknown("role.invalid", "A role assignment has no principal identifier.") : null);
        var active = RoleProblem(e.Active);
        results[Control.Account] = account ?? Check(
            Value(e.Account) is { IsGuest: true, Enabled: true, Accepted: true, EntraIssuer: true,
                Type: GuestType.B2BCollaborationGuest },
            "account.invalid", "An enabled Entra guest accepted the invitation.",
            "The account does not meet the guest requirements.", "Check guest type, issuer, sign-in and invitation status.");
        results[Control.Visibility] = Problem(e.RestrictedVisibility, now) ?? Check(
            Value(e.RestrictedVisibility), "visibility.open", "Guest directory access is restricted.",
            "Guests can see additional directory information.", "Review external collaboration settings.");
        results[Control.Membership] = membership ?? Check(groups.Contains(e.BlockGroupId),
            "group.absent", "The guest belongs to the block group.", "The guest is outside the block group.",
            "Finish MFA setup before adding the guest to the group.");

        Result Roles(Read<DirectoryRole[]>? roles) => RoleProblem(roles) ?? membership ??
            Check(!Value(roles).Any(r => principals.Contains(r.Principal)),
                "role.assigned", "No directory role was found.", "A directory role was found.",
                "Review direct and group role assignments and remove guest privileges.");
        results[Control.ActiveRoles] = Roles(e.Active);
        results[Control.EligibleRoles] = Roles(e.Eligible);
        foreach (var control in new[] { Control.Portal, Control.OtherApps })
            results[control] = membership ?? Problem(e.Applications, now) ?? Apps(Value(e.Applications),
                e.PortalAppId, e.GuestId, principals, control == Control.Portal, now);

        foreach (var control in new[] { Control.Block, Control.Mfa, Control.Legacy })
            results[control] = Problem(e.Policies, now) ?? account ?? membership ?? active ??
                Policies(e, principals, control, now);

        foreach (var control in results.Keys.Except([Control.Account, Control.Visibility]))
            results[control] = results[control] with { Message = results[control].Message + Hidden };
        if (invalid)
            foreach (var control in results.Keys)
                results[control] = Unknown("target.invalid", "Check the guest, group and application identifiers.");

        var confirmed = e.Baseline is { Setting: Baseline.EnableEnforcement } b && !string.IsNullOrWhiteSpace(b.By)
            && b.At <= now && now - b.At <= TimeSpan.FromDays(90);
        return new(results, new(confirmed, e.Baseline, confirmed
            ? "Enable enforcement was stated by an administrator, not independently checked."
            : e.Baseline is { Setting: Baseline.Disable or Baseline.Customize }
                ? "Basic directory scopes are not fully covered. Select Enable enforcement, then confirm it."
                : "Confirm Enable enforcement with your name and date every 90 days."),
            ["Hidden group memberships", "Possible group membership through PIM", "Group ownership",
             "Azure roles", "SharePoint and Teams sharing", "Apps with their own accounts",
             "Home tenant ID at sign-in", "Customer MFA trust", "What If", "Onboarding and recovery exclusion",
             "Group names", "Conditional Access licence"], !invalid && membership is null ? groups.Except([e.BlockGroupId]).ToArray() : []);
    }

    private static Result Apps(Application[] apps, Guid portalId, Guid guestId, HashSet<Guid> principals,
        bool portal, DateTimeOffset now)
    {
        if (apps.Any(a => a.AppId == Guid.Empty) || apps.Select(a => a.AppId).Distinct().Count() != apps.Length ||
            !apps.Any(a => a.AppId == portalId))
            return Unknown("apps.inventory", "The application list does not identify STYRIMP uniquely.");
        // Every directory contains Microsoft applications, so STYRIMP alone means the list was not read completely.
        if (apps.Length == 1)
            return Unknown("apps.incomplete", "The application list contains STYRIMP only.");
        foreach (var app in apps.Where(a => (a.AppId == portalId) == portal))
        {
            if (Problem(app.Assignments, now) is { } problem) return problem;
            var grants = Value(app.Assignments);
            if (grants.Any(a => a.Principal == Guid.Empty))
                return Unknown("assignment.invalid", "An assignment has no principal identifier.");
            var matches = grants.Where(a => principals.Contains(a.Principal)).ToArray();
            var assigned = app.Enabled && app.AssignmentRequired && matches.Length > 0 &&
                matches.All(a => a.Role != null && CustomerRoles.All.Contains(a.Role));
            // Transitive membership alone cannot prove a group grant is effective.
            if (portal && assigned && matches.All(a => a.Principal != guestId))
                return Unknown("portal.groupOnly", "Only group assignments were found. Verify direct membership or assign the guest directly.");
            if (portal)
                return Check(assigned,
                    "portal.assignment", "STYRIMP requires assignment and only customer roles were found.",
                    "STYRIMP access is missing or too broad.", "Enable the app, require assignment and grant only customer roles.");
            if (matches.Length > 0)
                return new(NotEnforced, "apps.other", "The guest has access assigned to another app.",
                    "Remove the direct assignment or group membership.");
        }
        return new(Enforced, "verified", "No other app assignment was found.", "Recheck after changes.");
    }
}

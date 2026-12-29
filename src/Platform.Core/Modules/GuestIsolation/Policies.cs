using static Platform.Core.Modules.GuestIsolation.Status;

namespace Platform.Core.Modules.GuestIsolation;

public static partial class Isolation
{
    private static Result Policies(Evidence e, HashSet<Guid> principals, Control control, DateTimeOffset now)
    {
        var roles = Value(e.Active).Where(r => principals.Contains(r.Principal)).ToArray();
        bool? Matches(Targets t)
        {
            var type = Value(e.Account).Type;
            if (t.Unknown || t.Users.Contains(Guid.Empty) || t.Groups.Contains(Guid.Empty) || t.Roles.Contains(Guid.Empty)
                || t.Guests.Any(g => !Enum.IsDefined(g) || g == GuestType.Unknown)
                || (t.Guests.Length > 0 && (!Enum.IsDefined(type) || type == GuestType.Unknown))
                || (t.Roles.Length > 0 && roles.Any(r => r.TemplateId is null || r.TemplateId == Guid.Empty)))
                return null;
            return t.All || t.Users.Contains(e.GuestId) || t.Groups.Intersect(Value(e.TransitiveGroups)).Any()
                || roles.Any(r => r.TemplateId is Guid id && t.Roles.Contains(id)) || t.Guests.Contains(type);
        }

        Result? gap = null;
        Result? failure = null;
        Result? report = null;
        foreach (var p in Value(e.Policies))
        {
            if (p.State == PolicyState.Off) continue;
            if (Malformed(p))
            {
                gap ??= Unknown("policy.invalid", "A policy was not read completely.");
                continue;
            }
            var excluded = Matches(p.Exclude);
            var included = Matches(p.Include);
            if (excluded == true || included == false) continue;
            // Do not let a policy for a different control mask the relevant failure.
            if (p.State is PolicyState.On or PolicyState.ReportOnly)
            {
                var block = p.Grants.Contains("block");
                if (control == Control.Mfa && p.Grants is ["block"] && p.Strength is null) continue;
                if (control != Control.Mfa && !block && (p.Grants.Contains("mfa") || p.Strength is not null)) continue;
                if (control == Control.Block && p.Clients.Length > 0 && p.Clients.All(LegacyClients.Contains)) continue;
            }
            if (excluded is null || included is null)
            {
                gap = Unknown("policy.target", "The policy audience could not be resolved.");
                continue;
            }
            var result = Prove(p, e.PortalAppId, control, now);
            switch (result.Status)
            {
                case Enforced: return result;
                case ReportOnly: report = result; break;
                case NotVerifiable: gap ??= result; break;
                // A policy with the right control but the wrong coverage explains more than one without the control.
                default: failure = failure is null or { Reason: "block.absent" or "mfa.absent" } ? result : failure; break;
            }
        }
        return report ?? gap ?? failure ?? Missing("policy.absent", "No active policy covers this guest.");
    }

    private static readonly string[] LegacyClients = ["exchangeActiveSync", "other", "easSupported", "easUnsupported"];

    private static bool Malformed(Policy p)
    {
        static bool Bad(Targets? t) => t is null || t.Users is null || t.Groups is null || t.Roles is null || t.Guests is null;
        static bool Empty(string[]? values) => values is null || values.Contains(null);
        return Bad(p.Include) || Bad(p.Exclude) || Empty(p.Resources) || Empty(p.Exceptions) || Empty(p.Clients) || Empty(p.Grants);
    }

    private static Result Missing(string code, string message) =>
        new(NotEnforced, code, message, "Review the policy audience, resources and grant controls.");

    private static Result Prove(Policy p, Guid portalId, Control control, DateTimeOffset now)
    {
        bool Portal(string id) => Guid.TryParseExact(id, "D", out var guid) && guid == portalId;
        if (p.Unsupported)
            return Unknown("policy.unsupported", "The policy uses a setting that is not evaluated here.");
        if (p.State is not (PolicyState.On or PolicyState.ReportOnly) ||
            p.Operator is not (Operator.And or Operator.Or) ||
            p.Grants.Any(g => g is not ("block" or "mfa" or "compliantDevice" or "domainJoinedDevice"
                or "approvedApplication" or "compliantApplication" or "passwordChange" or "riskRemediation")) ||
            p.Clients.Any(c => c is not ("all" or "browser" or "mobileAppsAndDesktopClients" or "exchangeActiveSync" or "other"
                or "easSupported" or "easUnsupported")) ||
            p.Resources.Concat(p.Exceptions).Any(a => a is not ("All" or "Office365" or "MicrosoftAdminPortals") &&
                (!Guid.TryParseExact(a, "D", out var id) || id == Guid.Empty)))
            return Unknown("policy.unknown", "A policy value is not understood.");

        if (control == Control.Mfa)
        {
            if (!p.Grants.Contains("mfa") && p.Strength is null)
                return Missing("mfa.absent", "The policy does not require MFA.");
            if (p.Operator == Operator.Or && p.Grants.Length + (p.Strength is null ? 0 : 1) > 1)
                return Missing("mfa.optional", "Another control can replace MFA.");
            if (p.Strength is not null)
            {
                if (Problem(p.Strength, now) is { } problem) return problem;
                var methods = Value(p.Strength);
                if (methods.Length == 0 || methods.Any(m => m is not (Combination.SingleFactor or Combination.MultiFactor)))
                    return Unknown("strength.unknown", "The authentication methods could not be verified.");
                if (methods.Contains(Combination.SingleFactor))
                    return Missing("strength.weak", "A single factor can satisfy the strength.");
            }
        }
        else if (!p.Grants.Contains("block"))
            return Missing("block.absent", "The policy does not block sign-in.");

        if (p.Grants.Contains("block") && (p.Grants.Length != 1 || p.Strength is not null))
            return Unknown("block.mixed", "Block is combined with another control.");
        switch (p.Condition)
        {
            case Condition.Unrestricted: break;
            case Condition.AppFilter: return Unknown("condition.filter", "An app filter can change resource coverage.");
            case Condition.Narrowed: return Unknown("condition.limited", "A condition limits the sign-ins covered.");
            default: return Unknown("condition.unknown", "A policy condition is not understood.");
        }
        if (!p.Clients.Contains("all") && !(control == Control.Legacy &&
            p.Clients.Contains("exchangeActiveSync") && p.Clients.Contains("other")))
            return Unknown("clients.limited", "The policy does not cover every required client type.");

        var all = p.Resources is ["All"];
        var covered = control switch
        {
            Control.Block => all && p.Exceptions is [var exception] && Portal(exception),
            Control.Legacy => all && p.Exceptions.Length == 0,
            Control.Mfa => (all || p.Resources.Any(Portal)) && !p.Exceptions.Any(Portal)
                && p.Exceptions.All(x => Guid.TryParseExact(x, "D", out _)),
            _ => false
        };
        if (!covered)
            return Missing("resources.scope", control switch
            {
                Control.Block => "Target all resources and exclude only STYRIMP.",
                Control.Legacy => "Block legacy clients on all resources, including STYRIMP.",
                _ => "Include STYRIMP in the MFA policy without excluding it."
            });

        return p.State == PolicyState.ReportOnly
            ? new(ReportOnly, "policy.report", "The policy only reports what would happen.", "Check sign-in results before enabling it.")
            : new(Enforced, "policy.on", "An enabled policy covers this guest.", "Recheck after policy changes.");
    }
}

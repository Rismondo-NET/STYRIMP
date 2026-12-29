using System.Text.Json;
using Platform.Core.Modules.GuestIsolation;

namespace Platform.API.Services.GuestIsolation;

internal static class PolicyMapping
{
    internal sealed record Parsed(Policy Policy, Guid? StrengthId);

    private static bool Content(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => false,
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.Object => value.EnumerateObject().Any(),
        JsonValueKind.String => value.GetString() != "",
        _ => true
    };

    // Graph adds "<name>@odata.context" next to a property, even if that is null. It only says where the schema is.
    private static bool Extra(JsonElement obj, params string[] known) =>
        obj.EnumerateObject().Any(p => !known.Contains(p.Name) && Content(p.Value) &&
            !(p.Name.EndsWith("@odata.context", StringComparison.Ordinal) && known.Contains(p.Name[..^14])));

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) ? value : default;

    private static string[] Values(JsonElement obj, string name)
    {
        var value = Field(obj, name);
        return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? [] :
            value.EnumerateArray().Select(v => v.GetString() ?? throw new JsonException()).ToArray();
    }

    private static Guid Identifier(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id : throw new JsonException();

    private static Targets Audience(JsonElement users, string side)
    {
        var ids = Values(users, side + "Users");
        var guests = new List<GuestType>();
        var unknown = false;
        if (ids.Contains("GuestsOrExternalUsers"))
            guests.AddRange(Enum.GetValues<GuestType>().Except([GuestType.Unknown]));
        var selector = Field(users, side + "GuestsOrExternalUsers");
        if (Content(selector))
        {
            unknown = Extra(selector, "guestOrExternalUserTypes", "externalTenants");
            var tenants = Field(selector, "externalTenants");
            if (Content(tenants))
                unknown |= Extra(tenants, "membershipKind", "@odata.type") ||
                    tenants.GetProperty("membershipKind").GetString() != "all" ||
                    (tenants.TryGetProperty("@odata.type", out var type) &&
                        type.GetString() != "#microsoft.graph.conditionalAccessAllExternalTenants");
            var types = selector.GetProperty("guestOrExternalUserTypes").GetString();
            if (types != "none")
                foreach (var name in (types ?? "").Split(',', StringSplitOptions.TrimEntries))
                    guests.Add(name switch
                    {
                        "internalGuest" => GuestType.InternalGuest,
                        "b2bCollaborationGuest" => GuestType.B2BCollaborationGuest,
                        "b2bCollaborationMember" => GuestType.B2BCollaborationMember,
                        "b2bDirectConnectUser" => GuestType.B2BDirectConnectUser,
                        "otherExternalUser" => GuestType.OtherExternalUser,
                        "serviceProvider" => GuestType.ServiceProvider,
                        _ => GuestType.Unknown
                    });
        }
        var none = ids.Contains("None");
        var all = ids.Contains("All");
        var groups = Values(users, side + "Groups").Select(Identifier).ToArray();
        var roles = Values(users, side + "Roles").Select(Identifier).ToArray();
        unknown |= (none || all) && (ids.Length != 1 || groups.Length + roles.Length + guests.Count != 0);
        return new(all, ids.Where(i => i is not ("None" or "All" or "GuestsOrExternalUsers"))
            .Select(Identifier).ToArray(), groups, roles, guests.ToArray(), unknown);
    }

    internal static Parsed Parse(JsonElement item)
    {
        try { return Normalize(item); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // An unreadable policy cannot prove any control. Independent policies still can.
            var unknown = new Targets(false, [], [], [], [], true);
            return new(new(PolicyState.Unknown, unknown, unknown, [], [], [], Condition.Unknown,
                Operator.Unknown, [], null, true), null);
        }
    }

    private static Parsed Normalize(JsonElement item)
    {
        var state = item.GetProperty("state").GetString() switch
        {
            "enabled" => PolicyState.On, "disabled" => PolicyState.Off,
            "enabledForReportingButNotEnforced" => PolicyState.ReportOnly, _ => PolicyState.Unknown
        };
        var conditions = item.GetProperty("conditions");
        var users = conditions.GetProperty("users");
        var apps = conditions.GetProperty("applications");
        var grant = item.GetProperty("grantControls");
        var unsupported = Extra(users, "includeUsers", "excludeUsers", "includeGroups", "excludeGroups",
                "includeRoles", "excludeRoles", "includeGuestsOrExternalUsers", "excludeGuestsOrExternalUsers") ||
            Extra(apps, "includeApplications", "excludeApplications", "applicationFilter") ||
            Extra(grant, "operator", "builtInControls", "authenticationStrength");
        var condition = Content(Field(apps, "applicationFilter")) ? Condition.AppFilter :
            Extra(conditions, "users", "applications", "clientAppTypes", "locations", "platforms", "devices",
                "signInRiskLevels", "userRiskLevels", "servicePrincipalRiskLevels", "authenticationFlows")
                ? Condition.Unknown :
            Extra(conditions, "users", "applications", "clientAppTypes") ? Condition.Narrowed : Condition.Unrestricted;
        var op = grant.GetProperty("operator").GetString() switch
        {
            "AND" => Operator.And, "OR" => Operator.Or, _ => Operator.Unknown
        };
        Guid? strengthId = null;
        var strength = Field(grant, "authenticationStrength");
        if (strength.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            strengthId = DirectoryMapping.Id(strength);
            // combinationConfigurations can only narrow the methods.
            unsupported |= Extra(strength, "id", "displayName", "description", "policyType", "requirementsSatisfied",
                "createdDateTime", "modifiedDateTime", "allowedCombinations",
                "combinationConfigurations", "@odata.type");
        }
        return new(new(state, Audience(users, "include"), Audience(users, "exclude"),
            Values(apps, "includeApplications"), Values(apps, "excludeApplications"), Values(conditions, "clientAppTypes"),
            condition, op, Values(grant, "builtInControls"), null, unsupported), strengthId);
    }
}

using System.Text.Json;
using Platform.Core.Modules.GuestIsolation;

namespace Platform.API.Services.GuestIsolation;

internal static class DirectoryMapping
{
    internal static Guid Id(JsonElement item, string field = "id") =>
        item.GetProperty(field).GetGuid() is var id && id != Guid.Empty ? id : throw new JsonException();

    internal static Guest Account(JsonElement user, Guid guest)
    {
        if (Id(user) != guest) throw new JsonException();
        var isGuest = user.GetProperty("userType").GetString() switch
        {
            "Guest" => true, "Member" => false, _ => throw new JsonException()
        };
        var accepted = user.GetProperty("externalUserState").GetString() switch
        {
            "Accepted" => true, "PendingAcceptance" => false, _ => throw new JsonException()
        };
        var invited = user.GetProperty("creationType").GetString() == "Invitation";
        var issuers = user.GetProperty("identities").EnumerateArray()
            .Where(i => i.GetProperty("signInType").GetString() != "userPrincipalName")
            .Select(i => (i.GetProperty("signInType").GetString(), i.GetProperty("issuer").GetString())).ToArray();
        return new(isGuest, user.GetProperty("accountEnabled").GetBoolean(), accepted,
            issuers is [("federated", "ExternalAzureAD")], !invited ? GuestType.Unknown :
                isGuest ? GuestType.B2BCollaborationGuest : GuestType.B2BCollaborationMember);
    }

    // Public, fixed Microsoft role template identifiers (not directory object IDs).
    internal static bool Visibility(JsonElement policy) => Id(policy, "guestUserRoleId").ToString() switch
    {
        "2af84b1e-32c8-42b7-82bc-daa82404023b" => true,
        "a0b1b346-4d3e-4e8b-98f8-753987be4970" or "10dae51f-b6af-4016-8d66-8c2a99b929b3" => false,
        _ => throw new JsonException()
    };

    internal static Guid? Group(JsonElement membership) => membership.GetProperty("@odata.type").GetString() switch
    {
        "#microsoft.graph.group" => Id(membership),
        "#microsoft.graph.directoryRole" or "#microsoft.graph.administrativeUnit" => null,
        _ => throw new JsonException()
    };

    internal static DirectoryRole Role(JsonElement item)
    {
        Guid? template = null;
        if (item.TryGetProperty("roleDefinition", out var definition) && definition.ValueKind != JsonValueKind.Null &&
            definition.TryGetProperty("templateId", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (Id(definition) != Id(item, "roleDefinitionId")) throw new JsonException();
            template = value.GetGuid();
        }
        return new(Id(item, "principalId"), template);
    }

    internal sealed record Principal(Guid ObjectId, Guid ClientId, bool Enabled, bool Required);

    internal static Principal App(JsonElement app) => new(Id(app), Id(app, "appId"),
        app.GetProperty("accountEnabled").GetBoolean(), app.GetProperty("appRoleAssignmentRequired").GetBoolean());

    internal static Dictionary<Guid, string?> Roles(JsonElement app, Principal expected)
    {
        if (App(app) != expected) throw new JsonException();
        return RoleValues(app);
    }

    internal static Dictionary<Guid, string?> RoleValues(JsonElement app) =>
        app.GetProperty("appRoles").EnumerateArray().ToDictionary(r => Id(r),
            r => r.GetProperty("isEnabled").GetBoolean() ? r.GetProperty("value").GetString() : null);

    internal static Assignment Grant(JsonElement item, Dictionary<Guid, string?> roles, Guid guest)
    {
        var principal = Id(item, "principalId");
        var type = item.GetProperty("principalType").GetString();
        if (type is not ("User" or "Group" or "ServicePrincipal") || (principal == guest && type != "User"))
            throw new JsonException();
        var role = item.GetProperty("appRoleId").GetGuid();
        return new(principal, role == Guid.Empty ? null : roles.GetValueOrDefault(role));
    }

    // Explicit combinations in Microsoft's built-in MFA strength. Never infer MFA by counting modes.
    internal static Combination[] Strength(JsonElement strength, Guid expected)
    {
        if (Id(strength) != expected) throw new JsonException();
        return strength.GetProperty("allowedCombinations").EnumerateArray().Select(c => c.GetString() switch
        {
            "windowsHelloForBusiness" or "fido2" or "x509CertificateMultiFactor" or "deviceBasedPush" or
            "temporaryAccessPassOneTime" or "temporaryAccessPassMultiUse" or "federatedMultiFactor" or
            "password,microsoftAuthenticatorPush" or "password,softwareOath" or "password,hardwareOath" or
            "password,x509CertificateSingleFactor" or "password,x509CertificateMultiFactor" or
            "password,sms" or "password,voice" or "microsoftAuthenticatorPush,federatedSingleFactor" or
            "softwareOath,federatedSingleFactor" or "hardwareOath,federatedSingleFactor" or
            "sms,federatedSingleFactor" or "voice,federatedSingleFactor" => Combination.MultiFactor,
            "password" or "sms" or "federatedSingleFactor" or "x509CertificateSingleFactor" => Combination.SingleFactor,
            _ => Combination.Unknown
        }).ToArray();
    }
}

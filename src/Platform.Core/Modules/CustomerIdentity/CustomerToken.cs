using System.Security.Claims;

namespace Platform.Core.Modules.CustomerIdentity;

public enum TokenRefusal { Invalid, WrongApplication, NotAPerson, PartnerTenant, PersonalAccount, Guest, NoMfa }

/// <summary>A person of a customer's own tenant. Name and email are for display and never identify anyone.</summary>
public sealed record CustomerPerson(Guid TenantId, Guid ObjectId, string? DisplayName, string? Email);

/// <summary>
/// Decides whom a token of the customer sign-in app names. The caller has already checked signature, lifetime and
/// signing key, and passes the claims under their original short names. Roles in the token are never read.
/// </summary>
public static class CustomerToken
{
    public const string Scope = "access_as_user";
    private static readonly Guid PersonalAccounts = new("9188040d-6c67-4c5b-b112-36a304b66dad");

    public static (CustomerPerson? Person, TokenRefusal? Refusal) Read(IReadOnlyCollection<Claim> claims, Guid portalApp, Guid partnerTenant)
    {
        // A claim that is missing or sent twice has no value.
        string? One(string type) => claims.Where(claim => claim.Type == type).Take(2).ToArray() is [var only] ? only.Value : null;
        Guid? Id(string type) => Guid.TryParseExact(One(type), "D", out var id) && id != Guid.Empty ? id : null;

        if (portalApp == Guid.Empty || partnerTenant == Guid.Empty || One("ver") != "2.0" || Id("tid") is not { } tenant
            || Id("oid") is not { } person || One("iss") != $"https://login.microsoftonline.com/{tenant:D}/v2.0")
            return (null, TokenRefusal.Invalid);
        if (Id("aud") != portalApp || Id("azp") != portalApp) return (null, TokenRefusal.WrongApplication);
        // Entra sets idtyp only for applications, unless the app registration also asks for it in user tokens. It must not.
        if (claims.Any(claim => claim.Type == "idtyp") || One("scp")?.Split(' ').Contains(Scope, StringComparer.Ordinal) != true)
            return (null, TokenRefusal.NotAPerson);
        if (tenant == PersonalAccounts) return (null, TokenRefusal.PersonalAccount);
        if (tenant == partnerTenant) return (null, TokenRefusal.PartnerTenant);
        // Missing evidence never passes.
        if (One("acct") != "0") return (null, TokenRefusal.Guest);
        if (!claims.Any(claim => claim is { Type: "amr", Value: "mfa" })) return (null, TokenRefusal.NoMfa);
        return (new(tenant, person, One("name"), One("email")), null);
    }
}

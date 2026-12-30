using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.API.Routes;

internal static class SignInAccounts
{
    // The switch shows this count and checks it again. A link to another tenant never signs in, so it does not count.
    internal static IQueryable<CustomerIdentity> Approved(PlatformDbContext db) =>
        Identities(db).Where(i => i.Status == IdentityState.Approved);

    private sealed record Tenant(Guid Id, Guid? Value);
    private const string Customers = "SELECT id, tenant_id AS value FROM customers", Users = "SELECT id, home_tenant_id AS value FROM users";

    // Reads every notation that sign-in accepts through Guid.TryParse: with or without dashes, in brackets, with spaces
    // around it, or as {0x..,0x..,0x..,{0x..}}. Invalid text gives null and never an error.
    private static IQueryable<Tenant> Tenants(PlatformDbContext db, string source) => db.Database.SqlQueryRaw<Tenant>($$"""
        SELECT id AS "Id", CASE WHEN pg_input_is_valid(value, 'uuid') THEN value::uuid END AS "Value"
        FROM (SELECT id, CASE WHEN value ~* '^\s*{{Open}}\s*0x' THEN (
                SELECT string_agg(lpad(ltrim(part[1], '0'), CASE WHEN n = 1 THEN 8 WHEN n < 4 THEN 4 ELSE 2 END, '0'), '' ORDER BY n)
                FROM regexp_matches(value, '0x([0-9a-f]+)', 'gi') WITH ORDINALITY AS parts(part, n))
            ELSE regexp_replace(regexp_replace(value, '^\s+|\s+$', '', 'g'), '^\((.*)\)$', '\1') END AS value
            FROM ({{source}}) stored) tenants
        """);

    // An opening brace as a character code, because EF reads braces in the text as parameters.
    private const string Open = @"\x7B";

    internal static IQueryable<CustomerIdentity> Identities(PlatformDbContext db) =>
        from i in db.CustomerIdentities
        join c in Tenants(db, Customers) on i.CustomerId equals c.Id
        where i.TenantId != Guid.Empty && i.TenantId == c.Value
        select i;

    internal static IQueryable<User> Guests(PlatformDbContext db) =>
        from u in db.GuestUsers()
        join c in Tenants(db, Customers) on u.CustomerId equals c.Id
        join home in Tenants(db, Users) on u.Id equals home.Id
        where c.Value != null && c.Value != Guid.Empty && c.Value == home.Value
        select u;
}

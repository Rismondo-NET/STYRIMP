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

    // Legacy IDs may be compact, dashed, braced or parenthesized. Never cast invalid text.
    private sealed record Tenant(Guid Id, Guid? Value);
    private static IQueryable<Tenant> Tenants(PlatformDbContext db) => db.Database.SqlQuery<Tenant>($"""
        SELECT id AS "Id", CASE WHEN pg_input_is_valid(value, 'uuid') THEN value::uuid END AS "Value"
        FROM (SELECT id, regexp_replace(regexp_replace(tenant_id, '^\s+|\s+$', '', 'g'), '^\((.*)\)$', '\1') AS value FROM customers) c
        """);

    internal static IQueryable<CustomerIdentity> Identities(PlatformDbContext db) =>
        from i in db.CustomerIdentities
        join c in Tenants(db) on i.CustomerId equals c.Id
        where i.TenantId != Guid.Empty && i.TenantId == c.Value
        select i;

    internal static IQueryable<User> Guests(PlatformDbContext db) =>
        from u in db.GuestUsers()
        join c in Tenants(db) on u.CustomerId equals c.Id
        join home in db.Database.SqlQuery<Tenant>($"""
            SELECT id AS "Id", CASE WHEN pg_input_is_valid(value, 'uuid') THEN value::uuid END AS "Value"
            FROM (SELECT id, regexp_replace(regexp_replace(home_tenant_id, '^\s+|\s+$', '', 'g'), '^\((.*)\)$', '\1') AS value FROM users) u
            """) on u.Id equals home.Id
        where c.Value != null && c.Value != Guid.Empty && c.Value == home.Value
        select u;
}

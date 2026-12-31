using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.API.Routes;

internal static class SignInAccounts
{
    // The switch shows this count and checks it again. A link to another tenant never signs in, so it does not count.
    internal static async Task<IQueryable<CustomerIdentity>> ApprovedAsync(PlatformDbContext db, CancellationToken token) =>
        (await IdentitiesAsync(db, token)).Where(i => i.Status == IdentityState.Approved);

    internal static async Task<IQueryable<CustomerIdentity>> IdentitiesAsync(PlatformDbContext db, CancellationToken token,
        Guid? customerId = null) =>
        from i in db.CustomerIdentities
        join c in Tenants(db, await CustomersAsync(db, token, customerId)) on i.CustomerId equals c.Id
        where i.TenantId == c.Value
        select i;

    internal static async Task<IQueryable<User>> GuestsAsync(PlatformDbContext db, CancellationToken token, Guid? customerId = null)
    {
        var customers = await CustomersAsync(db, token, customerId);
        var guests = await db.GuestUsers().Where(u => customerId == null || u.CustomerId == customerId)
            .Select(u => new Stored(u.Id, u.HomeTenantId)).ToListAsync(token);
        return from u in db.GuestUsers()
               join c in Tenants(db, customers) on u.CustomerId equals c.Id
               join home in Tenants(db, guests) on u.Id equals home.Id
               where c.Value == home.Value
               select u;
    }

    internal static async Task<Guid[]> DependentCustomersAsync(PlatformDbContext db, IQueryable<CustomerIdentity> identities,
        bool missingApp, CancellationToken token, Guid? customerId = null)
    {
        var guests = await GuestsAsync(db, token, customerId);
        return await db.Customers.Where(c => c.Status == "active" &&
            guests.Any(u => u.CustomerId == c.Id && u.GuestSuspendedAt == null) &&
            (missingApp || !c.PortalSignInEnabled || !identities.Any(i => i.CustomerId == c.Id && i.Status == IdentityState.Approved)))
            .Select(c => c.Id).ToArrayAsync(token);
    }

    private sealed record Stored(Guid Id, string? Tenant);
    private sealed record Tenant(Guid Id, Guid Value);

    private static Task<List<Stored>> CustomersAsync(PlatformDbContext db, CancellationToken token, Guid? customerId) =>
        db.Customers.Where(c => customerId == null || c.Id == customerId)
            .Select(c => new Stored(c.Id, c.TenantId)).ToListAsync(token);

    // Sign-in reads saved tenant IDs with Guid.TryParse. The same parser here keeps lists and counts in step with it.
    private static IQueryable<Tenant> Tenants(PlatformDbContext db, List<Stored> stored)
    {
        var valid = stored.Select(s => new Tenant(s.Id, Guid.TryParse(s.Tenant, out var value) ? value : Guid.Empty))
            .Where(t => t.Value != Guid.Empty).ToArray();
        Guid[] ids = [.. valid.Select(t => t.Id)], values = [.. valid.Select(t => t.Value)];
        return db.Database.SqlQuery<Tenant>($"""SELECT * FROM unnest({ids}, {values}) AS tenants("Id", "Value")""");
    }
}

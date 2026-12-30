using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Identity = Platform.Core.Entities.CustomerIdentity;

namespace Platform.Core.Modules.CustomerIdentity;

internal static class Reconcile
{
    internal static async Task<int> Apply(PlatformDbContext db, AccessState state, AccessRecord source, CancellationToken token)
    {
        var customers = await db.Customers.ToListAsync(token);
        var users = await db.Users.ToListAsync(token);
        var people = await db.CustomerIdentities.ToListAsync(token);
        var granted = people.Count(i => i.MayRequestChanges);
        // Only retain grants confirmed by both copies for the same person and linked user.
        var grants = source.People.Where(p => p.MayRequestChanges)
            .Select(p => (p.Customer, p.Tenant, p.Object, p.User)).ToHashSet();
        foreach (var person in people)
            person.MayRequestChanges &= grants.Contains((person.CustomerId, person.TenantId, person.ObjectId, person.UserId));
        var unmatched = state.Unmatched.ToHashSet();
        var now = DateTimeOffset.UtcNow;
        foreach (var restored in customers.Where(c => !source.Customers.Any(r => r.Id == c.Id)))
            unmatched.Add($"{(Guid.TryParse(restored.TenantId, out var known) ? known.ToString() : restored.TenantId)} customer absent from record {restored.Id}");
        foreach (var item in source.Customers)
        {
            var valid = Guid.TryParse(item.Tenant, out var tenant) && tenant != Guid.Empty;
            var matches = customers.Where(c => c.Id == item.Id || valid && Guid.TryParse(c.TenantId, out var t) && t == tenant).ToArray();
            if (!valid || matches.Length > 1 || matches.Length == 1 && (matches[0].Id != item.Id ||
                !Guid.TryParse(matches[0].TenantId, out var found) || found != tenant))
            {
                unmatched.Add($"{item.Tenant} customer {item.Id}");
                continue;
            }
            var customer = matches.SingleOrDefault();
            if (customer == null)
            {
                customer = new Customer
                {
                    Id = item.Id, TenantId = tenant.ToString(), Name = tenant.ToString(), Status = "suspended",
                    AccessHold = true, AllowedModules = [], CreatedAt = now, UpdatedAt = now,
                    AutopilotPartnerCenterSyncEnabled = false, LicensesSyncEnabled = false
                };
                db.Add(customer);
                customers.Add(customer);
            }
            if (item.Held) unmatched.Add($"{tenant:D} customer was still paused");
            if (item.Suspended) customer.Status = "suspended";
            customer.PortalSignInEnabled &= item.Portal;
            customer.AllowedModules = customer.AllowedModules.Intersect(item.Allowed, StringComparer.OrdinalIgnoreCase).ToArray();
            customer.DisabledModules = customer.DisabledModules.Union(item.Disabled, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        foreach (var p in source.People)
        {
            var conflict = $"{p.Tenant:D} person {p.Object:D} guest {p.Guest}";
            var person = people.SingleOrDefault(i => i.TenantId == p.Tenant && i.ObjectId == p.Object);
            if (!customers.Any(c => c.Id == p.Customer && Guid.TryParse(c.TenantId, out var t) && t == p.Tenant) ||
                person != null && (person.CustomerId != p.Customer || person.UserId != null && p.User != null && person.UserId != p.User ||
                person.GuestKey != null && p.Guest != null && (person.GuestKey != p.Guest || person.GuestHomeTenant != p.Home)))
            {
                unmatched.Add(conflict);
                continue;
            }
            var missing = person == null;
            person ??= new Identity { Id = Guid.NewGuid(), CustomerId = p.Customer, TenantId = p.Tenant,
                ObjectId = p.Object, CreatedAt = now, RequestedAt = now, UpdatedAt = now };
            if (p.User is Guid id && (p.Blocked || p.Guest == null))
            {
                var user = users.SingleOrDefault(u => u.Id == id);
                if (user != null && (user.CustomerId != p.Customer ||
                    !(user.EntraOid == p.Guest && user.HomeTenantId == p.Home ||
                      user.EntraOid == p.Object.ToString() && user.HomeTenantId == p.Tenant.ToString())) ||
                    users.Any(u => u.Id != id && (u.EntraOid == p.Object.ToString() && u.HomeTenantId == p.Tenant.ToString() ||
                        p.Blocked && u.EntraOid == p.Guest && u.HomeTenantId == p.Home)) ||
                    people.Any(i => i != person && (i.UserId == id || p.Blocked && i.GuestKey == p.Guest && i.GuestHomeTenant == p.Home ||
                        i.GuestBlocked && i.GuestKey == p.Object.ToString() && i.GuestHomeTenant == p.Tenant.ToString())))
                {
                    unmatched.Add(conflict);
                    continue;
                }
                if (user == null)
                {
                    user = new User { Id = id, CustomerId = p.Customer, CreatedAt = now, UpdatedAt = now };
                    users.Add(user);
                    db.Add(user);
                }
                user.EntraOid = p.Object.ToString();
                user.HomeTenantId = p.Tenant.ToString();
                person.UserId = id;
                if (p.Blocked)
                {
                    person.GuestKey = p.Guest;
                    person.GuestHomeTenant = p.Home;
                    person.GuestBlocked = true;
                }
            }
            if (missing)
            {
                db.Add(person);
                people.Add(person);
                person.Status = p.State == IdentityState.Approved ? IdentityState.Suspended : p.State;
                person.Role = p.Role;
            }
            // A revocation does not release a blocked guest key.
            if (p.State is IdentityState.Rejected or IdentityState.Revoked || person.Status is IdentityState.Rejected or IdentityState.Revoked)
            {
                person.Status = person.UserId == null ? IdentityState.Rejected : IdentityState.Revoked;
                person.Role = null;
                person.MayRequestChanges = false;
            }
            else if (p.State == IdentityState.Pending || person.Status == IdentityState.Pending)
            {
                person.Status = IdentityState.Pending;
                person.Role = null;
                person.MayRequestChanges = false;
            }
            else
            {
                if (p.State == IdentityState.Suspended) person.Status = IdentityState.Suspended;
                if (person.Role == CustomerRoles.Admin) person.Role = p.Role;
                else if (p.Role != CustomerRoles.Admin && p.Role != person.Role)
                {
                    // Neither role contains the other. A person cannot have a made-up intersection role.
                    person.Status = IdentityState.Suspended;
                    unmatched.Add(conflict);
                }
            }
        }
        foreach (var guest in source.SuspendedGuests ?? [])
        {
            var byId = users.SingleOrDefault(u => u.Id == guest.User);
            var linked = people.SingleOrDefault(i => i.GuestBlocked && i.GuestKey == guest.Oid && i.GuestHomeTenant == guest.Home);
            var user = users.SingleOrDefault(u => u.EntraOid == guest.Oid && u.HomeTenantId == guest.Home)
                ?? (linked == null ? null : users.SingleOrDefault(u => u.Id == linked.UserId));
            var customer = customers.SingleOrDefault(c => c.Id == guest.Customer);
            // Only a current guest can be managed in the guest list. A matching key on staff or a
            // customer identity needs review. Keep an existing flag on a linked user for a later return.
            var manageable = user?.CustomerId is Guid owner && customers.Any(c => c.Id == owner) &&
                !people.Any(i => i.UserId == user.Id && (i.GuestKey == null || i.GuestBlocked));
            if (manageable) user!.GuestSuspendedAt ??= guest.At;
            if (customer == null || user != byId || user != null && (!manageable || user.CustomerId != guest.Customer) ||
                linked != null)
            {
                unmatched.Add($"{guest.Home} guest {guest.Oid} user {guest.User} customer {guest.Customer}");
                // An unrelated row can occupy the old ID. Reserve the absent sign-in key anyway,
                // or enabling new guests after review would let this person provision a fresh account.
                if (customer == null || user != null || linked != null) continue;
            }
            if (user == null)
            {
                user = new User { Id = byId == null ? guest.User : Guid.NewGuid(), CustomerId = guest.Customer, EntraOid = guest.Oid,
                    HomeTenantId = guest.Home, GuestSuspendedAt = guest.At, CreatedAt = now, UpdatedAt = now };
                users.Add(user);
                db.Add(user);
            }
        }
        state.Unmatched = unmatched.Order().ToArray();
        return granted - people.Count(i => i.MayRequestChanges);
    }
}

using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;
using Identity = Platform.Core.Entities.CustomerIdentity;

namespace Platform.Core.Modules.CustomerIdentity;

public interface ICustomerAccessHold
{
    Task<bool> IsHeldAsync(CancellationToken token);
}

/// <summary>One scoped database context and its audit service per command. The caller authorizes the administrator.</summary>
public sealed class CustomerIdentityService(PlatformDbContext db, IAuditService audit, ICustomerAccessHold hold)
{
    public bool SuspendedGuestLink { get; private set; }

    public async Task<AccessFacts?> ReadAsync(CustomerPerson person, CancellationToken token = default)
    {
        var customerId = await FindCustomerAsync(person.TenantId, token);
        var row = await (from i in db.CustomerIdentities.AsNoTracking()
                         join c in db.Customers on i.CustomerId equals c.Id
                         where i.TenantId == person.TenantId && i.ObjectId == person.ObjectId
                         select new
                         {
                             i.Status, i.Role, i.MayRequestChanges, i.CustomerId, c.TenantId, c.AccessHold, c.PortalSignInEnabled, Active = c.Status == "active",
                             c.AllowedModules, c.DisabledModules,
                             User = db.Users.Where(u => u.Id == i.UserId && u.CustomerId == c.Id &&
                                 u.HomeTenantId == person.TenantId.ToString() && u.EntraOid == person.ObjectId.ToString())
                                 .Select(u => new { u.Id, u.DisplayName, u.Email }).SingleOrDefault()
                         }).SingleOrDefaultAsync(token);
        if (row == null) return null;
        return new(row.Status, row.Role, row.User != null, row.CustomerId == customerId && SameTenant(row.TenantId, person.TenantId),
            row.Active, row.PortalSignInEnabled, row.AccessHold || await hold.IsHeldAsync(token))
        {
            MayRequestChanges = row.MayRequestChanges, CustomerId = row.CustomerId, UserId = row.User?.Id, DisplayName = row.User?.DisplayName ?? "",
            Email = row.User?.Email ?? "",
            Modules = row.AllowedModules.Except(row.DisabledModules, StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    // Only the explicit sign-in command creates a request or advances the sign-in timestamp.
    public async Task<Identity?> RequestAsync(CustomerPerson person, CancellationToken token = default)
    {
        if (person.TenantId == Guid.Empty || person.ObjectId == Guid.Empty) return null;
        var customerId = await FindCustomerAsync(person.TenantId, token);
        if (customerId == null || await hold.IsHeldAsync(token)) return null;

        await using var tx = await db.Database.BeginTransactionAsync(token);
        var customer = await LockAsync(customerId.Value, token);
        if (customer is not { AccessHold: false, PortalSignInEnabled: true, Status: "active" } ||
            await FindCustomerAsync(person.TenantId, token) != customer.Id || await hold.IsHeldAsync(token)) return null;

        await RefreshAsync(db.CustomerIdentities.Local.SingleOrDefault(i =>
            i.TenantId == person.TenantId && i.ObjectId == person.ObjectId), token);
        var identity = await db.CustomerIdentities.SingleOrDefaultAsync(
            i => i.TenantId == person.TenantId && i.ObjectId == person.ObjectId, token);
        var first = identity == null;
        var now = DateTimeOffset.UtcNow;
        if (identity == null)
        {
            if (await FullAsync(customer.Id, token)) return null;
            identity = new Identity
            {
                Id = Guid.NewGuid(), CustomerId = customer.Id, TenantId = person.TenantId, ObjectId = person.ObjectId,
                DisplayName = person.DisplayName, Email = person.Email, Status = IdentityState.Pending,
                RequestedAt = now, CreatedAt = now
            };
            db.CustomerIdentities.Add(identity);
        }
        else if (identity.CustomerId != customer.Id) return null;

        identity.LastSignInAt = identity.UpdatedAt = now;
        if (first)
        {
            var recipients = await db.NotificationSettings.Where(s => s.Enabled)
                .Select(s => s.Recipients).SingleOrDefaultAsync(token) ?? [];
            // The customer lock serializes the limit. Each identity is one batch regardless of recipient count.
            if (recipients.Length > 0)
            {
                var since = now.AddHours(-24);
                var batches = await db.CustomerIdentities.CountAsync(i => i.CustomerId == customer.Id &&
                    db.NotificationOutbox.Any(n => n.BatchId == i.Id && n.RequestId == null && n.CreatedAt > since), token);
                if (batches >= 10) recipients = [];
                db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(recipients, identity.Id, now));
            }
            await audit.WriteAsync(customer.Id, null, "customer_identity.requested", "customer_identity", identity.Id, "success",
                new { status = identity.Status.ToString(), notificationCount = recipients.Length }, token);
        }
        else
        {
            var contact = NotificationAddress.IsValid(person.Email) ? person.Email : null;
            var updated = identity.Status == IdentityState.Approved
                ? await db.Users.SingleOrDefaultAsync(u => u.Id == identity.UserId && u.CustomerId == customer.Id &&
                    u.HomeTenantId == person.TenantId.ToString() && u.EntraOid == person.ObjectId.ToString() &&
                    u.ContactEmail != contact, token)
                : null;
            if (updated == null) await db.SaveChangesAsync(token);
            else
            {
                updated.ContactEmail = contact;
                updated.UpdatedAt = now;
                await audit.WriteAsync(customer.Id, updated.Id, "user.updated", "User", updated.Id, "success",
                    new { linkChanged = false, contactChanged = true }, token);
            }
        }
        await tx.CommitAsync(token);
        return identity;
    }

    public static string DecisionRevision(DateTimeOffset? at, bool granted) =>
        at == null && !granted ? "initial" : $"{at:O}:{(granted ? "granted" : "off")}";

    public async Task<bool> ChangeAsync(Guid customerId, Guid identityId, Guid actorId, IdentityState expected,
        IdentityChange change, string? role = null, Guid? guestId = null, CancellationToken token = default, string? expectedRevision = null, bool? mayRequestChanges = null)
    {
        SuspendedGuestLink = false;
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var customer = await LockAsync(customerId, token);
        await RefreshAsync(db.CustomerIdentities.Local.SingleOrDefault(i => i.Id == identityId), token);
        var identity = await db.CustomerIdentities.SingleOrDefaultAsync(i => i.Id == identityId && i.CustomerId == customerId, token);
        if (customer == null || identity == null || identity.Status != expected ||
            expectedRevision != null && DecisionRevision(identity.DecidedAt, identity.MayRequestChanges) != expectedRevision ||
            IdentityStates.After(expected, change) is not { } next)
            return false;

        // Only a change that opens access has conditions. Suspend, revoke and reject work even when the linked data no longer fits.
        var grants = change is IdentityChange.Approve or IdentityChange.ChangeRole or IdentityChange.Reactivate or IdentityChange.ReturnToGuest;
        if (grants && (customer.AccessHold || customer.Status != "active" || !SameTenant(customer.TenantId, identity.TenantId) || await hold.IsHeldAsync(token)))
            return false;
        var assignsRole = change is IdentityChange.Approve or IdentityChange.ChangeRole;
        if (mayRequestChanges.HasValue && (!assignsRole || expectedRevision == null)) return false;
        if (assignsRole ? !IdentityStates.IsAssignable(role) : role != null) return false;
        if (guestId != null && (change != IdentityChange.Approve || identity.UserId != null && identity.UserId != guestId))
            return false;
        if (next == IdentityState.Pending && await FullAsync(customerId, token)) return false;

        var now = DateTimeOffset.UtcNow;
        var previousRole = identity.Role;
        var previousGrant = identity.MayRequestChanges;
        User? user = null;
        if (grants && (identity.UserId ?? guestId) is { } userId)
        {
            await RefreshAsync(db.Users.Local.SingleOrDefault(u => u.Id == userId), token);
            user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.CustomerId == customerId, token);
            if (user == null || !SameTenant(user.HomeTenantId, identity.TenantId)) return false;
        }

        if (change == IdentityChange.Approve && !await ApproveAsync(identity, user, now, token)) return false;
        if (change == IdentityChange.ReturnToGuest && (!identity.GuestBlocked || user == null)) return false;

        identity.Status = next;
        identity.Role = next is IdentityState.Approved or IdentityState.Suspended ? role ?? previousRole : null;
        identity.MayRequestChanges = identity.Role != null &&
            (mayRequestChanges ?? (change != IdentityChange.Approve && previousGrant));
        identity.DecidedAt = identity.UpdatedAt = now;
        identity.DecidedBy = actorId;
        if (change == IdentityChange.ReturnToGuest)
        {
            identity.GuestBlocked = false;
            // The trigger must see the explicit unblock before the original key is written back.
            await db.SaveChangesAsync(token);
            user!.EntraOid = identity.GuestKey!;
            user.HomeTenantId = identity.GuestHomeTenant!;
            user.UpdatedAt = now;
        }

        await audit.WriteAsync(customerId, actorId,
            change == IdentityChange.ReturnToGuest ? "customer_identity.returned" : "customer_identity.changed",
            "customer_identity", identity.Id, "success", new
            {
                change = change.ToString(), before = expected.ToString(), after = next.ToString(),
                previousRole, identity.Role, previousGrant, identity.MayRequestChanges, identity.UserId, identity.GuestBlocked
            }, token);
        if (grants)
        {
            // Another decision may have paused access since the first check. The commit takes the same lock.
            await db.Access.LockAsync(token);
            if (await db.AccessStates.AsNoTracking().AnyAsync(s => s.HeldAt != null, token)) return false;
        }
        await tx.CommitAsync(token);
        return true;
    }

    private async Task<bool> ApproveAsync(Identity identity, User? user, DateTimeOffset now, CancellationToken token)
    {
        var oid = identity.ObjectId.ToString("D");
        var tenant = identity.TenantId.ToString("D");
        if (await db.Users.AnyAsync(u => u.EntraOid == oid && u.HomeTenantId == tenant && u.Id != identity.UserId, token)
            || await db.CustomerIdentities.AnyAsync(i => i.GuestBlocked && i.GuestKey == oid && i.GuestHomeTenant == tenant, token))
            return false;
        if (user == null)
        {
            user = new User
            {
                Id = Guid.NewGuid(), CustomerId = identity.CustomerId, CreatedAt = now,
                DisplayName = identity.DisplayName ?? "", Email = identity.Email ?? ""
            };
            db.Users.Add(user);
        }
        else if (identity.UserId == null || identity.GuestKey != null && !identity.GuestBlocked)
        {
            if (user.GuestSuspendedAt != null)
            {
                SuspendedGuestLink = true;
                return false;
            }
            // Partner staff are stored without a customer, so the caller's lookup by customer never returns them.
            if (await db.CustomerIdentities.AnyAsync(i => i.UserId == user.Id && i.Id != identity.Id, token)
                || identity.GuestKey != null && (identity.GuestKey != user.EntraOid || identity.GuestHomeTenant != user.HomeTenantId))
                return false;
            identity.GuestKey = user.EntraOid;
            identity.GuestHomeTenant = user.HomeTenantId;
            identity.GuestBlocked = true;
        }
        // Keep a linked guest's address if the request supplies no usable mailbox.
        if (identity.UserId == null && NotificationAddress.IsValid(identity.Email))
            user.ContactEmail = identity.Email;
        identity.UserId = user.Id;
        user.EntraOid = oid;
        user.HomeTenantId = tenant;
        user.UpdatedAt = now;
        return true;
    }

    // A caller may have inspected the request before waiting for the customer lock.
    private Task RefreshAsync(object? entity, CancellationToken token) =>
        entity == null ? Task.CompletedTask : db.Entry(entity).ReloadAsync(token);

    private async Task<Customer?> LockAsync(Guid id, CancellationToken token)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {id} FOR NO KEY UPDATE", token);
        return await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, token);
    }

    private async Task<bool> FullAsync(Guid id, CancellationToken token) =>
        await db.CustomerIdentities.CountAsync(i => i.CustomerId == id && i.Status == IdentityState.Pending, token)
            >= IdentityStates.MaxPending;

    private static bool SameTenant(string text, Guid tenant) => Guid.TryParse(text, out var value) && value == tenant;

    private async Task<Guid?> FindCustomerAsync(Guid tenant, CancellationToken token)
    {
        // Legacy customers can use any GUID spelling. Ambiguous registrations fail closed.
        var customers = await db.Customers.Select(c => new { c.Id, c.TenantId }).ToListAsync(token);
        return customers.Where(c => SameTenant(c.TenantId, tenant)).Take(2).ToArray() is [var match] ? match.Id : null;
    }
}

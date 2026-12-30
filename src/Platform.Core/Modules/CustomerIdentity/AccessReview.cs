using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.Core.Modules.CustomerIdentity;

public sealed record RecoveryConfirmation(string Revision, string[] Fingerprints);
public sealed record RecoveryPerson(Guid Id, Guid CustomerId, Guid? UserId, Guid TenantId, Guid ObjectId,
    string? Email, string? DisplayName, string Status, string? Role, string? GuestKey, string? GuestHomeTenant, bool GuestBlocked, bool MayRequestChanges);
public sealed record RecoveryGuest(Guid Id, Guid CustomerId, string DisplayName, string Email, string EntraOid, string HomeTenantId, DateTimeOffset? SuspendedAt);
public sealed record RecoveryCustomer(Guid Id, string TenantId, string Name, string Status, bool PortalSignInEnabled,
    string[] AllowedModules, string[] DisabledModules, RecoveryPerson[] People, RecoveryGuest[] Guests, string Fingerprint);
public sealed record AccessReview(string State, DateTimeOffset? Since, string? Reason, bool RecordApplied,
    string[] Unmatched, int Total, RecoveryCustomer[] Customers, string Revision, bool NeedsCheck)
{
    internal bool Matches(RecoveryConfirmation confirmation, bool opening, Guid? tenant)
    {
        if (confirmation.Revision != Revision || confirmation.Fingerprints == null) return false;
        if (!opening) return NeedsCheck && confirmation.Fingerprints.Length == 0;
        if (NeedsCheck || State != "held") return false;
        var selected = tenant == null ? Customers : Customers.Where(c =>
            Guid.TryParse(c.TenantId, out var id) && id == tenant).ToArray();
        return (tenant == null || selected.Length == 1) &&
            selected.Select(c => c.Fingerprint).Order().SequenceEqual(confirmation.Fingerprints.Order());
    }
}

public sealed partial class AccessRecovery
{
    private static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public async Task<bool> HasPauseAsync(CancellationToken token)
    {
        var state = await db.AccessStates.AsNoTracking().SingleOrDefaultAsync(token);
        return state?.PendingWrite == true ||
            await Evaluate(db, store.Read(), state, false, token) is RestoreResult.Hold or RestoreResult.CatchUp ||
            await db.Customers.AnyAsync(c => c.AccessHold, token);
    }

    public async Task<AccessReview> ReadAsync(CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var state = await db.AccessStates.AsNoTracking().SingleOrDefaultAsync(token);
        var file = store.Read();
        return await Review(state, file, await Evaluate(db, file, state, false, token), token);
    }

    private async Task<AccessReview> Review(AccessState? state, (bool Exists, AccessRecord? Record) file,
        RestoreResult result, CancellationToken token)
    {
        var total = await db.Customers.CountAsync(token);
        var hold = result == RestoreResult.Hold;
        var pending = !hold && (state?.PendingWrite == true || result == RestoreResult.CatchUp);
        var check = pending || hold && (state?.HeldAt == null ||
            (!state.RecordApplied || file.Record?.Counter > state.Counter) &&
            CanApply(file.Record, state.Installation, total != 0));
        var customers = await db.Customers.AsNoTracking().Where(c => hold || pending || c.AccessHold)
            .OrderBy(c => c.Id).Select(c => new { c.Id, c.Name, c.TenantId, c.Status, c.PortalSignInEnabled,
                c.AllowedModules, c.DisabledModules, c.AccessHold }).ToArrayAsync(token);
        var ids = customers.Select(c => c.Id).ToArray();
        var people = (await db.CustomerIdentities.AsNoTracking().Where(i => ids.Contains(i.CustomerId)).OrderBy(i => i.Id)
            .Select(i => new RecoveryPerson(i.Id, i.CustomerId, i.UserId, i.TenantId, i.ObjectId, i.Email, i.DisplayName,
                i.Status.ToString(), i.Role, i.GuestKey, i.GuestHomeTenant, i.GuestBlocked, i.MayRequestChanges))
            .ToArrayAsync(token)).ToLookup(i => i.CustomerId);
        var users = (await db.Users.AsNoTracking().Where(u => u.CustomerId != null && ids.Contains(u.CustomerId.Value))
            .OrderBy(u => u.Id).Select(u => new RecoveryGuest(u.Id, u.CustomerId!.Value, u.DisplayName, u.Email, u.EntraOid, u.HomeTenantId, u.GuestSuspendedAt))
            .ToArrayAsync(token)).ToLookup(u => u.CustomerId);
        // Bind every confirmation to the whole review, including the record and the set of tenants.
        // Never keep a confirmation across partial recovery or a new guest or customer.
        var revision = Digest(new { state, file.Exists, file.Record, total, customers, people = people.SelectMany(g => g),
            users = users.SelectMany(g => g) });
        var rows = customers.Select(c =>
        {
            var identities = people[c.Id].ToArray();
            var guests = users[c.Id].Where(u => !identities.Any(i => i.UserId == u.Id && (i.GuestBlocked || i.GuestKey == null)));
            return new RecoveryCustomer(c.Id, c.TenantId, c.Name, c.Status, c.PortalSignInEnabled,
                c.AllowedModules, c.DisabledModules, identities, guests.ToArray(), Digest(new { revision, c.Id }));
        }).ToArray();
        return new(pending ? "waiting" : hold || rows.Length > 0 ? "held" : "none", state?.HeldAt,
            state?.Reason ?? (hold ? "The database and access record do not match." : null),
            state?.RecordApplied == true, state?.Unmatched ?? [], total, rows, revision, check);
    }

    private static bool CanApply(AccessRecord? source, Guid installation, bool populated) =>
        source != null && (installation == Guid.Empty || source.Installation == installation) &&
        (source.Customers.Length != 0 || !populated);
}

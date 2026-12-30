using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.CustomerIdentity;

// One interceptor per context. Count once, even if a command saves several times (returning a guest).
internal sealed class AccessCommit(AccessRecordStore store) : DbTransactionInterceptor
{
    internal const long LockId = 8241775201;
    private Guid? changed;
    private AccessRecord? snapshot;

    // Another sign-in of the same person changes no access, so it needs neither the counter nor a new record.
    private static readonly string[] Harmless = [nameof(Entities.CustomerIdentity.LastSignInAt),
        nameof(Entities.CustomerIdentity.UpdatedAt), nameof(Entities.CustomerIdentity.DisplayName), nameof(Entities.CustomerIdentity.Email)];

    internal static bool ChangesAccess(PlatformDbContext db) =>
        db.ChangeTracker.Entries<Entities.CustomerIdentity>().Any(e => e.State is EntityState.Added or EntityState.Deleted ||
            e.State == EntityState.Modified && e.Properties.Any(p => p.IsModified && !Harmless.Contains(p.Metadata.Name)))
        || db.ChangeTracker.Entries<Customer>().Any(e => e.State is EntityState.Added or EntityState.Deleted ||
            e.State == EntityState.Modified && (e.Property(c => c.Status).IsModified || e.Property(c => c.AllowedModules).IsModified ||
            e.Property(c => c.DisabledModules).IsModified || e.Property(c => c.PortalSignInEnabled).IsModified))
        || db.ChangeTracker.Entries<User>().Any(e => e.State is EntityState.Added or EntityState.Deleted
            ? e.Entity.GuestSuspendedAt != null : e.Property(u => u.GuestSuspendedAt).IsModified)
        // Counted, so that an older backup cannot quietly turn the switch on again.
        || db.ChangeTracker.Entries<AccessState>().Any(e => e.State == EntityState.Modified && e.Property(s => s.NewGuests).IsModified);

    internal void Count(Guid transactionId) => changed = transactionId;

    public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData data,
        InterceptionResult result) => changed == data.TransactionId
            ? throw new InvalidOperationException("Use CommitAsync for customer access changes.") : result;

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData data, InterceptionResult result, CancellationToken token = default)
    {
        if (changed != data.TransactionId) return result;
        snapshot = null;
        var db = (PlatformDbContext)data.Context!;
        // All customer locks have already been taken. Acquire the session lock only after the snapshot
        // is ready, under the same transaction lock. PostgreSQL releases both on connection loss.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockId})", token);
        var state = await db.AccessStates.AsNoTracking().SingleOrDefaultAsync(token);
        if (state == null) return result;
        var file = store.Read();
        var check = await AccessRecovery.Evaluate(db, file, state, false, token);
        // Keep counting staff decisions during review. Never replace evidence that has not been applied.
        var publish = check is RestoreResult.Normal or RestoreResult.CatchUp ||
            state.HeldAt != null && state.RecordApplied && state.Unmatched.Length == 0 &&
            file.Record?.Installation == state.Installation && file.Record.Counter <= state.Counter;
        // A staff edit must not bring a restored counter level with the record and conceal the restore.
        // The same applies to a restored backup that was already paused.
        if (!publish && (state.HeldAt == null || file.Record?.Counter > state.Counter))
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE access_state SET held_at = coalesce(held_at, now()), reason = {AccessRecovery.Mismatch},
                    record_applied = false, new_guests = false
                """, token);
        }
        state.Counter = checked(state.Counter + 1);
        await db.Database.ExecuteSqlAsync($"UPDATE access_state SET counter = {state.Counter}, pending_write = {publish}, written = {file.Record?.Counter ?? 0}", token);
        if (publish)
        {
            snapshot = await AccessRecord.Capture(db, state, token);
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock({LockId})", token);
        }
        return result;
    }

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData data, CancellationToken token = default)
    {
        // The session lock may outlive the failed commit. Close this connection instead of returning it to the pool.
        if (changed == data.TransactionId) Release(data.Context!);
        snapshot = null;
        return Task.CompletedTask;
    }

    internal static void Release(DbContext db)
    {
        if (db.Database.GetDbConnection() is NpgsqlConnection connection) NpgsqlConnection.ClearPool(connection);
    }

    public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
        CancellationToken token = default)
    {
        if (changed != data.TransactionId || snapshot == null) return;
        var record = snapshot;
        snapshot = null;
        // The commit has succeeded. Finish even if the HTTP request was cancelled.
        using var command = data.Context!.Database.GetDbConnection().CreateCommand();
        try
        {
            if (store.Write(record))
            {
                command.CommandText = "UPDATE access_state SET pending_write = false";
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
        }
        finally
        {
            command.CommandText = $"SELECT pg_advisory_unlock({LockId})";
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}

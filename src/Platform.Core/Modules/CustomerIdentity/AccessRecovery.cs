using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Core.Modules.CustomerIdentity;

public enum RecoveryRefusal { Changed, NotPaused, RecordNotApplied, Unmatched, WriteFailed }

public sealed partial class AccessRecovery(PlatformDbContext db, AccessRecordStore store) : ICustomerAccessHold
{
    /// <summary>Why the last command was refused, in words for the administrator on the server.</summary>
    public string? Problem { get; private set; }

    public RecoveryRefusal Refusal { get; private set; }

    private bool Refuse(string problem, RecoveryRefusal refusal = RecoveryRefusal.Changed)
    {
        Refusal = refusal;
        Problem = problem;
        return false;
    }

    public const string Message = "Customer access is paused after a restore. Contact your partner.";

    internal static async Task<RestoreResult> Evaluate(PlatformDbContext db, (bool Exists, AccessRecord? Record) file,
        AccessState? state, bool update, CancellationToken token)
    {
        var populated = (state == null || !file.Exists && state.Counter == 0) &&
            (await db.Customers.AnyAsync(token) || await db.Users.AnyAsync(token));
        return RestoreCheck.Evaluate(new(state?.HeldAt != null, populated, state?.Installation, state?.Counter,
            file.Exists, file.Record?.Installation, file.Record?.Counter, update,
            state is { PendingWrite: true } ? state.Written : null));
    }

    public Task LockAsync(CancellationToken token) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({AccessCommit.LockId})", token);

    public async Task<bool> IsHeldAsync(CancellationToken token)
    {
        // A matching pair needs no write lock. Recheck a mismatch under the writer lock.
        var state = await db.AccessStates.AsNoTracking().SingleOrDefaultAsync(token);
        if (state?.HeldAt != null) return true;
        if (state is { PendingWrite: false } && await Evaluate(db, store.Read(), state, false, token) == RestoreResult.Normal)
            return false;
        if (db.Database.CurrentTransaction == null)
        {
            await RunAsync("check", token: token);
            return await db.AccessStates.AsNoTracking().AnyAsync(s => s.HeldAt != null || s.PendingWrite, token)
                || !await db.AccessStates.AnyAsync(token);
        }
        await LockAsync(token);
        state = await db.AccessStates.AsNoTracking().SingleOrDefaultAsync(token);
        var result = await Evaluate(db, store.Read(), state, false, token);
        if (state == null || result is RestoreResult.Initialize or RestoreResult.Hold) return true;
        if (result == RestoreResult.CatchUp || state.PendingWrite)
        {
            if (!store.Write(await AccessRecord.Capture(db, state, token))) return true;
            await db.Database.ExecuteSqlRawAsync("UPDATE access_state SET pending_write = false", token);
        }
        return false;
    }

    // Only the update trial may leave proof. Database configuration belongs to the database itself,
    // so a dump without CREATE DATABASE does not carry it to the replacement.
    public async Task MarkUpdateAsync()
    {
        await db.Database.ExecuteSqlRawAsync("""
            DO $mark$ BEGIN
                EXECUTE format('ALTER DATABASE %I SET styrimp.update_mark = %L', current_database(),
                    replace(gen_random_uuid()::text, '-', '') || '.' || floor(extract(epoch from now()))::bigint);
            END $mark$
            """);
    }

    private async Task<bool> ConsumeMark(CancellationToken token)
    {
        var mark = await db.Database.SqlQuery<string?>($"""
            SELECT split_part(setting, '=', 2) AS "Value"
            FROM pg_db_role_setting s CROSS JOIN LATERAL unnest(s.setconfig) AS setting
            WHERE s.setdatabase = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND s.setrole = 0 AND split_part(setting, '=', 1) = 'styrimp.update_mark'
            """).SingleOrDefaultAsync(token);
        if (string.IsNullOrEmpty(mark)) return false;
        await db.Database.ExecuteSqlRawAsync("""
            DO $reset$ BEGIN
                EXECUTE format('ALTER DATABASE %I RESET styrimp.update_mark', current_database());
            END $reset$
            """, token);
        // The update backs up all files between the mark and the migration, which can take hours.
        // The clock may be corrected in between, in either direction.
        return mark.Split('.') is [var nonce, var time] && Guid.TryParseExact(nonce, "N", out _) &&
            long.TryParse(time, out var seconds) && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) <= 6 * 3600;
    }

    internal const string Mismatch = "Record missing, damaged or inconsistent";

    public async Task<bool> RunAsync(string action, Guid? tenant = null, Stream? copy = null,
        TextWriter? output = null, CancellationToken token = default,
        Guid? actor = null, RecoveryConfirmation? confirmation = null)
    {
        Refusal = RecoveryRefusal.Changed;
        Problem = null;
        var supplied = copy == null ? null : AccessRecordStore.Decode(copy);
        if (action == "use-record" && supplied == null) return Refuse("This file is not a complete access record. Choose another copy.");
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("SELECT id FROM customers ORDER BY id FOR NO KEY UPDATE", token);
        await LockAsync(token);
        var update = action == "migrate" && await ConsumeMark(token);
        var file = store.Read();
        var state = await db.AccessStates.AsNoTracking().SingleOrDefaultAsync(token);
        var result = await Evaluate(db, file, state, update, token);
        if (actor != null)
        {
            var current = await Review(state, file, result, token);
            if (action == "open" && current.State == "none")
                return Refuse("No customer is paused.", RecoveryRefusal.NotPaused);
            if (confirmation == null || !current.Matches(confirmation, action == "open", tenant))
                return Refuse("Access changed during review. Check the current list again.");
        }
        if (state == null)
        {
            // Only a backup from before counting began can be unbound. A counted installation
            // keeps its ID even at counter zero and must reject another installation's copy.
            var unbound = result == RestoreResult.Hold || action == "stage";
            state = new AccessState
            {
                Installation = file.Record?.Installation ?? supplied?.Installation ?? (unbound ? Guid.Empty : Guid.NewGuid()),
                // An update from a version without this table keeps its behavior. A new installation starts with the switch off.
                NewGuests = update && result == RestoreResult.Initialize
            };
            db.Add(state);
        }
        else db.Attach(state);
        db.Recovering = true;
        try
        {
            var staged = action == "stage";
            var opening = action == "open";
            Guid? openedCustomer = null;
            var bootstrap = supplied != null && state.Counter == 0 && state.HeldAt == null &&
                result == RestoreResult.Normal && !await db.Customers.AnyAsync(token) && !await db.Users.AnyAsync(u => u.CustomerId != null, token);
            var applied = false;
            var changeGrantsCleared = 0;
            var detected = result == RestoreResult.Hold && state.HeldAt == null;
            // A staff edit can detect the mismatch and set the hold first. Read it before a manual pause replaces the reason.
            var unresolved = state.HeldAt != null && !state.RecordApplied && state.Reason == Mismatch;
            // A record newer than the database shows a restored backup, also when that backup was already paused.
            var restored = file.Record?.Counter > state.Counter || supplied?.Counter > state.Counter;
            var pause = bootstrap || staged || action == "pause" || detected;
            var publish = result is RestoreResult.Initialize or RestoreResult.CatchUp || state.PendingWrite;
            if (pause)
            {
                state.HeldAt = DateTimeOffset.UtcNow;
                state.Reason = staged ? "Restored backup" : action == "pause" ? "Paused by administrator" : Mismatch;
                state.RecordApplied = false;
                state.PendingWrite = false;
                state.Unmatched = [];
                // The backup can be older than the decision to turn this off.
                if (action != "pause" || detected) state.NewGuests = false;
            }
            if (bootstrap)
            {
                state.Installation = supplied!.Installation;
                state.Counter = supplied.Counter;
                state.Reason = "Waiting for database restore";
                publish = true;
            }
            else if (state.HeldAt != null)
            {
                publish = false;
                await db.Customers.Where(c => !c.AccessHold).ExecuteUpdateAsync(s => s.SetProperty(c => c.AccessHold, true), token);
                // A manual reopening without trustworthy evidence must never revive an extra grant.
                if (staged || detected || unresolved || restored || !CanApply(file.Record, state.Installation,
                        file.Record?.Customers.Length == 0 && await db.Customers.AnyAsync(token)))
                    changeGrantsCleared = await db.CustomerIdentities.Where(i => i.MayRequestChanges)
                        .ExecuteUpdateAsync(s => s.SetProperty(i => i.MayRequestChanges, false), token);
                if (state.Installation == Guid.Empty)
                    state.Installation = file.Record?.Installation ?? supplied?.Installation ?? Guid.Empty;
                // The backup came from before counting began and took the ID of this new, still empty server.
                if (supplied != null && file.Record is { Counter: 0, Customers: [], People: [] } &&
                    file.Record.Installation == state.Installation) state.Installation = supplied.Installation;
                if (supplied != null && supplied.Installation != state.Installation)
                    return Refuse("This access record belongs to another installation.");
                if (!staged && (pause || !state.RecordApplied || supplied != null || file.Record?.Counter > state.Counter))
                {
                    foreach (var source in new[] { file.Record, supplied })
                    {
                        if (source == null) continue;
                        // An empty server's first record cannot account for people in an older backup.
                        if (!CanApply(source, state.Installation, source.Customers.Length == 0 && await db.Customers.AnyAsync(token))) continue;
                        applied = true;
                        changeGrantsCleared += await Reconcile.Apply(db, state, source, token);
                        state.RecordApplied = true;
                        if (source.Counter > state.Counter) state.NewGuests = false;
                        state.Counter = Math.Max(state.Counter, source.Counter);
                        await db.SaveChangesAsync(token);
                    }
                }
            }
            else if (supplied != null)
                return Refuse("Access is not paused and this installation is in use. Run access.sh pause first.");

            if (opening)
            {
                // Show newly discovered restrictions before accepting confirmation.
                if (pause || applied) return Refuse("The access data has just changed. Check the list again, then repeat the command.");
                var customers = await db.Customers.Where(c => c.AccessHold).ToListAsync(token);
                if (tenant == null && (!state.RecordApplied || state.Unmatched.Length != 0))
                    return Refuse(customers.Count == 0
                        ? "The database has no customers and no access record was applied, so a suspended customer could come back. Add your customers in the console, suspend those who must stay out, then open each one with open --customer <tenant-id>."
                        : state.RecordApplied
                        ? "Some entries need your own decision. Check them, then open each customer with open --customer <tenant-id>."
                        : "No access record was applied. Add one with use-record <file>, or check and open each customer with open --customer <tenant-id>.",
                        state.RecordApplied ? RecoveryRefusal.Unmatched : RecoveryRefusal.RecordNotApplied);
                if (tenant != null)
                {
                    customers = customers.Where(c => Guid.TryParse(c.TenantId, out var id) && id == tenant).ToList();
                    if (customers.Count != 1) return Refuse("No paused customer has this tenant ID.");
                    openedCustomer = customers[0].Id;
                    state.Unmatched = await db.Customers.AnyAsync(c => c.AccessHold && c.Id != customers[0].Id, token)
                        ? state.Unmatched.Where(x => !x.StartsWith($"{tenant:D} ", StringComparison.Ordinal)).ToArray() : [];
                }
                if (state.HeldAt == null && customers.Count == 0) return Refuse("No customer is paused.");
                foreach (var customer in customers) customer.AccessHold = false;
                if (state.Installation == Guid.Empty) state.Installation = Guid.NewGuid();
                state.HeldAt = null;
                state.Reason = null;
                state.Counter = checked(state.Counter + 1);
                publish = true;
            }

            if (publish)
            {
                state.PendingWrite = true;
                state.Written = file.Record?.Counter ?? 0;
            }
            if (changeGrantsCleared > 0 || db.ChangeTracker.HasChanges() || supplied != null || applied || actor != null)
            {
                var audit = new AuditService(db);
                var detail = new { action, tenant, state.Counter, state.RecordApplied, state.Reason, changeGrantsCleared, unmatched = state.Unmatched.Length };
                if (opening)
                    await audit.WriteAsync(openedCustomer, actor, "access.opened", "access", state.Installation, "success", detail, token);
                else if (actor != null && action == "check" && !pause)
                    await audit.WriteAsync(null, actor, "access.checked", "access", state.Installation, "success", detail, token);
                else
                    await audit.WriteAsync(null, actor, state.HeldAt != null ? "access.paused" : "access.initialized",
                        "access", state.Installation, "success", detail, token);
            }
            var snapshot = bootstrap ? supplied : publish ? await AccessRecord.Capture(db, state, token) : null;
            if (output != null) await Describe(state, output, token);
            if (snapshot != null) await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock({AccessCommit.LockId})", token);
            await db.Database.OpenConnectionAsync(token);
            try
            {
                await tx.CommitAsync(token);
                if (snapshot == null) return true;
                if (!store.Write(snapshot))
                {
                    return Refuse("The change is saved, but the access record could not be written. Free disk space. Customers stay out until STYRIMP can write it.", RecoveryRefusal.WriteFailed);
                }
                await db.Database.ExecuteSqlRawAsync("UPDATE access_state SET pending_write = false", CancellationToken.None);
                return true;
            }
            finally
            {
                // Still in the transaction means that the commit failed and the lock may be left on this connection.
                if (snapshot != null && db.Database.CurrentTransaction != null) AccessCommit.Release(db);
                else if (snapshot != null)
                    await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({AccessCommit.LockId})", CancellationToken.None);
                await db.Database.CloseConnectionAsync();
            }
        }
        finally
        {
            db.Recovering = false;
            db.ChangeTracker.Clear();
        }
    }

    private async Task Describe(AccessState state, TextWriter output, CancellationToken token)
    {
        output.WriteLine(state.HeldAt == null ? "There is no general pause. Check each customer below."
            : $"All customers are paused since {state.HeldAt:u}: {state.Reason}. " + (state.RecordApplied
                ? "The access record was applied." : "No access record was applied, so later restrictions may be missing."));
        output.WriteLine($"Installation {state.Installation}, change {state.Counter}.");
        output.WriteLine($"New guests: {(state.NewGuests ? "set up at their first sign-in" : "refused")}.");
        foreach (var item in state.Unmatched) output.WriteLine($"Decide yourself: {item}");
        foreach (var c in await db.Customers.AsNoTracking().OrderBy(c => c.Id).ToListAsync(token))
        {
            var held = state.HeldAt != null || c.AccessHold || state.PendingWrite;
            output.WriteLine();
            output.WriteLine($"{Plain(c.Name)} ({c.TenantId}): {c.Status}, access {(held ? "paused" : "open")}, customer sign-in {(c.PortalSignInEnabled ? "on" : "off")}");
            output.WriteLine($"  Modules: {List(c.AllowedModules)}. Turned off by the customer: {List(c.DisabledModules)}.");
            var people = await db.CustomerIdentities.AsNoTracking().Where(i => i.CustomerId == c.Id).ToListAsync(token);
            foreach (var i in people)
                output.WriteLine($"  Person {Plain(i.DisplayName)} {Plain(i.Email)} ({i.ObjectId}): {i.Status} {i.Role}{(i.MayRequestChanges ? ", may request changes" : "")}{(i.GuestBlocked ? $", earlier guest {i.GuestKey} blocked" : "")}");
            foreach (var u in await db.Users.AsNoTracking().Where(u => u.CustomerId == c.Id).ToListAsync(token))
                if (!people.Any(i => i.UserId == u.Id && (i.GuestBlocked || i.GuestKey == null)))
                    output.WriteLine($"  Guest {Plain(u.DisplayName)} {Plain(u.Email)} ({u.EntraOid} of tenant {u.HomeTenantId}): role comes from Entra{(u.GuestSuspendedAt is { } at ? $", suspended since {at:u}" : "")}");
        }

        static string List(string[] items) => items.Length == 0 ? "none" : string.Join(", ", items);
        // Names come from other directories. Keep control characters off the administrator's terminal.
        static string Plain(string? text) => new((text ?? "").Where(ch => !char.IsControl(ch) &&
            char.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.Format).ToArray());
    }
}

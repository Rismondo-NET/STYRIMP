using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services;

// The installed updater may predate the staff check. The candidate must check before its first migration.
internal static class StaffCutover
{
    internal const string Hold = "Staff membership could not be confirmed. Check database access and the server clock. " +
        "MSP and Partner Center must use the same partner directory. If you changed the MSP app, follow docs/APP-MSP.md " +
        "and run compose up -d --no-deps web api on the installed version first. Add acct to MSP access tokens, " +
        "sign out and sign in as a Partner.Admin member. Retry within seven days.";
    private static readonly Version CutoverVersion = new(0, 4, 21);
    private const string Marker = "staff_membership.cutover";

    internal static async Task<bool> StartAsync(PlatformDbContext db, IAuditService audit,
        EncryptedClientSecretStore store, ClientSecretRotationService rotation, string tenantId,
        string? partnerTenantId, bool stagedRestore, bool restoreCredentials, string? version, TextWriter? warnings = null)
    {
        if (stagedRestore && restoreCredentials)
            await rotation.RecoverMspAsync(CancellationToken.None, restored: true);

        MspActivation active;
        try { active = store.Msp(); }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE" && !stagedRestore)
        {
            // Keep the customer portal available. The bearer handler still refuses all staff tokens.
            return await RestartAsync(db, tenantId, partnerTenantId, version, null);
        }

        Guid? generation = active.Generation == Guid.Empty ? null : active.Generation;
        if (!stagedRestore && (active.ConfirmBy.HasValue || store.MspJournalPending()))
        {
            // Only an already migrated installation can defer recovery. Never promote a
            // pending payload, create proof or let a trial image take this restart path.
            if (!await RestartAsync(db, tenantId, partnerTenantId, version, active.ClientId, generation)) return false;
            try { await rotation.RecoverMspAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is ClientSecretException or IOException or UnauthorizedAccessException)
            {
                (warnings ?? Console.Error).WriteLine("MSP app recovery is pending. Check the credential volume and audit database. The API will retry.");
            }
            return true;
        }

        return await MigrateAsync(db, audit, active.ClientId.ToString(), tenantId, partnerTenantId,
            stagedRestore, version, generation);
    }

    private static bool Installed(string? version) =>
        Version.TryParse(version?.Split('-')[0], out var installed) && installed >= CutoverVersion;

    // Permission to start an already strict database is independent of permission to upgrade.
    // A recovery can change the activation before anyone signs in. Never copy old proof to it.
    private static async Task<bool> RestartAsync(PlatformDbContext db, string tenantId, string? partnerTenantId,
        string? version, Guid? app, Guid? generation = null)
    {
        if (!Installed(version) || !Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty ||
            !Guid.TryParse(partnerTenantId, out var partner) || partner != tenant ||
            (await db.Database.GetPendingMigrationsAsync()).Any()) return false;
        var restored = await db.Database.SqlQueryRaw<string>("""
            SELECT coalesce(current_setting('styrimp.restored_msp', true), '') AS "Value"
            """).SingleAsync();
        if (app.HasValue && restored == Binding(app.Value, tenant, generation)) return true;
        if (app.HasValue && !generation.HasValue) return await RecordedAsync(db, app.Value, tenant, null);
        var parts = restored.Split('/');
        if (parts.Length is 2 or 3 && parts[1] == tenant.ToString() &&
            Guid.TryParseExact(parts[0], "D", out var previous) && previous != Guid.Empty &&
            (parts.Length == 2 || Guid.TryParseExact(parts[2], "D", out var prior) && prior != Guid.Empty)) return true;
        return await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT FROM audit_events WHERE action = 'staff_membership.cutover'
                AND result = 'success' AND target_type = 'installation'
                AND detail->>'tenantId' = {tenant.ToString()}
                AND pg_input_is_valid(detail->>'clientId', 'uuid')
                AND detail->>'clientId' <> {Guid.Empty.ToString()}
            ) AS "Value"
            """).SingleAsync();
    }

    internal static async Task<bool> MigrateAsync(PlatformDbContext db, IAuditService audit, string clientId,
        string tenantId, string? partnerTenantId, bool stagedRestore, string? version, Guid? generation = null)
    {
        if (!Guid.TryParse(clientId, out var app) || app == Guid.Empty ||
            !Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty ||
            !Guid.TryParse(partnerTenantId, out var partner) || partner != tenant) return false;

        if (!stagedRestore && await RestartAsync(db, tenantId, partnerTenantId, version, app, generation)) return true;
        if (!stagedRestore && !await ReadyAsync(db, clientId, tenantId, generation)) return false;

        await db.Database.MigrateAsync();
        if (stagedRestore) await RememberRestoreAsync(db, app, tenant, generation);
        else await RecordAsync(db, audit, app, tenant, generation);
        return true;
    }

    private static string Binding(Guid app, Guid tenant, Guid? generation) => $"{app:D}/{tenant:D}" + (generation.HasValue ? $"/{generation:D}" : "");

    // Database settings survive a rename. pg_dump includes them in the archive, but our
    // pg_restore without --create skips them. Even if replayed, this setting is never proof.
    private static async Task RememberRestoreAsync(PlatformDbContext db, Guid app, Guid tenant, Guid? generation)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"SELECT set_config('styrimp.restored_msp', {Binding(app, tenant, generation)}, true)");
        await db.Database.ExecuteSqlRawAsync("""
            DO $restore$ BEGIN
                EXECUTE format('ALTER DATABASE %I SET styrimp.restored_msp = %L', current_database(),
                    current_setting('styrimp.restored_msp'));
            END $restore$
            """);
        await tx.CommitAsync();
    }

    internal static async Task<bool> ReadyAsync(PlatformDbContext db, string clientId, string tenantId, Guid? generation = null)
    {
        try
        {
            if (!Guid.TryParse(clientId, out var app) || app == Guid.Empty ||
                !Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty) return false;
            if (await UnusedAsync(db) || await RecordedAsync(db, app, tenant, generation)) return true;
            // The updater checked 168 hours immediately before stopping. Allow a day for backup and migration.
            return await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM audit_events
                    WHERE action = 'staff_membership.confirmed' AND result = 'success'
                      AND target_id IS NOT DISTINCT FROM {generation}::uuid
                      AND created_at BETWEEN now() - interval '192 hours' AND now()
                      AND lower(detail->>'clientId') = {app.ToString()}
                      AND lower(detail->>'tenantId') = {tenant.ToString()}
                ) AS "Value"
                """).SingleAsync();
        }
        catch (Exception) { return false; }
    }

    // Nobody can have signed in while users and customers are empty and only the first migration wrote audit events. This also lets an
    // interrupted first installation finish. Tables without our migration history belong to somebody else.
    private static async Task<bool> UnusedAsync(PlatformDbContext db)
    {
        Task<bool> Ask(string sql) => db.Database.SqlQueryRaw<bool>(sql).SingleAsync();
        if (await Ask("""SELECT NOT EXISTS (SELECT FROM pg_catalog.pg_tables WHERE schemaname = 'public') AS "Value" """)) return true;
        if (!await Ask("""SELECT to_regclass('public."__EFMigrationsHistory"') IS NOT NULL AS "Value" """)) return false;
        foreach (var (table, rows) in new[] { ("users", "true"), ("customers", "true"), ("audit_events", $"action NOT IN ('{Marker}', 'access.initialized')") })
            if (await Ask($"""SELECT to_regclass('public.{table}') IS NOT NULL AS "Value" """) &&
                await Ask($"""SELECT EXISTS (SELECT FROM public.{table} WHERE {rows}) AS "Value" """)) return false;
        return true;
    }

    internal static Task<bool> RecordedAsync(PlatformDbContext db, Guid clientId, Guid tenantId, Guid? generation)
    {
        var detail = JsonSerializer.Serialize(new { clientId, tenantId });
        return db.AuditEvents.AnyAsync(e => e.Action == Marker && e.Result == "success" && e.Detail == detail && e.TargetId == generation);
    }

    internal static async Task RecordAsync(PlatformDbContext db, IAuditService audit, Guid clientId, Guid tenantId, Guid? generation = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Access.LockAsync(CancellationToken.None);
        if (!await RecordedAsync(db, clientId, tenantId, generation))
            await audit.WriteAsync(null, null, "staff_membership.cutover", "installation", generation, "success", new { clientId, tenantId });
        await tx.CommitAsync();
    }
}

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
    private const string Marker = "staff_membership.cutover";

    internal static async Task<bool> MigrateAsync(PlatformDbContext db, IAuditService audit, string clientId,
        string tenantId, string? partnerTenantId, bool stagedRestore, string? version, Guid? generation = null)
    {
        if (!Guid.TryParse(clientId, out var app) || app == Guid.Empty ||
            !Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty ||
            !Guid.TryParse(partnerTenantId, out var partner) || partner != tenant) return false;

        // A restart of the already migrated copy is not an upgrade. Trial images and unknown
        // versions must always pass the normal check, even on a previously restored database.
        var restart = !stagedRestore && Version.TryParse(version?.Split('-')[0], out var installed) &&
            installed >= new Version(0, 4, 20) &&
            await db.Database.SqlQuery<bool>($"""
                SELECT coalesce(current_setting('styrimp.restored_msp', true) = {Binding(app, tenant, generation)}, false) AS "Value"
                """).SingleAsync() && !(await db.Database.GetPendingMigrationsAsync()).Any();
        if (!stagedRestore && !restart && !await ReadyAsync(db, clientId, tenantId, generation)) return false;

        await db.Database.MigrateAsync();
        if (stagedRestore) await RememberRestoreAsync(db, app, tenant, generation);
        else if (!restart) await RecordAsync(db, audit, app, tenant, generation);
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

    private static Task<bool> RecordedAsync(PlatformDbContext db, Guid clientId, Guid tenantId, Guid? generation)
    {
        var detail = JsonSerializer.Serialize(new { clientId, tenantId });
        return db.AuditEvents.AnyAsync(e => e.Action == Marker && e.Result == "success" && e.Detail == detail && e.TargetId == generation);
    }

    internal static async Task RecordAsync(PlatformDbContext db, IAuditService audit, Guid clientId, Guid tenantId, Guid? generation = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Access.LockAsync(CancellationToken.None);
        if (!await RecordedAsync(db, clientId, tenantId, generation))
            await audit.WriteAsync(null, null, Marker, "installation", generation, "success", new { clientId, tenantId });
        await tx.CommitAsync();
    }
}

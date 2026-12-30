using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services;

// The installed updater may predate the staff check. The candidate must check before its first migration.
internal static class StaffCutover
{
    internal const string Hold = "Staff membership could not be confirmed. From 0.4.18 or earlier, install 0.4.19 first " +
        "from https://github.com/Rismondo-NET/STYRIMP/releases/tag/v0.4.19. Add acct to access tokens in STYRIMP - MSP, " +
        "sign in again as a Partner.Admin member and retry the update within seven days.";
    private const string Marker = "staff_membership.cutover";

    internal static async Task<bool> MigrateAsync(PlatformDbContext db, IAuditService audit, string clientId,
        string tenantId, bool stagedRestore, string? version, Guid? generation = null)
    {
        if (!Guid.TryParse(clientId, out var app) || app == Guid.Empty ||
            !Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty) return false;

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
            if (!await db.Database.SqlQuery<bool>($"""SELECT to_regclass('public.users') IS NOT NULL AS "Value" """).SingleAsync()
                || !await db.Users.AnyAsync(u => u.CustomerId == null)
                || await RecordedAsync(db, app, tenant, generation)) return true;
            return await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM audit_events
                    WHERE action = 'staff_membership.confirmed' AND result = 'success'
                      AND target_id IS NOT DISTINCT FROM {generation}::uuid
                      AND created_at BETWEEN now() - interval '7 days' AND now()
                      AND lower(detail->>'clientId') = {app.ToString()}
                      AND lower(detail->>'tenantId') = {tenant.ToString()}
                ) AS "Value"
                """).SingleAsync();
        }
        catch (Exception) { return false; }
    }

    private static Task<bool> RecordedAsync(PlatformDbContext db, Guid clientId, Guid tenantId, Guid? generation = null)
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

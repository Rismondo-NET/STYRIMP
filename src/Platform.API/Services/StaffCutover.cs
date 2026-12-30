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

    internal static async Task<bool> ReadyAsync(PlatformDbContext db, string clientId, string tenantId)
    {
        try
        {
            if (!await db.Database.SqlQuery<bool>($"""SELECT to_regclass('public.users') IS NOT NULL AS "Value" """).SingleAsync()
                || !await db.Users.AnyAsync(u => u.CustomerId == null)
                || await db.AuditEvents.AnyAsync(e => e.Action == Marker && e.Result == "success")) return true;
            if (!Guid.TryParse(clientId, out var app) || app == Guid.Empty ||
                !Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty) return false;
            return await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM audit_events
                    WHERE action = 'staff_membership.confirmed' AND result = 'success'
                      AND created_at BETWEEN now() - interval '7 days' AND now()
                      AND lower(detail->>'clientId') = {app.ToString()}
                      AND lower(detail->>'tenantId') = {tenant.ToString()}
                ) AS "Value"
                """).SingleAsync();
        }
        catch (Exception) { return false; }
    }

    internal static async Task RecordAsync(PlatformDbContext db, IAuditService audit, bool restored)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Access.LockAsync(CancellationToken.None);
        if (!await db.AuditEvents.AnyAsync(e => e.Action == Marker && e.Result == "success"))
            await audit.WriteAsync(null, null, Marker, "installation", null, "success", new { restored });
        await tx.CommitAsync();
    }
}

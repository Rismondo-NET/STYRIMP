using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.API.Services.Certificates;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class BackupRoutes
{
    // An explicit null requests one backup. An omitted or malformed value never starts work.
    private sealed record Change(Guid Revision, BackupValues? Values);
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 3
    };

    public static void MapBackupRoutes(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/backups").RequireAuthorization();
        group.MapGet("", ReadAsync);
        group.MapPost("", SubmitAsync);
    }

    private static bool IsAdmin(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        return context.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);
    }

    private static IResult Error(int status, string code, string message) => Results.Json(new { code, message }, statusCode: status);
    private static IResult Forbidden() => Error(403, "PARTNER_ADMIN_REQUIRED", "Only partner administrators can manage backups.");
    private static IResult Busy() => Error(409, "PLATFORM_BUSY", "Wait for the current backup, update, certificate or settings change to finish, then try again.");
    private static IResult Invalid() => Error(400, "BACKUP_INVALID", "Enter a Vienna time as HH:MM and keep between 1 and 90 backups.");
    private static IResult Unavailable() => Error(503, "BACKUP_UNAVAILABLE", "Could not confirm backup status. Check the host service and try again.");

    private static async Task<IResult> ReadAsync(HttpContext context, GeneralSettingsExchange exchange,
        PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        try
        {
            var status = exchange.ReadBackups();
            if (status == null) return Unavailable();
            await status.ObserveAsync(db, audit, token);
            return Results.Ok(new { status.Revision, status.Values, status.FreeBytes, status.LowSpace,
                status.LastRun, status.LastResult, status.Backups, status.Total, pending = exchange.BackingUp });
        }
        catch { return Unavailable(); }
    }

    private static async Task<IResult> SubmitAsync(HttpContext context, GeneralSettingsExchange exchange,
        UpdateExchange updates, CertificateExchange certificates, PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        if (!IsAdmin(context)) return Forbidden();
        if (!context.Request.HasJsonContentType()) return Error(415, "JSON_REQUIRED", "Send the request as JSON.");
        var buffer = new byte[4097];
        var n = await context.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (n == buffer.Length) return Error(413, "BACKUP_SIZE", "Send up to 4 KiB.");
        Change? change;
        try { change = JsonSerializer.Deserialize<Change>(buffer.AsSpan(0, n), Strict); }
        catch (JsonException) { return Invalid(); }
        if (change == null || change.Revision == Guid.Empty || change.Values is { Valid: false }) return Invalid();

        if (!await updates.Writer.WaitAsync(0, token)) return Busy();
        try
        {
            var status = exchange.ReadBackups();
            if (status == null) return Unavailable();
            using var lease = exchange.Lease();
            if (exchange.Pending || exchange.BackingUp || certificates.Pending || updates.Queued ||
                updates.Read().State is "checking" or "preparing" or "installing" or "recovery" ||
                await db.CertificateDeployments.AnyAsync(d => d.State == "installing", token)) return Busy();
            status = exchange.ReadBackups();
            if (status == null) return Unavailable();
            await status.ObserveAsync(db, audit, token);
            if (change.Revision != status.Revision)
                return Error(409, "BACKUP_CHANGED", "Backup settings changed. Reload the page and review them.");
            if (change.Values == null && status.LowSpace)
                return Error(409, "BACKUP_SPACE", "There is too little disk space. Free some space and try again.");
            var actor = context.GetRequiredResolvedRequestContext().UserId;
            var id = Guid.NewGuid();
            await audit.WriteAsync(null, actor, "backup.requested", "backup", id, "requested",
                new { previous = status.Values, change.Values }, token);
            try { exchange.PublishBackup(id, status.Revision, change.Values); }
            catch
            {
                await audit.WriteAsync(null, actor, "backup.outcome", "backup", id, "failure",
                    new { state = "publication" }, CancellationToken.None);
                return Unavailable();
            }
            return Results.Accepted(value: new { requestId = id });
        }
        catch (IOException) { return Busy(); }
        catch { return Unavailable(); }
        finally { updates.Writer.Release(); }
    }
}

using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

public static class AccessRecoveryRoutes
{
    public static void MapAccessRecoveryRoutes(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/access-recovery").RequireAuthorization();
        group.MapGet("", async (HttpContext http, PlatformDbContext db, CancellationToken token) =>
            IsAdmin(http) ? Results.Ok(await db.Access.ReadAsync(token)) : Forbidden());
        group.MapGet("/status", async (HttpContext http, PlatformDbContext db, CancellationToken token) =>
            IsAdmin(http) ? Results.Ok(new { accessPaused = await PauseStatus(db, token) }) : Forbidden());
        group.MapPost("/check", (RecoveryConfirmation request, HttpContext http, PlatformDbContext db, CancellationToken token) =>
            Change("check", null, request, http, db, token));
        group.MapPost("/open-all", (RecoveryConfirmation request, HttpContext http, PlatformDbContext db, CancellationToken token) =>
            Change("open", null, request, http, db, token));
        group.MapPost("/open/{tenant:guid}", (Guid tenant, RecoveryConfirmation request, HttpContext http, PlatformDbContext db, CancellationToken token) =>
            Change("open", tenant, request, http, db, token));
    }

    internal static async Task<bool?> PauseStatus(PlatformDbContext db, CancellationToken token)
    {
        try { return await db.Access.HasPauseAsync(token); }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    private static bool IsAdmin(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal);
    }

    private static IResult Forbidden() => Results.Json(new { message = "Only partner administrators can review access." }, statusCode: 403);

    private static async Task<IResult> Change(string action, Guid? tenant, RecoveryConfirmation request,
        HttpContext http, PlatformDbContext db, CancellationToken token)
    {
        if (!IsAdmin(http)) return Forbidden();
        var recovery = db.Access;
        if (!await recovery.RunAsync(action, tenant, token: token, actor: http.GetRequiredResolvedRequestContext().UserId,
            confirmation: request))
        {
            var (code, message) = recovery.Refusal switch
            {
                RecoveryRefusal.NotPaused => ("NOT_PAUSED", "No recovery pause remains. Refresh the list."),
                RecoveryRefusal.RecordNotApplied => ("RECORD_NOT_APPLIED", "No record was applied. Verify each customer and lift each pause separately."),
                RecoveryRefusal.Unmatched => ("UNMATCHED_ENTRIES", "Some entries did not match. Check them and lift each pause separately."),
                RecoveryRefusal.WriteFailed => ("ACCESS_WRITE_FAILED", "The change was saved, but customers are still paused. Check disk space and permissions, then retry the write."),
                _ => ("REVIEW_CHANGED", "Access changed or the review is incomplete. Check the current list again.")
            };
            return Results.Json(new { code, message }, statusCode: recovery.Refusal == RecoveryRefusal.WriteFailed ? 503 : 409);
        }
        return Results.Ok(await recovery.ReadAsync(token));
    }
}

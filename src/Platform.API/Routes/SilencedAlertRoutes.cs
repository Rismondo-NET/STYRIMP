using Platform.API.Services;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class SilencedAlertRoutes
{
    private const int Limit = 200;

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Preference(string AlertId, DateTimeOffset? Until);

    internal static void Map(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api/v1/attention").RequireAuthorization().OpenToCustomers().OpenToDeviceOperators();
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var roles = http.GetRequiredResolvedRequestContext().Roles;
            if (!CustomerRoles.IsKnown(roles) && !roles.Contains("Partner.Admin") && !roles.Contains("Partner.DeviceOperator"))
                return Results.Json(new { message = "Your role does not include alerts." }, statusCode: 403);
            try { return await next(context); }
            catch (JsonException) { return Invalid(); }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(new { message = "Could not confirm your alert preferences. Reload the page and try again." }, statusCode: 500);
            }
        });
        routes.MapGet("/silenced", ReadAsync);
        routes.MapPut("/silenced", ChangeAsync);
        routes.MapDelete("/silenced", ChangeAsync);
    }

    private static async Task<IResult> ReadAsync(HttpContext http, PlatformDbContext db, CancellationToken token)
    {
        var user = http.GetRequiredResolvedRequestContext().UserId;
        var now = DateTimeOffset.UtcNow;
        return Results.Ok(await db.SilencedAlerts.Where(x => x.UserId == user && (x.Until == null || x.Until > now))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.AlertId)
            .Select(x => new Preference(x.AlertId, x.Until)).ToListAsync(token));
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 512 } && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '.' or ',' or '-' or '_' or '+' or ' ');

    private static IResult Invalid() => Results.BadRequest(new
    {
        message = "Choose an alert and a time within the next seven days, or silence it until it changes."
    });

    private static async Task<IResult> ChangeAsync(HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        var viewer = http.GetRequiredResolvedRequestContext();
        var user = viewer.UserId;
        var remove = HttpMethods.IsDelete(http.Request.Method);
        if (!http.Request.HasJsonContentType()) return Invalid();
        var buffer = new byte[128 * 1024 + 1];
        var length = await http.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (length == buffer.Length) return Results.Json(new { message = "Save fewer alerts at once." }, statusCode: 413);

        using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
        // A batch imports browser preferences without replacing choices already made on another device.
        var import = !remove && json.RootElement.ValueKind == JsonValueKind.Array;
        var changes = import ? json.RootElement.Deserialize<Preference[]>(JsonSerializerOptions.Web)
            : [json.RootElement.Deserialize<Preference>(JsonSerializerOptions.Web)!];
        var now = DateTimeOffset.UtcNow;
        // The browser computes the time, and its clock may run ahead of this one.
        var latest = now.AddDays(7).AddHours(1);
        if (changes is not { Length: > 0 and <= Limit } ||
            changes.Any(x => x == null || !ValidId(x.AlertId) || x.Until <= now || x.Until > latest || remove && x.Until != null) ||
            changes.DistinctBy(x => x.AlertId).Count() != changes.Length) return Invalid();

        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Serialize pruning and upserts even when this user has no preferences yet.
        await db.Database.ExecuteSqlAsync($"SELECT id FROM users WHERE id = {user} FOR UPDATE", token);
        var existing = await db.SilencedAlerts.Where(x => x.UserId == user)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.AlertId).ToListAsync(token);
        var active = existing.Where(x => x.Until == null || x.Until > now).ToList();
        foreach (var change in changes)
        {
            var row = existing.FirstOrDefault(x => x.AlertId == change.AlertId);
            if (row != null && import && active.Contains(row)) continue;
            if (row != null) active.Remove(row);
            if (remove) continue;
            if (row == null)
            {
                row = new SilencedAlert { UserId = user, AlertId = change.AlertId };
                db.SilencedAlerts.Add(row);
            }
            row.Until = change.Until?.ToUniversalTime();
            row.CreatedAt = now;
            active.Add(row);
        }
        var keep = active.TakeLast(Limit).ToHashSet();
        db.SilencedAlerts.RemoveRange(existing.Where(x => !keep.Contains(x)));
        await audit.WriteAsync(viewer.CustomerId, user, remove ? "attention.restored" : "attention.silenced",
            "silenced_alerts", user, "success", new { count = changes.Length, import }, token);
        await tx.CommitAsync(token);
        return await ReadAsync(http, db, token);
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class WebhookRoutes
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Change(string Name, string? Address, Guid? CustomerId, string[] Areas,
        DateTimeOffset? ExpiresAt, bool Enabled, DateTimeOffset? UpdatedAt);
    private sealed record Version(DateTimeOffset? UpdatedAt);

    public static void MapWebhookRoutes(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api/v1/admin/webhooks").RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
        routes.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Error(403, "Only partner administrators can manage webhooks.");
            if (HttpMethods.IsPost(http.Request.Method) && !http.Request.HasJsonContentType())
                return Error(415, "Send the webhook settings as JSON.");
            try { return await next(context); }
            catch (JsonException) { return Error(400, "Check the receiver settings and try again."); }
            catch { return Error(503, "Could not confirm webhook settings. Check the encryption key and reload the page."); }
        });
        routes.MapGet("", List);
        routes.MapGet("/{id:guid}/deliveries", Deliveries);
        routes.MapPost("", (HttpContext http, CancellationToken token) => Write(http, null, "create", token));
        routes.MapPost("/{id:guid}/test", Test);
        foreach (var operation in new[] { "update", "rotate", "delete" })
            routes.MapPost("/{id:guid}/" + operation, (HttpContext http, Guid id, CancellationToken token) =>
                Write(http, id, operation, token));
    }

    private static IResult Error(int status, string message) =>
        Results.Json(new { code = "WEBHOOK_ERROR", message }, statusCode: status);

    private static async Task<IResult> List(PlatformDbContext db, NotificationMail mail, CancellationToken token)
    {
        var receivers = await db.Webhooks.OrderBy(h => h.Name).Select(h => new
        {
            h.Id, h.Name, h.Host, h.CustomerId, h.Areas, h.Enabled, h.ExpiresAt, h.UpdatedAt,
            lastDelivery = db.WebhookDeliveries.Where(d => d.WebhookId == h.Id).Max(d => d.DeliveredAt),
            failingSince = db.WebhookDeliveries.Where(d => d.WebhookId == h.Id && d.Revision == h.Revision && d.LastError != null &&
                (d.NextAttemptAt != null || !db.WebhookDeliveries.Any(s => s.WebhookId == h.Id && s.DeliveredAt > d.FailedAt)))
                .Min(d => (DateTimeOffset?)d.CreatedAt)
        }).ToListAsync(token);
        var customers = await db.Customers.OrderBy(c => c.Name).Select(c => new { c.Id, c.Name, c.TenantId }).ToListAsync(token);
        return Results.Ok(new { receivers, customers, mail.JobsEnabled });
    }

    private static async Task<IResult> Deliveries(Guid id, PlatformDbContext db, CancellationToken token) =>
        Results.Ok(await db.WebhookDeliveries.Where(d => d.WebhookId == id)
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Take(20)
            .Select(d => new { d.Id, d.CreatedAt, d.Attempts, d.NextAttemptAt, d.DeliveredAt, d.FailedAt, d.LastError,
                type = db.AuditEvents.Where(e => e.Id == d.AuditEventId).Select(e => e.Action).First() }).ToListAsync(token));

    private static async Task<IResult> Write(HttpContext http, Guid? id, string operation, CancellationToken token)
    {
        var services = http.RequestServices;
        var db = services.GetRequiredService<PlatformDbContext>();
        var store = services.GetRequiredService<WebhookStore>();
        var audit = services.GetRequiredService<IAuditService>();
        var actor = http.GetRequiredResolvedRequestContext().UserId;
        var change = operation is "create" or "update" ? await http.Request.ReadFromJsonAsync<Change>(token) : null;
        var seen = change?.UpdatedAt ?? (operation is "rotate" or "delete" ? (await http.Request.ReadFromJsonAsync<Version>(token))?.UpdatedAt : null);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Only a deletion may block the audit writer. Other changes leave its KEY SHARE lock free.
        var hook = id == null ? new Webhook { CreatedAt = DateTimeOffset.UtcNow } : (await (operation == "delete"
            ? db.Webhooks.FromSql($"SELECT * FROM webhooks WHERE id = {id} FOR UPDATE")
            : db.Webhooks.FromSql($"SELECT * FROM webhooks WHERE id = {id} FOR NO KEY UPDATE")).ToListAsync(token)).SingleOrDefault();
        if (hook == null) return Error(404, "This receiver no longer exists. Reload the page.");
        if (id != null && seen != hook.UpdatedAt)
            return Error(409, "This receiver has changed. Reload the page before changing it again.");
        // PostgreSQL stores microseconds. The answer must equal the stored value.
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        string? secret = null;
        if ((id == null || operation == "rotate" || change?.Address != null) && !store.Ready)
            return Error(409, "Secret storage is not configured. Set CLIENT_SECRETS_ENCRYPTION_KEY on the server first.");
        if (operation is "create" or "update")
        {
            if (string.IsNullOrWhiteSpace(change?.Name) || change.Name.Length > 100 || change.Name.Any(char.IsControl) ||
                change.Areas is not { Length: > 0 and <= 5 } || change.Areas.Any(a => !WebhookEvents.Areas.Contains(a)))
                return Error(400, "Enter a name of up to 100 characters and select at least one valid area.");
            if (change.CustomerId != null && !await db.Customers.AnyAsync(c => c.Id == change.CustomerId, token))
                return Error(400, "Choose an existing customer.");
            if (id == null || change.Address != null)
            {
                if (WebhookSender.Address(change.Address) is not { } address)
                    return Error(400, "Enter an HTTPS address without credentials or a fragment. Localhost is not allowed.");
                store.SetAddress(hook, address);
            }
            if (id == null) db.Add(hook);
            if (id == null || !change.Enabled || !hook.Enabled || hook.ExpiresAt <= now || change.ExpiresAt <= now ||
                change.CustomerId != hook.CustomerId || change.Address != null || hook.Areas.Except(change.Areas).Any())
            {
                hook.Revision++;
                await WebhookEvents.Drop(db.WebhookDeliveries.Where(d => d.WebhookId == hook.Id), token);
            }
            hook.Name = change.Name.Trim();
            hook.CustomerId = change.CustomerId;
            hook.Areas = change.Areas.Distinct().ToArray();
            hook.Enabled = id != null && change.Enabled;
            hook.ExpiresAt = change.ExpiresAt?.ToUniversalTime();
        }
        if (operation is "create" or "rotate") secret = store.Rotate(hook);
        if (operation == "delete") db.Remove(hook);
        hook.UpdatedAt = now;
        await audit.WriteAsync(null, actor, "webhook.changed", "webhook", hook.Id, "success",
            new { operation, hook.Enabled, hook.CustomerId, hook.Areas, hook.ExpiresAt }, token);
        await tx.CommitAsync(token);
        return secret != null ? Results.Ok(new { hook.Id, secret, hook.UpdatedAt }) : Results.Ok(new { hook.Id, error = (string?)null });
    }

    // Holds no lock while the receiver answers.
    private static async Task<IResult> Test(HttpContext http, Guid id, PlatformDbContext db, WebhookSender sender,
        IAuditService audit, CancellationToken token)
    {
        var hook = await db.Webhooks.AsNoTracking().SingleOrDefaultAsync(h => h.Id == id, token);
        if (hook == null) return Error(404, "This receiver no longer exists. Reload the page.");
        if (hook.ExpiresAt <= DateTimeOffset.UtcNow || hook.CustomerId != null &&
            !await db.Customers.AnyAsync(c => c.Id == hook.CustomerId && c.Status == "active", token))
            return Error(409, "Check the receiver expiry and customer status before testing.");
        var test = await sender.Send(hook, Guid.NewGuid(), null, null, token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Holds off a rotation until the answer is recorded. An answer for a replaced secret says nothing about the new one.
        var current = (await db.Webhooks.FromSql($"SELECT * FROM webhooks WHERE id = {id} FOR NO KEY UPDATE")
            .AsNoTracking().ToListAsync(token)).SingleOrDefault();
        var off = false;
        if (test.Gone)
        {
            // Settings saved during the test are newer than its answer.
            var now = DateTimeOffset.UtcNow;
            off = await db.Webhooks.Where(h => h.Id == id && h.Enabled && h.UpdatedAt == hook.UpdatedAt)
                .ExecuteUpdateAsync(s => s.SetProperty(h => h.Enabled, false).SetProperty(h => h.UpdatedAt, now), token) != 0;
            if (off) await WebhookEvents.Drop(db.WebhookDeliveries.Where(d => d.WebhookId == id), token);
        }
        await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "webhook.test", "webhook", id,
            test.Error == null ? "success" : "failure",
            new { turnedOff = off, revision = hook.Revision, secretReplaced = current?.SecretEncrypted != hook.SecretEncrypted }, token);
        await tx.CommitAsync(token);
        return Results.Ok(new { id, error = test.Error });
    }
}

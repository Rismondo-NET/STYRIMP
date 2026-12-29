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
        foreach (var operation in new[] { "update", "rotate", "test", "delete" })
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
            failingSince = db.WebhookDeliveries.Where(d => d.WebhookId == h.Id && d.LastError != null &&
                (d.NextAttemptAt != null || !db.WebhookDeliveries.Any(s => s.WebhookId == h.Id && s.DeliveredAt > d.FailedAt)))
                .Min(d => (DateTimeOffset?)d.CreatedAt)
        }).ToListAsync(token);
        var customers = await db.Customers.OrderBy(c => c.Name).Select(c => new { c.Id, c.Name }).ToListAsync(token);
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
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var hook = id == null ? new Webhook { CreatedAt = DateTimeOffset.UtcNow } :
            (await db.Webhooks.FromSql($"SELECT * FROM webhooks WHERE id = {id} FOR UPDATE").ToListAsync(token)).SingleOrDefault();
        if (hook == null) return Error(404, "This receiver no longer exists. Reload the page.");
        var now = DateTimeOffset.UtcNow;
        string? secret = null;
        WebhookResult? test = null;
        if (operation is "create" or "update")
        {
            if (string.IsNullOrWhiteSpace(change?.Name) || change.Name.Length > 100 || change.Name.Any(char.IsControl) ||
                change.Areas is not { Length: > 0 and <= 5 } || change.Areas.Any(a => !WebhookEvents.Areas.Contains(a)))
                return Error(400, "Enter a name of up to 100 characters and select at least one valid area.");
            if (id != null && change.UpdatedAt != null && change.UpdatedAt != hook.UpdatedAt)
                return Error(409, "This receiver has changed. Reload the page before editing it again.");
            if (change.CustomerId != null && !await db.Customers.AnyAsync(c => c.Id == change.CustomerId, token))
                return Error(400, "Choose an existing customer.");
            if (id == null || change.Address != null)
            {
                if (WebhookSender.Address(change.Address) is not { } address)
                    return Error(400, "Enter an HTTPS address without credentials or a fragment. Localhost is not allowed.");
                store.SetAddress(hook, address);
            }
            if (id == null) db.Add(hook);
            else if (!change.Enabled || hook.ExpiresAt <= now || change.ExpiresAt <= now ||
                     change.CustomerId != hook.CustomerId || change.Address != null)
                await WebhookEvents.Drop(db.WebhookDeliveries.Where(d => d.WebhookId == hook.Id), token);
            else if (hook.Areas.Except(change.Areas).Any())
            {
                var waiting = await (from d in db.WebhookDeliveries join e in db.AuditEvents on d.AuditEventId equals e.Id
                    where d.WebhookId == hook.Id && d.NextAttemptAt != null select new { d, e }).ToListAsync(token);
                foreach (var pair in waiting)
                    if (await WebhookEvents.Describe(db, pair.e, token) is not { } action || !change.Areas.Contains(action.Area))
                        db.Remove(pair.d);
            }
            hook.Name = change.Name.Trim();
            hook.CustomerId = change.CustomerId;
            hook.Areas = change.Areas.Distinct().ToArray();
            hook.Enabled = id != null && change.Enabled;
            hook.ExpiresAt = change.ExpiresAt?.ToUniversalTime();
        }
        if (operation is "create" or "rotate") secret = store.Rotate(hook);
        if (operation == "delete") db.Remove(hook);
        if (operation == "test")
        {
            if (hook.ExpiresAt <= now || hook.CustomerId != null &&
                !await db.Customers.AnyAsync(c => c.Id == hook.CustomerId && c.Status == "active", token))
                return Error(409, "Check the receiver expiry and customer status before testing.");
            test = await services.GetRequiredService<WebhookSender>().Send(hook, Guid.NewGuid(), null, null, token);
            if (test.Gone)
            {
                hook.Enabled = false;
                await WebhookEvents.Drop(db.WebhookDeliveries.Where(d => d.WebhookId == hook.Id), token);
            }
        }
        if (test == null || test.Gone) hook.UpdatedAt = now;
        await audit.WriteAsync(null, actor, test == null ? "webhook.changed" : "webhook.test", "webhook", hook.Id,
            test?.Error == null ? "success" : "failure", new { operation, hook.Enabled, hook.CustomerId, hook.Areas, hook.ExpiresAt }, token);
        await tx.CommitAsync(token);
        return secret != null ? Results.Ok(new { hook.Id, secret }) : Results.Ok(new { hook.Id, error = test?.Error });
    }
}

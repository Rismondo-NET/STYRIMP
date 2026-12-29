using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Core.Services;

public class AuditService(PlatformDbContext dbContext) : IAuditService
{
    public async Task WriteAsync(
        Guid? customerId,
        Guid? userId,
        string action,
        string targetType,
        Guid? targetId,
        string result,
        object detail,
        CancellationToken cancellationToken = default)
    {
        var auditEvent = new AuditEvent
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            UserId = userId,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Result = result,
            Detail = JsonSerializer.Serialize(detail),
            CreatedAt = DateTimeOffset.UtcNow
        };

        dbContext.AuditEvents.Add(auditEvent);
        if (!ActivityActions.All.TryGetValue(action, out var description) ||
            description.Audience == ActivityAudience.Administrator || !WebhookEvents.Areas.Contains(description.Area))
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        await using var transaction = dbContext.Database.CurrentTransaction == null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        await dbContext.SaveChangesAsync(cancellationToken);
        if (action == "customer.suspended")
        {
            await WebhookEvents.Drop(dbContext.WebhookDeliveries.Where(d =>
                dbContext.AuditEvents.Any(e => e.Id == d.AuditEventId && e.CustomerId == customerId)), cancellationToken);
        }
        else if (customerId == null || await dbContext.Customers.AnyAsync(c =>
            c.Id == customerId && c.Status == "active", cancellationToken))
        {
            // Configuration writes lock FOR UPDATE before cancelling pending work.
            // KEY SHARE permits concurrent sends and prevents a late insert after cancellation.
            var now = auditEvent.CreatedAt;
            var hooks = await dbContext.Webhooks.FromSql($"""
                SELECT * FROM webhooks WHERE enabled AND (expires_at IS NULL OR expires_at > {now})
                AND (customer_id IS NULL OR customer_id = {customerId}) ORDER BY id FOR KEY SHARE
                """).AsNoTracking().ToListAsync(cancellationToken);
            if (hooks.Count > 0 && await WebhookEvents.Describe(dbContext, auditEvent, cancellationToken) is { } message)
            {
                foreach (var hook in hooks.Where(h => h.Areas.Contains(message.Area)))
                    dbContext.WebhookDeliveries.Add(new WebhookDelivery
                    {
                        WebhookId = hook.Id, AuditEventId = auditEvent.Id, CreatedAt = now, NextAttemptAt = now
                    });
                await dbContext.SaveChangesAsync(cancellationToken);
            }
        }
        if (transaction != null) await transaction.CommitAsync(cancellationToken);
    }
}

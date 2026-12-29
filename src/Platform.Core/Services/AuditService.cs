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
        var suspensions = customerId == null ? 0 : await WebhookEvents.Suspensions(dbContext, customerId.Value, cancellationToken);
        if (suspensions != null && await WebhookEvents.Describe(dbContext, auditEvent, cancellationToken) is { } message)
        {
            // KEY SHARE only waits while a receiver is being deleted. An event recorded next to a suspension
            // or a settings change keeps the counts it saw, so the worker recognises and drops it.
            var now = auditEvent.CreatedAt;
            var hooks = await dbContext.Webhooks.FromSql($"""
                SELECT * FROM webhooks WHERE enabled AND (expires_at IS NULL OR expires_at > {now})
                AND (customer_id IS NULL OR customer_id = {customerId}) AND {message.Area} = ANY(areas) ORDER BY id FOR KEY SHARE
                """).AsNoTracking().ToListAsync(cancellationToken);
            if (hooks.Count > 0)
            {
                foreach (var hook in hooks)
                    dbContext.WebhookDeliveries.Add(new WebhookDelivery
                    {
                        WebhookId = hook.Id, AuditEventId = auditEvent.Id, CreatedAt = now, NextAttemptAt = now,
                        Revision = hook.Revision, Suspensions = suspensions.Value
                    });
                await dbContext.SaveChangesAsync(cancellationToken);
            }
        }
        if (transaction != null) await transaction.CommitAsync(cancellationToken);
    }
}

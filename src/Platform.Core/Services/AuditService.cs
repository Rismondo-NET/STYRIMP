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
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

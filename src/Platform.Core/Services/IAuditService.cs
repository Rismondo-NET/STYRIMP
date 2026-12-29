namespace Platform.Core.Services;

public interface IAuditService
{
    /// <summary>
    /// Adds the event and saves it in one transaction with every change still pending in the request's database context.
    /// Leave the audited change unsaved when you call this, so neither can be stored without the other.
    /// </summary>
    Task WriteAsync(
        Guid? customerId,
        Guid? userId,
        string action,
        string targetType,
        Guid? targetId,
        string result,
        object detail,
        CancellationToken cancellationToken = default);
}

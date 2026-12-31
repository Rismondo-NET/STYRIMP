namespace Platform.Core.Modules.M365;

public enum M365ExecutionState { Sending, Succeeded, Failed, Unknown }

/// <summary>Safe to show to the caller. The provider receipt and the checked facts stay in the journal.</summary>
public sealed record M365ChangeResult(Guid OperationKey, M365ExecutionState State, string Code, string Message,
    TimeSpan? RetryAfter = null);

/// <summary>The request and checked facts are saved before sending so recovery needs no new target supplied by a caller.</summary>
public sealed record M365Execution(Guid RequestId, M365PreviewRequest Request, M365PreviewSnapshot? Check,
    DateTimeOffset? SentAt, M365ChangeResult Result, Guid? ProviderRequestId = null);

public interface IM365ChangeJournal
{
    /// <summary>
    /// Exclusively claim this request and operation key until disposal or process exit, including during reconciliation.
    /// Serialize contenders before reading either record. A process exit releases the claim but keeps every saved record.
    /// </summary>
    Task<IM365ChangeClaim> ClaimAsync(Guid requestId, Guid operationKey, CancellationToken cancellationToken);
}

public interface IM365ChangeClaim : IAsyncDisposable
{
    /// <summary>The execution for the globally unique key, even if bound to another request.</summary>
    M365Execution? ByKey { get; }

    /// <summary>Any sending, unknown or already successful execution of the claimed request.</summary>
    M365Execution? Blocking { get; }

    /// <summary>
    /// Commit before returning. Never replace another execution or reopen a terminal result.
    /// Recording a result after sending must work independently of caller cancellation.
    /// </summary>
    Task SaveAsync(M365Execution execution);
}

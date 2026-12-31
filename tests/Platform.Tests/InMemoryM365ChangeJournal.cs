using System.Collections.Concurrent;
using Platform.Core.Modules.M365;

namespace Platform.Tests;

internal sealed class InMemoryM365ChangeJournal : IM365ChangeJournal
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> requests = new(), keys = new();
    private readonly ConcurrentDictionary<Guid, M365Execution> saved = new();
    public Action<M365Execution>? BeforeSave { get; set; }
    public Action<M365Execution>? AfterSave { get; set; }
    public M365Execution this[Guid key] => saved[key];

    public async Task<IM365ChangeClaim> ClaimAsync(Guid requestId, Guid operationKey, CancellationToken cancellationToken)
    {
        var request = requests.GetOrAdd(requestId, _ => new(1, 1));
        var key = keys.GetOrAdd(operationKey, _ => new(1, 1));
        await request.WaitAsync(cancellationToken);
        try
        {
            await key.WaitAsync(cancellationToken);
        }
        catch
        {
            request.Release();
            throw;
        }
        return new Claim(this, requestId, operationKey, request, key);
    }

    private sealed class Claim(InMemoryM365ChangeJournal journal, Guid requestId, Guid operationKey,
        SemaphoreSlim request, SemaphoreSlim key) : IM365ChangeClaim
    {
        public M365Execution? ByKey => journal.saved.GetValueOrDefault(operationKey);
        public M365Execution? Blocking => journal.saved.Values.SingleOrDefault(e =>
            e.RequestId == requestId && e.Result.State != M365ExecutionState.Failed);

        public Task SaveAsync(M365Execution execution)
        {
            if (execution.RequestId != requestId || execution.Result.OperationKey != operationKey ||
                (Blocking is { } other && other.Result.OperationKey != operationKey) ||
                (ByKey is { } previous && (previous.RequestId != requestId ||
                    previous.Result.State is M365ExecutionState.Failed or M365ExecutionState.Succeeded)))
                throw new InvalidOperationException("The claim does not allow this transition.");
            journal.BeforeSave?.Invoke(execution);
            journal.saved[operationKey] = execution;
            journal.AfterSave?.Invoke(execution);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            key.Release();
            request.Release();
            return ValueTask.CompletedTask;
        }
    }
}

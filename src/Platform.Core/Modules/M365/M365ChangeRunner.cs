using Platform.Core.Modules.Customers;

namespace Platform.Core.Modules.M365;

/// <summary>One deliberate run of an approved request. Only the holder of a fresh claim can cross the send boundary.</summary>
public sealed class M365ChangeRunner(IM365ChangeJournal journal, TimeProvider? clock = null)
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<M365ChangeResult> RunAsync(Guid requestId, Guid operationKey, IM365Change change,
        M365PreviewRequest request, M365PreviewSnapshot approved, CancellationToken cancellationToken)
    {
        if (requestId == Guid.Empty || operationKey == Guid.Empty || change.Kind != request.Kind)
            return Invalid(operationKey);

        await using var claim = await journal.ClaimAsync(requestId, operationKey, cancellationToken);
        if (claim.ByKey is { } existing)
            return Matches(existing, requestId, request) ? existing.Result : Invalid(operationKey);
        if (claim.Blocking is { } blocking)
            return Matches(blocking, requestId, request) ? blocking.Result : Invalid(operationKey);

        M365PreviewSnapshot? check = null;
        M365ChangeResult? refusal;
        try
        {
            check = await change.CheckAsync(request, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var comparison = M365PreviewSnapshot.Compare(approved, check, Now);
            refusal = comparison.FirstIsStale
                ? Failed(operationKey, "preview_stale", "The approved preview has expired. Review a new preview.")
                : !comparison.SafeToRun || !Matches(check, request)
                    ? Failed(operationKey, "preview_changed", "The change no longer matches an approved preview. Review a new preview.")
                    : null;
        }
        catch (Exception)
        {
            refusal = Failed(operationKey, "check_failed", "STYRIMP could not check the change. Review a new preview.");
        }

        if (refusal is not null)
        {
            await claim.SaveAsync(new(requestId, request, check, null, refusal));
            return refusal;
        }

        var sending = new M365ChangeResult(operationKey, M365ExecutionState.Sending, "sending",
            "The change has started. Check the result before trying again.");
        var execution = new M365Execution(requestId, request, check, Now, sending);
        try
        {
            await claim.SaveAsync(execution);
            cancellationToken.ThrowIfCancellationRequested();
            M365Written written;
            try
            {
                written = await change.SendAsync(request, check!, cancellationToken);
            }
            catch (M365WriteException e) when (!cancellationToken.IsCancellationRequested)
            {
                return await RecordAsync(claim, execution, WriteFailure(operationKey, e));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!SameTenant(written.TenantId, check!.TenantId))
                return await RecordAsync(claim, execution, Unknown(operationKey));

            // Only a typed identifier can enter the journal. Never copy arbitrary response text.
            if (Guid.TryParse(written.RequestId, out var receipt) && receipt != Guid.Empty)
                execution = execution with { ProviderRequestId = receipt };
            return await ReadResultAsync(claim, execution, change, cancellationToken, justConfirmed: true);
        }
        catch (Exception)
        {
            // Even the commit of the sending marker may have lost its acknowledgement.
            return await RecordAsync(claim, execution, Unknown(operationKey));
        }
    }

    /// <summary>Read the saved target only. A crashed sender and a sender that lost its answer use the same path.</summary>
    public async Task<M365ChangeResult> ReconcileAsync(Guid requestId, Guid operationKey, Guid customerId,
        string tenantId, IM365Change change, CancellationToken cancellationToken)
    {
        await using var claim = await journal.ClaimAsync(requestId, operationKey, cancellationToken);
        if (claim.ByKey is not { } saved || saved.RequestId != requestId || saved.Request.CustomerId != customerId ||
            !SameTenant(saved.Request.TenantId, tenantId) || saved.Request.Kind != change.Kind)
            return Invalid(operationKey);
        if (saved.Result.State is M365ExecutionState.Succeeded or M365ExecutionState.Failed)
            return saved.Result;
        if (saved.SentAt is null || saved.Check is not { Allowed: true, IsIntact: true } check || !Matches(check, saved.Request))
            return Unknown(operationKey);

        return await ReadResultAsync(claim, saved, change, cancellationToken);
    }

    private static async Task<M365ChangeResult> ReadResultAsync(IM365ChangeClaim claim, M365Execution execution,
        IM365Change change, CancellationToken cancellationToken, bool justConfirmed = false)
    {
        var key = execution.Result.OperationKey;
        M365ChangeResult result;
        try
        {
            var read = await change.ReadBackAsync(execution.Request, execution.Check!, execution.SentAt!.Value, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            result = read switch
            {
                M365ReadBack.Done => new(key, M365ExecutionState.Succeeded, "succeeded", "The change is in place."),
                // An immediate negative read contradicts the acknowledgement. Require a separate reconciliation.
                M365ReadBack.NotDone when !justConfirmed => Failed(key, "not_done", "The change is not in place. Review the request."),
                _ => Unknown(key)
            };
        }
        catch (Exception)
        {
            result = Unknown(key);
        }
        return await RecordAsync(claim, execution, result);
    }

    private static async Task<M365ChangeResult> RecordAsync(IM365ChangeClaim claim, M365Execution execution, M365ChangeResult result)
    {
        try
        {
            await claim.SaveAsync(execution with { Result = result });
            return result;
        }
        catch (Exception)
        {
            // The durable sending marker still fences off another write if the result could not be saved.
            return Unknown(result.OperationKey);
        }
    }

    private static bool Matches(M365Execution saved, Guid requestId, M365PreviewRequest request) =>
        saved.RequestId == requestId && saved.Request.CustomerId == request.CustomerId &&
        SameTenant(saved.Request.TenantId, request.TenantId) && saved.Request.Kind == request.Kind &&
        saved.Request.SkuId == request.SkuId && saved.Request.AssignmentToUndo == request.AssignmentToUndo &&
        string.Equals(saved.Request.TargetAddress, request.TargetAddress, StringComparison.OrdinalIgnoreCase);

    internal static bool Matches(M365PreviewSnapshot check, M365PreviewRequest request) =>
        check.CustomerId == request.CustomerId && request.CustomerId != Guid.Empty && SameTenant(check.TenantId, request.TenantId) &&
        check.Kind == request.Kind && string.Equals(check.TargetAddress, request.TargetAddress, StringComparison.OrdinalIgnoreCase);

    internal static bool SameTenant(string first, string second) =>
        Guid.TryParse(first, out var a) && a != Guid.Empty && Guid.TryParse(second, out var b) && a == b;

    private static M365ChangeResult WriteFailure(Guid key, M365WriteException e) => e.Fault switch
    {
        M365WriteFault.Throttled => new(key, M365ExecutionState.Failed, "provider_throttled",
            $"Microsoft asked us to wait. Try again {RetryAdvice.Describe(RetryAdvice.Bound(e.RetryAfter))}.", RetryAdvice.Bound(e.RetryAfter)),
        M365WriteFault.Forbidden => Failed(key, "provider_forbidden", "Microsoft refused the change. Ask a Partner Center administrator to check your GDAP role."),
        M365WriteFault.ConsentMissing => Failed(key, "consent_missing", "This customer has not approved the STYRIMP Microsoft 365 app yet."),
        M365WriteFault.NoFreeSeat => Failed(key, "no_free_seat", "No free seat of this license. STYRIMP never buys licenses."),
        M365WriteFault.Rejected => Failed(key, "rejected", "Microsoft refused the change. Review the request in Microsoft 365."),
        _ => Unknown(key)
    };

    private static M365ChangeResult Unknown(Guid key) => new(key, M365ExecutionState.Unknown, "unconfirmed",
        "Microsoft did not confirm the result. Choose Check result before trying again.");

    private static M365ChangeResult Invalid(Guid key) =>
        Failed(key, "request_mismatch", "The operation does not match this request. Check the customer and request.");

    private static M365ChangeResult Failed(Guid key, string code, string message) =>
        new(key, M365ExecutionState.Failed, code, message);
}

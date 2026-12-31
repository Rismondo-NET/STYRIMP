namespace Platform.Core.Modules.M365;

/// <summary>
/// A current user/SKU pair alone cannot prove continuity after removal and reassignment.
/// Only positive evidence linking the current direct assignment to the confirmed write is sufficient.
/// </summary>
public interface IM365AssignmentHistory
{
    bool IsCurrentDirectAssignment(string tenantId, Guid userId, Guid skuId, Guid providerRequestId);
}

/// <summary>A proposal for separate approval. The inverse preview pins the original user object as well as the SKU.</summary>
public sealed record M365LicenseUndo(Guid UndoOf, Guid OriginalOperationKey, M365PreviewRequest Request, M365PreviewSnapshot Preview);

public sealed class AssignLicenseChange(IM365Provider provider, IM365Writer writer, TimeProvider? clock = null,
    IM365AssignmentHistory? history = null) : LicenseChange(provider, writer, clock, history)
{
    public override string Kind => "assign_license";

    public async Task<M365LicenseUndo?> ProposeUndoAsync(M365Execution execution, CancellationToken cancellationToken)
    {
        if (execution.Result.State != M365ExecutionState.Succeeded || execution.SentAt is null ||
            execution.ProviderRequestId is not { } receipt || receipt == Guid.Empty ||
            execution.Check is not { } check || !TryTarget(execution.Request, check, out var user, out _) ||
            check.Facts.GetValueOrDefault("direct_assignment") != "no")
            return null;

        var inverse = execution.Request with { Kind = "remove_license", AssignmentToUndo = new(user, receipt) };
        var preview = await Preview.PreviewAsync(inverse, cancellationToken);
        if (!preview.Allowed) return null;

        return new(execution.RequestId, execution.Result.OperationKey, inverse, preview);
    }
}

public sealed class RemoveLicenseChange(IM365Provider provider, IM365Writer writer, TimeProvider? clock = null,
    IM365AssignmentHistory? history = null) : LicenseChange(provider, writer, clock, history)
{
    public override string Kind => "remove_license";
}

public abstract class LicenseChange(IM365Provider provider, IM365Writer writer, TimeProvider? clock,
    IM365AssignmentHistory? history) : IM365Change
{
    public abstract string Kind { get; }
    protected M365PreviewService Preview { get; } = new(provider, clock) { AssignmentHistory = history };

    public Task<M365PreviewSnapshot> CheckAsync(M365PreviewRequest request, CancellationToken cancellationToken) =>
        request.Kind == Kind ? Preview.PreviewAsync(request, cancellationToken) : throw new ArgumentException("Unexpected license change.");

    public Task<M365Written> SendAsync(M365PreviewRequest request, M365PreviewSnapshot check, CancellationToken cancellationToken)
    {
        if (!TryTarget(request, check, out var user, out var sku))
            throw new M365WriteException(M365WriteFault.Rejected);

        if (request.AssignmentToUndo is { } source &&
            (Kind != "remove_license" || source.UserId != user ||
             Preview.AssignmentHistory?.IsCurrentDirectAssignment(check.TenantId, user, sku, source.ProviderRequestId) != true))
            throw new M365WriteException(M365WriteFault.Rejected);

        return Kind switch
        {
            "assign_license" => writer.AssignLicenseAsync(check.TenantId, user, sku, cancellationToken),
            "remove_license" => writer.RemoveLicenseAsync(check.TenantId, user, sku, cancellationToken),
            _ => throw new M365WriteException(M365WriteFault.Rejected)
        };
    }

    public async Task<M365ReadBack> ReadBackAsync(M365PreviewRequest request, M365PreviewSnapshot check,
        DateTimeOffset sentAt, CancellationToken cancellationToken)
    {
        if (!TryTarget(request, check, out var user, out var sku)) return M365ReadBack.Unknown;
        // Never resolve the address again. It might now belong to another object.
        var answer = await provider.GetLicenseAssignmentsAsync(check.TenantId, user, cancellationToken);
        if (answer?.Value is not { } assignments || !M365ChangeRunner.SameTenant(answer.TenantId, check.TenantId) ||
            assignments.Any(a => a.SkuId == Guid.Empty || a.AssignedByGroup == Guid.Empty))
            return M365ReadBack.Unknown;

        var direct = assignments.Where(a => a.SkuId == sku && a.Direct).ToArray();
        if (direct.Length > 1) return M365ReadBack.Unknown;
        if (Kind == "remove_license")
            return direct.Length == 0 ? M365ReadBack.Done : M365ReadBack.NotDone;
        if (direct.Length == 0) return M365ReadBack.NotDone;
        return direct[0] switch
        {
            { State: "Active", Error: null or "" or "None" } => M365ReadBack.Done,
            { State: "Error" } => M365ReadBack.NotDone,
            _ => M365ReadBack.Unknown
        };
    }

    protected bool TryTarget(M365PreviewRequest request, M365PreviewSnapshot check, out Guid user, out Guid sku)
    {
        user = sku = Guid.Empty;
        return request.Kind == Kind && check.Allowed && check.IsIntact && M365ChangeRunner.Matches(check, request) &&
            check.Facts.GetValueOrDefault("assignment_receipt") == request.AssignmentToUndo?.ProviderRequestId.ToString("D") &&
            Guid.TryParse(check.Facts.GetValueOrDefault("user_id"), out user) && user != Guid.Empty &&
            Guid.TryParse(check.Facts.GetValueOrDefault("sku_id"), out sku) && sku != Guid.Empty && sku == request.SkuId;
    }
}

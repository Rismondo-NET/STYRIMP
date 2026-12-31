namespace Platform.Core.Modules.M365;

/// <summary>Bind the check, final read before sending and subsequent readback to one customer, tenant and target.</summary>
public abstract class M365UserChange : IM365Change
{
    private readonly IM365Provider provider;
    private readonly M365PreviewService preview;
    private readonly TimeProvider clock;

    private protected M365UserChange(string kind, IM365Provider provider, TimeProvider? clock)
    {
        Kind = kind;
        this.provider = provider;
        this.clock = clock ?? TimeProvider.System;
        preview = new(provider, this.clock);
    }

    public string Kind { get; }

    public Task<M365PreviewSnapshot> CheckAsync(M365PreviewRequest request, CancellationToken cancellationToken) =>
        preview.EvaluateAsync(request, Kind, cancellationToken);

    private bool Matches(M365PreviewRequest request, M365PreviewSnapshot check) =>
        request.Kind == Kind && check.Kind == Kind && request.CustomerId == check.CustomerId &&
        Guid.TryParse(request.TenantId, out var tenant) && tenant != Guid.Empty && tenant.ToString("D") == check.TenantId &&
        string.Equals(request.TargetAddress, check.TargetAddress, StringComparison.OrdinalIgnoreCase) &&
        check.Allowed && check.Refusals.Count == 0 && check.IsIntact;

    public async Task<M365Written> SendAsync(M365PreviewRequest request, M365PreviewSnapshot check, CancellationToken cancellationToken)
    {
        if (!Matches(request, check)) throw new M365WriteException(M365WriteFault.Rejected);
        var fresh = await CheckAsync(request, cancellationToken);
        if (!M365PreviewSnapshot.Compare(check, fresh, clock.GetUtcNow()).SafeToRun)
            throw new M365WriteException(M365WriteFault.Rejected);

        cancellationToken.ThrowIfCancellationRequested();
        return await SendCheckedAsync(fresh, cancellationToken);
    }

    private protected abstract Task<M365Written> SendCheckedAsync(M365PreviewSnapshot fresh, CancellationToken cancellationToken);

    public async Task<M365ReadBack> ReadBackAsync(M365PreviewRequest request, M365PreviewSnapshot check,
        DateTimeOffset sentAt, CancellationToken cancellationToken)
    {
        if (!Matches(request, check) || sentAt < check.ReadAt || sentAt - check.ReadAt > M365PreviewSnapshot.MaxAge ||
            sentAt > clock.GetUtcNow()) return M365ReadBack.Unknown;

        var tenant = check.TenantId;
        try
        {
            var found = await provider.FindUserAsync(tenant, check.TargetAddress, cancellationToken);
            if (found?.Value is not { } id || id == Guid.Empty || !SameTenant(tenant, found.TenantId))
                return M365ReadBack.Unknown;
            if (Kind != "create_user" && check.Facts.GetValueOrDefault("user_id") != id.ToString("D"))
                return M365ReadBack.Unknown;

            var details = await provider.GetUserStateAsync(tenant, id, cancellationToken);
            if (details?.Value is not { } state || !SameTenant(tenant, details.TenantId))
                return M365ReadBack.Unknown;
            return Inspect(request, check, state, sentAt, clock.GetUtcNow());
        }
        catch (M365ProviderException)
        {
            return M365ReadBack.Unknown;
        }
    }

    private protected static bool SameTenant(string tenant, string? answer) =>
        Guid.TryParse(answer, out var from) && from.ToString("D") == tenant;

    private protected abstract M365ReadBack Inspect(M365PreviewRequest request, M365PreviewSnapshot check,
        M365UserState state, DateTimeOffset sentAt, DateTimeOffset now);
}

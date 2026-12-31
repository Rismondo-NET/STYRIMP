using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.Core.Modules.M365;

public sealed record M365SeatRow(Guid SkuId, string Name, M365SkuStatus Status, int? Enabled, int? Assigned,
    int? NotAssigned, int? Warning, int? Suspended, int? LockedOut, bool? IsTrial,
    IReadOnlyList<string>? SubscriptionIds, DateTimeOffset ReadAt)
{
    public string? UnknownReason => NotAssigned.HasValue ? null :
        Status != M365SkuStatus.Enabled ? "The license is not confirmed as active." :
        Assigned > Enabled ? "More seats are assigned than enabled." :
        "Microsoft did not give both seat counts.";
}

public sealed record M365ExcludedSku(Guid SkuId, string Name, M365SkuTarget AppliesTo);

/// <summary>
/// A null list means the reading is unknown. A complete reading can be empty.
/// Purchased seats belong to Partner Center products. Even matching names or subscription IDs do not prove a mapping.
/// </summary>
public sealed record SeatOverview(DateTimeOffset? ReadAt, IReadOnlyList<M365SeatRow>? Seats,
    IReadOnlyList<M365ExcludedSku>? Excluded, SeatObservation? Purchased, M365Refusal? Failure);

public sealed class SeatOverviewService(IM365Provider provider, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    /// <summary>Supply the customer's latest Partner Center observation, if available. Read the tenant afresh on every call.</summary>
    public async Task<SeatOverview> ReadAsync(AuthenticatedUserContext actor, Customer customer,
        M365Read<SeatObservation>? partnerCenter, CancellationToken cancellationToken)
    {
        static SeatOverview Refuse(M365Refusal reason) => new(null, null, null, null, reason);
        var refusal = M365ReadAccess.Check(actor, customer, out var tenant);
        if (refusal != null) return Refuse(refusal);

        cancellationToken.ThrowIfCancellationRequested();
        var readAt = time.GetUtcNow();
        SeatObservation? purchased = null;
        if (partnerCenter != null)
        {
            if (!M365ReadAccess.Matches(partnerCenter.TenantId, tenant)) return Refuse(M365ReadAccess.Mismatch);
            var observation = partnerCenter.Value;
            if (observation?.Rows is null || observation.Rows.Any(row => row is null))
                return Refuse(M365ReadAccess.Incomplete);
            if (observation.CustomerId != customer.Id || observation.Rows.Any(row => row.CustomerId != customer.Id))
                return Refuse(M365ReadAccess.Mismatch);
            if (observation.Complete && RenewalWorkflow.Fresh(observation.ReadAt, readAt))
            {
                try { observation.Validate(customer.Id); }
                catch (ArgumentException) { return Refuse(M365ReadAccess.Incomplete); }
                purchased = observation with
                {
                    Rows = observation.Rows.Where(row => row.Counts)
                        .Select(row => row with { Quantity = M365Seats.NonNegative(row.Quantity) }).ToArray()
                };
            }
        }

        SeatOverview Unknown(M365Refusal reason) => new(readAt, null, null, purchased, reason);
        M365Read<IReadOnlyList<M365Sku>?> answer;
        try
        {
            answer = await provider.GetSkusAsync(tenant.ToString("D"), cancellationToken);
        }
        catch (M365ProviderException error) { return Unknown(M365ReadAccess.Failure(error)); }
        cancellationToken.ThrowIfCancellationRequested();
        if (answer is null) return Unknown(M365ReadAccess.Incomplete);
        if (!M365ReadAccess.Matches(answer.TenantId, tenant)) return Refuse(M365ReadAccess.Mismatch);
        var age = time.GetUtcNow() - readAt;
        if (age < TimeSpan.Zero || age > M365PreviewSnapshot.MaxAge)
            return Unknown(new("stale", "The seat reading is out of date. Read the licenses again."));
        if (answer.Value is null) return Unknown(M365ReadAccess.Incomplete);

        var seats = new List<M365SeatRow>();
        var excluded = new List<M365ExcludedSku>();
        var seen = new HashSet<Guid>();
        foreach (var sku in answer.Value)
        {
            if (sku is null || sku.SkuId == Guid.Empty || !seen.Add(sku.SkuId))
                return Unknown(M365ReadAccess.Incomplete);
            if (sku.AppliesTo != M365SkuTarget.User)
            {
                excluded.Add(new(sku.SkuId, sku.Label, sku.AppliesTo));
                continue;
            }

            var counts = M365Seats.Count(sku);
            seats.Add(new(sku.SkuId, sku.Label, sku.Status, counts.Enabled, counts.Assigned,
                sku.Status == M365SkuStatus.Enabled ? counts.NotAssigned : null,
                M365Seats.NonNegative(sku.Warning), M365Seats.NonNegative(sku.Suspended),
                M365Seats.NonNegative(sku.LockedOut), sku.IsTrial, sku.SubscriptionIds?.ToArray(), readAt));
        }
        return new(readAt, seats, excluded, purchased, null);
    }
}

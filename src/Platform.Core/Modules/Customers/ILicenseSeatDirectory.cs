namespace Platform.Core.Modules.Customers;

public enum SeatWriteStatus { Uncertain, Applied, Partial, Throttled }
public sealed record SeatWriteResult(SeatWriteStatus Status, TimeSpan? RetryAfter = null);

public interface ILicenseSeatDirectory
{
    Task<SeatDirectoryRead> ReadAsync(SeatTarget target, CancellationToken cancellationToken);

    // Request.Id is the stable idempotency key. A timeout requires read-back before any retry.
    Task<SeatWriteResult> ApplyAsync(SeatRequest request, CancellationToken cancellationToken);
}

public sealed record SeatDirectoryRead(SeatFact<SeatUser>? User, SeatFact<bool?>? HasDirectoryRole,
    SeatFact<IReadOnlyList<SeatAssignment>>? Assignments, SeatFact<SeatSku>? Sku, SeatFact<bool?>? HasPlanConflict);

namespace Platform.API.Contracts.Admin;

public sealed class UpdateCustomerLicensesSettingsRequest
{
    public bool? SyncEnabled { get; set; }
    public string? CommerceMode { get; set; }
}

public sealed record RequestDecision(string Decision, string? Note, DateTimeOffset? HintReadAt = null, DateTimeOffset? ExpectedUpdatedAt = null);
/// <summary>Both numbers null removes the entry. ExpectedEnteredAt is the entry the person saw, null when there was none.</summary>
public sealed record AssignedSeatsInput(int? AssignedSeats = null, DateTimeOffset? ReadAt = null, DateTimeOffset? ExpectedEnteredAt = null);

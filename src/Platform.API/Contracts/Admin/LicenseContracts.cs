namespace Platform.API.Contracts.Admin;

public sealed class UpdateCustomerLicensesSettingsRequest
{
    public bool? SyncEnabled { get; set; }
    public string? CommerceMode { get; set; }
}

public sealed record RequestDecision(string Decision, string? Note, DateTimeOffset? HintReadAt = null, DateTimeOffset? ExpectedUpdatedAt = null);

namespace Platform.Core.Models;

public class AuthenticatedUserContext
{
    public Guid UserId { get; init; }
    public string EntraOid { get; init; } = string.Empty;
    public CustomerSummary? Customer { get; init; }
    public IReadOnlyCollection<string> Roles { get; init; } = Array.Empty<string>();
    [System.Text.Json.Serialization.JsonIgnore] public bool CanOpenAzure { get; init; }
    public bool IsProvisioned { get; init; }
    public bool IsPartnerUser { get; init; }
    /// <summary>Set by partner console routes. Staff-only request details are left out without it.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool StaffRoute { get; init; }
}

public class CustomerSummary
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string TenantId { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string[] AllowedModules { get; init; } = Array.Empty<string>();
    public string[] DisabledModules { get; init; } = [];
    public bool AutopilotPartnerCenterSyncEnabled { get; init; }
    public DateTimeOffset? AutopilotPartnerCenterLastSyncedAt { get; init; }
    public DateTimeOffset? AutopilotPartnerCenterLastFailedAt { get; init; }
    public int AutopilotPartnerCenterDeviceCount { get; init; }
    public int AutopilotPartnerCenterSyncEligibleDeviceCount { get; init; }
    public bool LicensesSyncEnabled { get; init; }
    public DateTimeOffset? LicensesLastSyncAttemptAt { get; init; }
    public DateTimeOffset? LicensesLastSyncSuccessAt { get; init; }
    public string? LicensesLastSyncStatus { get; init; }
    public string? LicensesLastSyncError { get; init; }
    public string LicensesCommerceMode { get; init; } = "approval_required";
}

public class CustomerListItem
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string TenantId { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public int UserCount { get; init; }
    public string[] AllowedModules { get; init; } = Array.Empty<string>();
    public bool AutopilotPartnerCenterSyncEnabled { get; init; }
    public DateTimeOffset? AutopilotPartnerCenterLastSyncedAt { get; init; }
    public DateTimeOffset? AutopilotPartnerCenterLastFailedAt { get; init; }
    public int AutopilotPartnerCenterDeviceCount { get; init; }
    public int AutopilotPartnerCenterSyncEligibleDeviceCount { get; init; }
    public bool LicensesSyncEnabled { get; init; }
    public DateTimeOffset? LicensesLastSyncAttemptAt { get; init; }
    public DateTimeOffset? LicensesLastSyncSuccessAt { get; init; }
    public string? LicensesLastSyncStatus { get; init; }
    public string? LicensesLastSyncError { get; init; }
    public string LicensesCommerceMode { get; init; } = "approval_required";

    /// <summary>The same customer without users, licenses and the modules that are not about devices.</summary>
    public CustomerListItem ForDevices() => new()
    {
        Id = Id, Name = Name, TenantId = TenantId, Status = Status,
        AllowedModules = AllowedModules.Where(module => module.Equals("autopilot", StringComparison.OrdinalIgnoreCase)).ToArray(),
        AutopilotPartnerCenterSyncEnabled = AutopilotPartnerCenterSyncEnabled,
        AutopilotPartnerCenterLastSyncedAt = AutopilotPartnerCenterLastSyncedAt,
        AutopilotPartnerCenterLastFailedAt = AutopilotPartnerCenterLastFailedAt,
        AutopilotPartnerCenterDeviceCount = AutopilotPartnerCenterDeviceCount,
        AutopilotPartnerCenterSyncEligibleDeviceCount = AutopilotPartnerCenterSyncEligibleDeviceCount,
        LicensesCommerceMode = "view_only"
    };
}

public class CustomerProvisionedUser
{
    public string? AccountSource { get; set; }
    public bool? GuestSuspended { get; set; }
    public string? ApprovalStatus { get; set; }
    public Guid UserId { get; init; }
    public string EntraOid { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public bool HasContactEmail { get; init; }
    public bool RequestUpdatesEnabled { get; init; }
    public string Role { get; set; } = string.Empty;
}

public class CustomerDetail
{
    public CustomerSummary Customer { get; init; } = new();
    /// <summary>Staff labels. Only the partner administrator detail answer carries them.</summary>
    public string[] Tags { get; init; } = [];
    public IReadOnlyCollection<CustomerProvisionedUser> Users { get; init; } = Array.Empty<CustomerProvisionedUser>();
}

public class CustomerAutopilotPartnerCenterSyncResult
{
    public Guid CustomerId { get; init; }
    public string Trigger { get; init; } = string.Empty;
    public int DeviceGroupCount { get; init; }
    public int SyncedDeviceCount { get; init; }
    public int RemovedDeviceCount { get; init; }
    public int SyncEligibleDeviceCount { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
}

public class CustomerLicenseSubscriptionsSummary
{
    /// <summary>"synced", "disabled" (nothing was read) or "superseded" (a newer sync finished first).</summary>
    public string Outcome { get; init; } = string.Empty;
    public int TotalSubscriptions { get; init; }
    public int AzurePlanCount { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
}

public sealed record RenewalOption(bool Possible, DateOnly? Date, string? Reason)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CancellationPossible { get; init; }
}
public sealed record RenewalSummary(DateOnly Date, int Seats, string State, string? ReviewReason)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfirmCancellation { get; init; }
}

public sealed record RenewalPlan(int? SeatsLastMonth, Guid? OpenRequestId, bool Stale, string? UnavailableReason, DateTimeOffset? SyncedAt);

public class LicenseSubscriptionSummaryItem
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RenewalPlan? RenewalPlan { get; init; }
    /// <summary>The stored read of what happens at the end of the term. Partner administrators only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Platform.Core.Modules.Customers.EndOfTermView? EndOfTerm { get; init; }
    public RenewalOption RenewalRequest { get; init; } = new(false, null, "Sync licenses to check the renewal date.");
    public DateTimeOffset? TermEnd { get; init; }
    public bool NoEndDate { get; init; }
    public DateTimeOffset? CancellationAllowedUntilDate { get; init; }
    public Guid Id { get; init; }
    public string PartnerCenterSubscriptionId { get; init; } = string.Empty;
    public string? FriendlyName { get; init; }
    public string? SkuPartNumber { get; init; }
    public string? OfferId { get; init; }
    public int? Quantity { get; init; }
    public string? Status { get; init; }
    public string? TermDuration { get; init; }
    public string? BillingCycle { get; init; }
    public bool? AutoRenewEnabled { get; init; }
    public bool IsAzurePlan { get; init; }
    /// <summary>Billed by use, so it has no seats and no quantity change can be requested.</summary>
    public bool IsUsageBased { get; init; }
    public DateTimeOffset LastSeenAt { get; init; }
}


public class LicenseCatalogProductSummary
{
    public string Id { get; init; } = string.Empty;
    public string? Title { get; init; }
    public string? ProductTypeId { get; init; }
    public string? ProductTypeDisplayName { get; init; }
    public string? PublisherName { get; init; }
}

public class LicenseCatalogSkuSummary
{
    public string Id { get; init; } = string.Empty;
    public string ProductId { get; init; } = string.Empty;
    public string? Title { get; init; }
    public int? MinimumQuantity { get; init; }
    public int? MaximumQuantity { get; init; }
}

public class LicenseCatalogAvailabilitySummary
{
    public string Id { get; init; } = string.Empty;
    public string? ProductId { get; init; }
    public string? SkuId { get; init; }
    public string? CatalogItemId { get; init; }
    public string? Segment { get; init; }
    public string? Country { get; init; }
    public string? CurrencyCode { get; init; }
    public bool? IsPurchasable { get; init; }
    public bool? IsRenewable { get; init; }
    public IReadOnlyCollection<LicenseCatalogTermSummary> Terms { get; init; } = Array.Empty<LicenseCatalogTermSummary>();
}

public class LicenseCatalogTermSummary
{
    public string Id { get; init; } = string.Empty;
    public string? Duration { get; init; }
    public string? BillingCycle { get; init; }
    public string? Description { get; init; }
}

public sealed record LicenseVerification(string State, DateTimeOffset? ReadAt = null, string? Observed = null,
    string? Reason = null, long? ExpectedTotal = null, bool WaitingForSync = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool MatchesAtLastCheck = false,
    // Evidence was missing. A newer license sync can still settle the check.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool ChecksAgain = false);

public sealed record VisibleLicenseChange(string Observed, DateTimeOffset ReadAt);

/// <summary>A seat reduction as partner administrators see it. A missing number is unknown, never zero.</summary>
public sealed record SeatEvidence(int? PurchasedSeats, long? RequestedTotal, AssignedSeatsReading? Assigned,
    bool BelowAssigned, bool CanEdit);
/// <summary>Typed in by staff, not read from Microsoft.</summary>
public sealed record AssignedSeatsReading(int Seats, DateTimeOffset ReadAt, DateTimeOffset EnteredAt, string EnteredBy,
    bool OlderThanSevenDays);

public class LicenseCommerceActionSummary
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SeatEvidence? SeatEvidence { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public VisibleLicenseChange? AlreadyVisible { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LicenseVerification? Verification { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ConfirmedByMicrosoft { get; init; }
    public RenewalSummary? Renewal { get; init; }
    public bool? OfferChecked { get; init; }
    public Guid Id { get; init; }
    public Guid CustomerId { get; init; }
    public string? PartnerCenterSubscriptionId { get; init; }
    public string ActionType { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public int? RequestedQuantity { get; init; }
    public int? RequestedSeatDelta { get; init; }
    public string? TargetOfferId { get; init; }
    public string? TargetSkuId { get; init; }
    public string? TargetAzureSubscriptionName { get; init; }
    public string? ConfirmationNote { get; init; }
    public string? FailureReason { get; init; }
    public bool ProviderWriteAttempted { get; init; }
    public string? CreatedByDisplayName { get; init; }
    public string? CreatedByEmail { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? ExecutedAt { get; init; }
    public string? ProductTitle { get; init; }
    public string? TermDuration { get; init; }
    public string? BillingPlan { get; init; }
    public bool AzureSubscription { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
    public string? DecidedByDisplayName { get; init; }
    public string? DecisionNote { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanReopen { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanReportIncomplete { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CouldNotComplete { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Reopened { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedTotal { get; init; }
    public bool CanCancel { get; init; }
    public bool CanDecide { get; init; }
    public bool CanComplete { get; init; }
    public bool CanDelete { get; init; }
}

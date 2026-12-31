using Platform.Core.Models;

namespace Platform.Core.Modules.Customers;

public interface ILicenseOfferList
{
    Task<bool> IsCurrentAsync(CancellationToken token);
    string? Check(CreateLicenseCommerceActionInput input);
}

public interface ILicenseOfferChecker
{
    Task<ILicenseOfferList> LoadAsync(Guid customerId, CancellationToken token);
    // Returns the catalogue title, or null when no list could be read. Unavailable offers are rejected.
    Task<string?> CheckAsync(Guid customerId,
        CreateLicenseCommerceActionInput input, CancellationToken token);
}

public interface ILicenseCommerceService
{
    Task<SubscriptionPage> PageSubscriptionsAsync(SubscriptionFilter filter, SubscriptionPosition? after, CancellationToken token);
    Task<SubscriptionOwnership> SubscriptionOwnershipAsync(Guid customerId, bool azure, CancellationToken token);
    Task<LicenseSubscriptionSummaryItem[]> LookupSubscriptionsAsync(Guid customerId, bool azure, string[] ids, bool staff, CancellationToken token);
    Task<IReadOnlyCollection<LicenseSubscriptionSummaryItem>> ListSubscriptionsAsync(Guid customerId, bool canOpenAzure, bool staff, CancellationToken cancellationToken = default);
    Task<CustomerLicenseSubscriptionsSummary> SyncSubscriptionsAsync(Guid customerId, AuthenticatedUserContext? actor, CancellationToken cancellationToken = default, string trigger = "scheduled");
    Task<LicenseCommerceActionSummary> CreateActionAsync(Guid customerId, CreateLicenseCommerceActionInput input, AuthenticatedUserContext actor, bool azure, CancellationToken cancellationToken);
    Task<IReadOnlyCollection<LicenseCommerceActionSummary>> ListActionsAsync(Guid customerId, AuthenticatedUserContext actor, bool azure, CancellationToken cancellationToken,
        (DateTimeOffset From, DateTimeOffset Until)? opened = null);
    Task<PartnerRequestList> ListPartnerRequestsAsync(AuthenticatedUserContext actor, Guid? requestId, CancellationToken cancellationToken);
    Task<RequestPage> PageRequestsAsync(AuthenticatedUserContext actor, RequestFilter filter, RequestPosition? after, Guid? requestId, CancellationToken token);
    Task<byte[]> ExportRequestsAsync(AuthenticatedUserContext actor, RequestFilter filter, string[] columns, CancellationToken token);
    Task<LicenseCommerceActionSummary?> ChangeActionAsync(Guid customerId, Guid actionId, AuthenticatedUserContext actor, bool azure, string decision, string? note, CancellationToken cancellationToken, DateTimeOffset? hintReadAt = null, DateTimeOffset? expectedUpdatedAt = null);
    Task<LicenseCommerceActionSummary> SetAssignedSeatsAsync(Guid customerId, Guid actionId, AuthenticatedUserContext actor, int? seats, DateTimeOffset? readAt, DateTimeOffset? expectedEnteredAt, CancellationToken token);
    Task<LicenseSubscriptionsExportResult> ExportSubscriptionsCsvAsync(AuthenticatedUserContext actor, Guid? customerId, string? status, string? search, string? renewal, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<LicenseCatalogProductSummary>> ListCatalogProductsAsync(string country, string targetView, string? targetSegment = null, string? search = null, int take = 50, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<LicenseCatalogSkuSummary>> ListCatalogSkusAsync(string productId, string country, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<LicenseCatalogAvailabilitySummary>> ListCatalogAvailabilitiesAsync(string productId, string skuId, string country, CancellationToken cancellationToken = default);
}

public sealed record PartnerRequestList(IReadOnlyList<PartnerRequestSummary> Items, int FinishedLimit, bool FinishedTruncated);

public sealed class PartnerRequestSummary : LicenseCommerceActionSummary
{
    public string CustomerName { get; set; } = string.Empty;
}

public sealed class CreateLicenseCommerceActionInput
{
    public bool AtRenewal { get; init; }
    public DateOnly? RenewalDate { get; init; }
    public string ActionType { get; init; } = string.Empty;
    public string? PartnerCenterSubscriptionId { get; init; }
    public int? RequestedQuantity { get; init; }
    public int? RequestedSeatDelta { get; init; }
    public string? TargetOfferId { get; init; }
    public string? TargetSkuId { get; init; }
    public string? TargetAzureSubscriptionName { get; init; }
    public string? ConfirmationNote { get; init; }
    public string? ProductTitle { get; init; }
    public string? TermDuration { get; init; }
    public string? BillingPlan { get; init; }
    /// <summary>Seats staff read in the Microsoft 365 admin center, for a seat reduction. Partner console only.</summary>
    public int? AssignedSeats { get; init; }
    public DateTimeOffset? AssignedSeatsReadAt { get; init; }
}

public sealed class LicenseSubscriptionsExportResult
{
    public string FileName { get; init; } = "licenses-export.csv";
    public byte[] Content { get; init; } = Array.Empty<byte>();
}

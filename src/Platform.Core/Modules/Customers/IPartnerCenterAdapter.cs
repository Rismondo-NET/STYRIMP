using System.Net;

namespace Platform.Core.Modules.Customers;

public interface IPartnerCenterAdapter
{
    Task CheckAppAccessAsync(string bearer, CancellationToken token) => throw new NotSupportedException();
    Task<IReadOnlyCollection<InvoiceHeader>> GetInvoicesAsync(CancellationToken token = default);
    Task<IReadOnlyCollection<PartnerCenterCustomer>> GetCustomersAsync(CancellationToken cancellationToken = default);
    Task<PartnerCenterCustomerResult> GetCustomerByTenantAsync(string tenantId, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<PartnerCenterDeviceBatchResult>> GetDeviceBatchesAsync(string customerId, CancellationToken cancellationToken = default, bool requireComplete = false);
    Task<IReadOnlyCollection<PartnerCenterBatchDeviceResult>> GetBatchDevicesAsync(string customerId, string deviceBatchId, CancellationToken cancellationToken = default, bool requireComplete = false);
    Task<IReadOnlyCollection<PartnerCenterSubscriptionResult>> GetSubscriptionsAsync(string customerId, CancellationToken cancellationToken = default);
    Task<SubscriptionDetails> GetSubscriptionDetailsAsync(string customerId, Guid subscriptionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<PartnerCenterAzureEntitlement>> GetAzureEntitlementsAsync(string customerId, Guid planId, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<PartnerCenterCatalogProductResult>> GetCatalogProductsAsync(string country, string targetView, string? targetSegment = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<PartnerCenterCatalogSkuResult>> GetCatalogSkusAsync(string productId, string country, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<PartnerCenterCatalogAvailabilityResult>> GetCatalogAvailabilitiesAsync(string productId, string skuId, string country, CancellationToken cancellationToken = default);
    Task<PartnerCenterWriteResult> CreateDeviceBatchAsync(string customerId, string batchId, IReadOnlyList<PartnerCenterDeviceRegistrationRequest> devices, CancellationToken cancellationToken = default);
    Task<PartnerCenterWriteResult> UploadDevicesToExistingBatchAsync(string customerId, string deviceBatchId, IReadOnlyList<PartnerCenterDeviceRegistrationRequest> devices, CancellationToken cancellationToken = default);
    Task<PartnerCenterJobResult> GetBatchJobStatusAsync(string customerId, string location, CancellationToken cancellationToken = default);
    Task<PartnerCenterWriteResult> AssignDeviceProfileAsync(string customerId, string deviceId, string profileId, CancellationToken cancellationToken = default);
    Task<PartnerCenterWriteResult> DeleteDeviceAsync(string customerId, string deviceBatchId, string deviceId, CancellationToken cancellationToken = default);
}

public sealed record PartnerCenterCustomer(Guid TenantId, string? Name, string? Domain, string? Relationship);

public sealed class PartnerCenterCustomerResult
{
    public bool IsCustomer { get; init; }
    public string? PartnerCenterId { get; init; }
    public string? Name { get; init; }
    public string? Domain { get; init; }
    public string? ProviderErrorRaw { get; init; }
    public bool IsTransientError { get; init; }
    /// <summary>Partner Center refused the integration app itself (401, 403 or a failed sign-in), so waiting will not help.</summary>
    public bool IsCredentialRejected { get; init; }
    /// <summary>Partner Center asked to wait before the next request. <see cref="RetryAfter"/> then holds the bounded waiting time in seconds.</summary>
    public bool IsThrottled { get; init; }
    public string? RetryAfter { get; init; }
}

public sealed class PartnerCenterDeviceBatchResult
{
    public string Id { get; init; } = string.Empty;
    public string? Name { get; init; }
    public DateTimeOffset? CreationDate { get; init; }
    public int? DevicesCount { get; init; }
    public string? DevicesUri { get; init; }
}

public sealed class PartnerCenterBatchDeviceResult
{
    public string Id { get; init; } = string.Empty;
    public string? SerialNumber { get; init; }
    public string? ProductKey { get; init; }
    public bool ProductKeyPresent => !string.IsNullOrWhiteSpace(ProductKey);
    public string? HardwareHash { get; init; }
    public bool HardwareHashPresent => !string.IsNullOrWhiteSpace(HardwareHash);
    public string? ModelName { get; init; }
    public string? OemManufacturerName { get; init; }
    public string? UploadedBy { get; init; }
    public DateTimeOffset? UploadedDate { get; init; }
    public bool ProfileReadable { get; init; }
    public string? ProfileId { get; init; }
    public string? PolicyId { get; init; }
}

public sealed class PartnerCenterSubscriptionResult
{
    public string Id { get; init; } = string.Empty;
    public string? OfferId { get; init; }
    public string? OfferName { get; init; }
    public string? FriendlyName { get; init; }
    public string? SkuId { get; init; }
    public string? SkuPartNumber { get; init; }
    public int? Quantity { get; init; }
    public string? Status { get; init; }
    public string? TermDuration { get; init; }
    public string? BillingCycle { get; init; }
    public bool? AutoRenewEnabled { get; init; }
    public bool IsAzurePlan { get; init; }
    public string RawPayload { get; init; } = string.Empty;
}


public sealed record PartnerCenterAzureEntitlement(Guid Id, string FriendlyName, string Status);

public sealed class PartnerCenterCatalogProductResult
{
    public string Id { get; init; } = string.Empty;
    public string? Title { get; init; }
    public string? ProductTypeId { get; init; }
    public string? ProductTypeDisplayName { get; init; }
    public string? PublisherName { get; init; }
}

public sealed class PartnerCenterCatalogSkuResult
{
    public string Id { get; init; } = string.Empty;
    public string ProductId { get; init; } = string.Empty;
    public string? Title { get; init; }
    public int? MinimumQuantity { get; init; }
    public int? MaximumQuantity { get; init; }
}

public sealed class PartnerCenterCatalogAvailabilityResult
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
    public IReadOnlyCollection<PartnerCenterCatalogTermResult> Terms { get; init; } = Array.Empty<PartnerCenterCatalogTermResult>();
}

public sealed class PartnerCenterCatalogTermResult
{
    public string Id { get; init; } = string.Empty;
    public string? Duration { get; init; }
    public string? BillingCycle { get; init; }
    public string? Description { get; init; }
}

public sealed class PartnerCenterDeviceRegistrationRequest
{
    public string? SerialNumber { get; init; }
    public string? ProductKey { get; init; }
    public string? HardwareHash { get; init; }
    public string? ModelName { get; init; }
    public string? OemManufacturerName { get; init; }
}

public sealed class PartnerCenterWriteResult
{
    public HttpStatusCode StatusCode { get; init; }
    public string? Body { get; init; }
    public string? Location { get; init; }
    public string? RequestId { get; init; }
    public string? CorrelationId { get; init; }
    public string? RetryAfter { get; init; }
}

public sealed class PartnerCenterAuthorizationException : Exception
{
    public PartnerCenterAuthorizationException(string message, string? providerErrorRaw, HttpStatusCode statusCode)
        : base(message)
    {
        ProviderErrorRaw = providerErrorRaw;
        StatusCode = statusCode;
    }

    public string? ProviderErrorRaw { get; }
    public HttpStatusCode StatusCode { get; }
    public string? RetryAfter { get; init; }
}

public sealed class PartnerCenterApiException : Exception
{
    public PartnerCenterApiException(string message, string? providerErrorRaw, HttpStatusCode? statusCode = null, string? retryAfter = null)
        : base(message)
    {
        ProviderErrorRaw = providerErrorRaw;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public string? RetryAfter { get; }
    public string? ProviderErrorRaw { get; }
    public HttpStatusCode? StatusCode { get; }
}

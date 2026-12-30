using Platform.Core.Modules.Customers;

namespace Platform.Core.Services;

/// <summary>Partner Center could not confirm a tenant because the provider call failed. The message is safe to show.</summary>
public sealed class CustomerVerificationUnavailableException(string message, string? retryAfter = null) : Exception(message)
{
    /// <summary>Set when Partner Center asked to wait: the bounded waiting time in seconds, for the <c>Retry-After</c> header.</summary>
    public string? RetryAfter { get; } = retryAfter;
}

/// <summary>Checks a tenant ID and Partner Center's answer before a customer is created.</summary>
public static class CustomerVerification
{
    /// <summary>Entra tokens carry the tenant ID in lower-case GUID form, and customers are matched on that exact text.</summary>
    public static string NormalizeTenantId(string? tenantId)
    {
        if (!Guid.TryParse(tenantId?.Trim(), out var parsed) || parsed == Guid.Empty)
        {
            throw new InvalidOperationException("Enter the Microsoft Entra tenant ID as a GUID, for example 11111111-2222-3333-4444-555555555555.");
        }

        return parsed.ToString("D");
    }

    /// <summary>Compares tenant IDs by value. Both may be written in any GUID notation.</summary>
    public static bool IsSameTenant(string? left, string? right) =>
        Guid.TryParse(left?.Trim(), out var leftId) && Guid.TryParse(right?.Trim(), out var rightId) && leftId == rightId;

    /// <summary>Returns the Partner Center customer ID, or throws when the tenant is not a confirmed customer.</summary>
    public static string RequirePartnerCenterId(PartnerCenterCustomerResult result)
    {
        if (result.IsCustomer && !string.IsNullOrWhiteSpace(result.PartnerCenterId))
        {
            return result.PartnerCenterId;
        }

        if (result.IsCredentialRejected)
        {
            throw new CustomerVerificationUnavailableException("Partner Center rejected STYRIMP - Partner Center. Check its secret and its access under Settings > Account settings > App management in Partner Center, then try again. The customer was not created.");
        }

        if (result.IsThrottled)
        {
            var wait = RetryAdvice.From(result.RetryAfter);
            throw new CustomerVerificationUnavailableException(
                $"{RetryAdvice.BusyMessage(wait)} The customer was not created.", RetryAdvice.Seconds(wait));
        }

        if (result.IsCustomer || result.IsTransientError || result.ProviderErrorRaw is not null)
        {
            throw new CustomerVerificationUnavailableException("Partner Center could not confirm this tenant right now. The customer was not created. Try again in a few minutes.");
        }

        throw new InvalidOperationException("Partner Center has no customer with this tenant ID. Check the ID and the reseller relationship, then try again.");
    }
}

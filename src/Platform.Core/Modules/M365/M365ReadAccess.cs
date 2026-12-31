using Platform.Core.Entities;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.Core.Modules.M365;

internal static class M365ReadAccess
{
    // Both arguments come from the server. Never accept a tenant or a role supplied by the search form.
    public static M365Refusal? Check(AuthenticatedUserContext actor, Customer customer, out Guid tenant)
    {
        tenant = default;
        if (!LicenseRequestPolicy.IsAdmin(actor))
            return new("forbidden", "Only a partner administrator can read Microsoft 365 data.");
        if (customer.Id == Guid.Empty || customer.Status != "active" || customer.AccessHold ||
            !Guid.TryParse(customer.TenantId, out tenant) || tenant == Guid.Empty)
            return new("customer_invalid", "Check the customer's status and Microsoft 365 tenant.");
        return null;
    }

    public static bool Matches(string from, Guid tenant) => Guid.TryParse(from, out var id) && id == tenant;

    public static readonly M365Refusal Mismatch = new("tenant_mismatch", "The answer belongs to a different tenant. Nothing was used.");
    public static readonly M365Refusal Incomplete = new("incomplete", "The result is incomplete. Try again.");

    public static M365Refusal Failure(M365ProviderException error) => error.Kind switch
    {
        M365FaultKind.Forbidden => new("provider_forbidden", "Microsoft refused access. Check your partner roles for this customer."),
        M365FaultKind.ConsentMissing => new("consent_missing", "This customer has not approved the Microsoft 365 app."),
        M365FaultKind.SessionEnded => new("session_ended", "Your Microsoft 365 session ended. Sign in again."),
        M365FaultKind.Throttled => new("provider_throttled", $"Microsoft asked us to wait. Try again {RetryAdvice.Describe(RetryAdvice.Bound(error.RetryAfter))}."),
        _ => new("provider_timeout", "Microsoft did not answer in time. Try again.")
    };
}

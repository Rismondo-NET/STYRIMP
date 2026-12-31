using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.Customers;

public sealed record AzureInventory(DateTimeOffset? InventoryReadAt, bool InventoryStale, IReadOnlyList<AzurePlan>? Plans);
public sealed record AzurePlan(Guid Id, string? FriendlyName, string? Status, DateTimeOffset ReadAt,
    IReadOnlyCollection<PartnerCenterAzureEntitlement> Subscriptions);

public sealed class AzureInventoryException(int statusCode, string message, string? retryAfter = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? RetryAfter { get; } = retryAfter;
}

public sealed class AzureInventoryService(PlatformDbContext db, IMemoryCache cache, Lazy<IPartnerCenterAdapter> partnerCenter)
{
    internal const string PlanType = """{"productType":{"id":"Azure","subType":{"id":"Azure"}}}""";
    private sealed record Entitlements(DateTimeOffset ReadAt, IReadOnlyCollection<PartnerCenterAzureEntitlement> Subscriptions);

    public async Task<AzureInventory> ReadAsync(Guid customerId, CancellationToken cancellationToken)
    {
        // Older syncs guessed from editable names. Recheck stored snapshots in PostgreSQL,
        // falling back to the flag only on rows without a snapshot. Never load the raw payload.
        var customer = await db.Customers.AsNoTracking().Where(c => c.Id == customerId)
            .Select(c => new
            {
                c.Status, c.PartnerCenterId, c.LicensesLastSyncSuccessAt, c.LicensesLastSyncStatus, c.LicensesSyncEnabled,
                Plans = db.LicenseSubscriptions.Where(s => s.CustomerId == c.Id
                    && (EF.Functions.JsonContains(s.RawPayload!, PlanType)
                        || (s.IsAzurePlan && (s.OfferId == null || s.OfferId.ToUpper() != "MS-AZR-0145P")
                            && (s.RawPayload == null || s.RawPayload == "{}"))))
                    .OrderBy(s => s.FriendlyName).ThenBy(s => s.PartnerCenterSubscriptionId)
                    .Select(s => new { s.PartnerCenterSubscriptionId, s.FriendlyName, s.Status, s.LastSeenAt })
                    .ToList()
            }).SingleOrDefaultAsync(cancellationToken);

        if (customer is null) throw new AzureInventoryException(404, "Customer not found. Choose another customer.");
        if (customer.Status != "active") throw new AzureInventoryException(403, "Azure subscriptions are unavailable for this customer.");

        var inventoryReadAt = customer.LicensesLastSyncSuccessAt;
        // Automatic sync can be off while someone syncs by hand, so the age decides.
        // A time ahead of the clock verifies nothing. A few minutes allow for clock drift.
        var now = DateTimeOffset.UtcNow;
        var inventoryStale = customer.LicensesLastSyncStatus == "failed" || inventoryReadAt < now.AddHours(-48) ||
            inventoryReadAt > now.AddMinutes(5);
        if (inventoryReadAt is null)
            return new(inventoryReadAt, inventoryStale, null);

        var plans = new List<AzurePlan>();
        try
        {
            foreach (var plan in customer.Plans.Where(plan => !LicenseRequestPolicy.IsNoLongerListed(plan.Status)))
            {
                if (!Guid.TryParse(plan.PartnerCenterSubscriptionId, out var planId) || planId == Guid.Empty)
                    throw new AzureInventoryException(502, "An Azure plan could not be identified. Ask your partner to sync the license inventory.");

                var key = ("azure", customerId, customer.PartnerCenterId, planId, plan.LastSeenAt);
                if (!cache.TryGetValue(key, out Entitlements? read) || read is null)
                {
                    var adapter = partnerCenter.Value;
                    var subscriptions = await adapter.GetAzureEntitlementsAsync(customer.PartnerCenterId, planId, cancellationToken);
                    read = cache.Set(key, new Entitlements(DateTimeOffset.UtcNow, subscriptions), TimeSpan.FromMinutes(2));
                }
                plans.Add(new(planId, plan.FriendlyName, plan.Status, read.ReadAt, read.Subscriptions));
            }
        }
        catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new AzureInventoryException(429, RetryAdvice.BusyMessage(ex.RetryAfter), RetryAdvice.Seconds(ex.RetryAfter));
        }
        catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new AzureInventoryException(404, "Partner Center could not find the Azure plan. Ask your partner to sync the license inventory.");
        }
        catch (Exception ex) when (ex is InvalidOperationException || PartnerCenterFailure.Is(ex, cancellationToken))
        {
            throw new AzureInventoryException(502, "Azure subscriptions could not be read from Partner Center. Try again in a few minutes.");
        }

        return new(inventoryReadAt, inventoryStale, plans);
    }
}

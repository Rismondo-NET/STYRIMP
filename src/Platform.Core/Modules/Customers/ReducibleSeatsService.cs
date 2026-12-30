using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.Customers;

public sealed record ReducibleSeats(Guid SubscriptionId, DateTimeOffset ReadAt, bool Reported, int? Total, SeatWindow[] Windows);

public sealed class ReducibleSeatsException(int statusCode, string message, string? retryAfter = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? RetryAfter { get; } = retryAfter;
}

public sealed class ReducibleSeatsService(PlatformDbContext db, IMemoryCache cache, Lazy<IPartnerCenterAdapter> partnerCenter)
{
    private sealed record Snapshot(DateTimeOffset ReadAt, RefundableQuantity? Data);

    public async Task<ReducibleSeats> ReadAsync(Guid customerId, Guid subscriptionId, bool canOpenAzure, CancellationToken token)
    {
        var row = await (from s in LicenseRequestPolicy.VisibleSubscriptions(db.LicenseSubscriptions, canOpenAzure)
                         join c in db.Customers on s.CustomerId equals c.Id
                         where s.CustomerId == customerId && s.Id == subscriptionId
                         select new
                         {
                             CustomerStatus = c.Status, c.PartnerCenterId, s.PartnerCenterSubscriptionId, s.LastSeenAt,
                             s.Status, Plan = s.IsAzurePlan || (s.RawPayload != null && EF.Functions.JsonContains(s.RawPayload, AzureInventoryService.PlanType))
                         }).SingleOrDefaultAsync(token);
        if (row is null) throw new ReducibleSeatsException(404, "Subscription not found. Refresh the list.");
        if (row.CustomerStatus != "active") throw new ReducibleSeatsException(403, "Seat changes are unavailable for this customer.");
        if (row.Plan || !string.Equals(row.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase))
            throw new ReducibleSeatsException(400, "Choose an active license subscription to check seat availability.");
        if (!Guid.TryParse(row.PartnerCenterSubscriptionId, out var providerId) || providerId == Guid.Empty)
            throw new ReducibleSeatsException(502, "The subscription could not be identified. Ask your partner to sync the license inventory.");

        var key = ("seats", customerId, subscriptionId, row.PartnerCenterId, providerId, row.LastSeenAt);
        if (!cache.TryGetValue(key, out Snapshot? read) || read is null)
        {
            try
            {
                var data = await partnerCenter.Value.GetRefundableQuantityAsync(row.PartnerCenterId, providerId, token);
                read = cache.Set(key, new Snapshot(DateTimeOffset.UtcNow, data), TimeSpan.FromMinutes(2));
            }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new ReducibleSeatsException(429, RetryAdvice.BusyMessage(ex.RetryAfter), RetryAdvice.Seconds(ex.RetryAfter));
            }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new ReducibleSeatsException(404, "Partner Center could not find this subscription. Ask your partner to sync the license inventory.");
            }
            catch (Exception ex) when (ex is InvalidOperationException || PartnerCenterFailure.Is(ex, token))
            {
                throw new ReducibleSeatsException(502, "Seat availability could not be read from Partner Center. Try again in a few minutes.");
            }
        }

        // Deadlines can pass while a snapshot is cached. Never fall back to the total after all windows expire.
        var now = DateTimeOffset.UtcNow;
        var windows = read.Data?.Windows.Where(w => w.Until > now).OrderBy(w => w.Until).ToArray() ?? [];
        var total = read.Data?.Windows.Count > 0 ? windows.Sum(w => w.Quantity) : read.Data?.Total;
        return new(subscriptionId, read.ReadAt, read.Data != null, total, windows);
    }
}

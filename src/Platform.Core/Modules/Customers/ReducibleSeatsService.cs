using System.Net;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

public sealed record ReducibleSeats(Guid SubscriptionId, DateTimeOffset ReadAt, bool Reported, int? Total, SeatWindow[] Windows,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EndOfTerm? EndOfTerm = null);

public sealed class ReducibleSeatsException(int statusCode, string message, string? retryAfter = null,
    DateTimeOffset? attemptedAt = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? RetryAfter { get; } = retryAfter;
    /// <summary>When Partner Center was asked, for a failure that counts as an end-of-term attempt.</summary>
    public DateTimeOffset? AttemptedAt { get; } = attemptedAt;
}

public sealed class ReducibleSeatsService(PlatformDbContext db, IMemoryCache cache, Lazy<IPartnerCenterAdapter> partnerCenter,
    IAuditService audit, ILogger<ReducibleSeatsService> logger)
{
    private sealed record Snapshot(DateTimeOffset ReadAt, SubscriptionDetails Details);

    public async Task<ReducibleSeats> ReadAsync(Guid customerId, Guid subscriptionId, bool canOpenAzure, CancellationToken token, bool staff = false)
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
            // An answer is as old as its question. A slow one must not count as newer than what was read while it was on its way.
            var attemptedAt = EndOfTermReading.Microseconds(DateTimeOffset.UtcNow);
            try
            {
                var details = await partnerCenter.Value.GetSubscriptionDetailsAsync(row.PartnerCenterId, providerId, token);
                read = cache.Set(key, new Snapshot(attemptedAt, details), attemptedAt.AddMinutes(2));
                await KeepEndOfTermAsync(customerId, subscriptionId, details, read.ReadAt, token);
            }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new ReducibleSeatsException(429, RetryAdvice.BusyMessage(ex.RetryAfter), RetryAdvice.Seconds(ex.RetryAfter));
            }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                await KeepEndOfTermAsync(customerId, subscriptionId, null, attemptedAt, token);
                throw new ReducibleSeatsException(404, "Partner Center could not find this subscription. Ask your partner to sync the license inventory.",
                    attemptedAt: attemptedAt);
            }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                await KeepEndOfTermAsync(customerId, subscriptionId, null, attemptedAt, token);
                throw new ReducibleSeatsException(409, "Renewal is in progress. Check again tomorrow.", ex.RetryAfter, attemptedAt);
            }
            catch (Exception ex) when (ex is InvalidOperationException || PartnerCenterFailure.Is(ex, token))
            {
                // A throttled sign-in is not an attempt to read this subscription.
                var tried = ex is not (PartnerCenterAuthorizationException { StatusCode: HttpStatusCode.TooManyRequests } or
                    PartnerCenterAuthorizationException { RetryAfter: not null });
                if (tried) await KeepEndOfTermAsync(customerId, subscriptionId, null, attemptedAt, token);
                throw new ReducibleSeatsException(502, "Seat availability could not be read from Partner Center. Try again in a few minutes.",
                    attemptedAt: tried ? attemptedAt : null);
            }
        }

        // Deadlines can pass while a snapshot is cached. Never fall back to the total after all windows expire.
        var now = DateTimeOffset.UtcNow;
        var data = read.Details.Seats;
        var windows = data?.Windows.Where(w => w.Until > now).OrderBy(w => w.Until).ToArray() ?? [];
        var total = data?.Windows.Count > 0 ? windows.Sum(w => w.Quantity) : data?.Total;
        return new(subscriptionId, read.ReadAt, data != null, total, windows,
            staff ? await DisplayedAsync(customerId, subscriptionId, read, now, token) : null);
    }

    private async Task<EndOfTerm> DisplayedAsync(Guid customerId, Guid subscriptionId, Snapshot read, DateTimeOffset now,
        CancellationToken token)
    {
        var item = await db.LicenseSubscriptions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == subscriptionId && s.CustomerId == customerId, token);
        return item == null ? EndOfTerm.Unknown with { AttemptedAt = read.ReadAt }
            : EndOfTermStored.Read(item).Displayed(item, read.Details, read.ReadAt, now);
    }

    // Customer reads keep the stored value fresh too. Customers never see it.
    private async Task KeepEndOfTermAsync(Guid customerId, Guid subscriptionId, SubscriptionDetails? details,
        DateTimeOffset readAt, CancellationToken token)
    {
        try
        {
            await EndOfTermStore.SaveAsync(db, audit, customerId, subscriptionId,
                details == null ? null : last => EndOfTermReading.From(details, last, readAt), readAt, DateTimeOffset.UtcNow, token);
        }
        // The answer to the person does not depend on the stored copy.
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            logger.LogWarning("An end of term could not be stored ({Type}).", ex.GetType().Name);
        }
    }
}

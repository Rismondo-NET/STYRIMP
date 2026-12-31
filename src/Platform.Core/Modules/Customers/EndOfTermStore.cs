using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

/// <summary>Writes the result of one end-of-term read to its subscription. Every reader of that fact writes through here.</summary>
public static class EndOfTermStore
{
    /// <summary>The row that speaks for a provider subscription: the one seen last, whatever the spelling of the ID.</summary>
    public static async Task<Guid?> FindAsync(PlatformDbContext db, Guid customerId, Guid providerId, CancellationToken token) =>
        (await db.LicenseSubscriptions.AsNoTracking().Where(s => s.CustomerId == customerId).OrderBy(s => s.LastSeenAt).ThenBy(s => s.Id)
            .Select(s => new { s.Id, s.PartnerCenterSubscriptionId }).ToArrayAsync(token))
        .LastOrDefault(s => Guid.TryParse(s.PartnerCenterSubscriptionId, out var id) && id == providerId)?.Id;

    /// <summary>
    /// Takes over one finished read under a row lock, so a late result cannot replace a newer one and a failed read keeps the
    /// last good value. <paramref name="answer"/> gets the last day of the stored term and returns null when the read gave no
    /// value for it. An audit event records a changed value and the first failure after a good one. Returns false when nothing may be stored: the customer or the subscription is gone, not
    /// active or has no license term. Owns its transaction, so the context must have no unsaved changes.
    /// </summary>
    public static async Task<bool> SaveAsync(PlatformDbContext db, IAuditService audit, Guid customerId, Guid subscriptionId,
        Func<DateOnly, EndOfTermReading?> answer, DateTimeOffset readAt, DateTimeOffset now, CancellationToken token)
    {
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // The same order as a sync: the customer first, then its subscriptions.
        var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {customerId} FOR NO KEY UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (customer?.Status != "active" || !customer.AllowedModules.Contains("licenses")) return false;
        var item = await db.LicenseSubscriptions
            .FromSql($"SELECT * FROM license_subscriptions WHERE id = {subscriptionId} AND customer_id = {customerId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (item == null || !EndOfTermReading.IsActive(item) || LicenseRequestPolicy.IsUsageBased(item) ||
            EndOfTermReading.Term(item) is not { } term) return false;

        // PostgreSQL keeps microseconds. A finer time would differ from the stored one when read back.
        readAt = readAt.ToUniversalTime();
        readAt = readAt.AddTicks(-(readAt.Ticks % 10));
        var reading = answer(term.LastDay) is { } value ? value with { ReadAt = readAt } : null;
        var before = EndOfTermStored.Read(item);
        var after = before.Apply(new(new(customerId, customer.PartnerCenterId, subscriptionId, Guid.Empty, term.LastDay),
            reading == null ? EndOfTermResult.Unknown : EndOfTermResult.Read, readAt, reading), now);
        if (after == before) return true;

        var json = after.ToJson();
        var valueAt = after.Reading?.ReadAt;
        await db.LicenseSubscriptions.Where(s => s.Id == item.Id).ExecuteUpdateAsync(set => set
            .SetProperty(s => s.EndOfTerm, json).SetProperty(s => s.EndOfTermReadAt, valueAt), token);
        if (before.Failed != after.Failed || Value(before) != Value(after))
            await audit.WriteAsync(customerId, null, "licenses.end_of_term.checked", "license_subscription", item.Id,
                after.Failed ? "failed" : "success", new
                {
                    action = after.Reading?.Action,
                    effectiveDate = after.Reading?.EffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    quantity = after.Reading?.Quantity
                }, token);
        await tx.CommitAsync(token);
        return true;

        static (string?, DateOnly?, int?) Value(EndOfTermStored stored) =>
            (stored.Reading?.Action, stored.Reading?.EffectiveDate, stored.Reading?.Quantity);
    }
}

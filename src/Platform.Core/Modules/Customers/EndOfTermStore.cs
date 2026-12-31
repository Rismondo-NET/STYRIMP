using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// Attempts whose result this process could not store. What is stored is older than such an attempt, so pages show Unknown
/// and the hourly job does not ask again that day. Kept in memory only, per customer: a restart forgets it.
/// </summary>
public static class EndOfTermUnsaved
{
    // The second ID is the subscription row, or the provider's ID where the row was never found.
    private static readonly ConcurrentDictionary<(Guid Customer, Guid Subscription), (DateTimeOffset At, bool Failed)> Attempts = new();

    public static void Note(Guid customerId, Guid subscriptionId, DateTimeOffset at, bool failed)
    {
        at = EndOfTermReading.Microseconds(at);
        // Every value from before an attempt has expired 48 hours after it, so such an entry says nothing any more.
        foreach (var old in Attempts.Where(a => a.Value.At < at - EndOfTermStored.MaxAge)) Attempts.TryRemove(old);
        // At the same time a failure stays.
        Attempts.AddOrUpdate((customerId, subscriptionId), (at, failed),
            (_, known) => known.At > at || (known.At == at && known.Failed) ? known : (at, failed));
    }

    internal static void Stored(Guid customerId, Guid subscriptionId, DateTimeOffset upTo)
    {
        var key = (customerId, subscriptionId);
        if (Attempts.TryGetValue(key, out var known) && (known.At < upTo || (known.At == upTo && !known.Failed)))
            Attempts.TryRemove(new(key, known));
    }

    internal static EndOfTermStored AddTo(LicenseSubscription item, EndOfTermStored stored)
    {
        Add(item.Id);
        if (Guid.TryParse(item.PartnerCenterSubscriptionId, out var provider)) Add(provider);
        return stored;

        void Add(Guid subscriptionId)
        {
            var key = (item.CustomerId, subscriptionId);
            if (!Attempts.TryGetValue(key, out var attempt)) return;
            // The row has caught up, so the entry is obsolete. A value at the time of an unsaved failure is not newer.
            if (stored.FailedAt >= attempt.At || stored.Reading?.ReadAt > attempt.At ||
                (!attempt.Failed && stored.Reading?.ReadAt == attempt.At)) Attempts.TryRemove(new(key, attempt));
            else stored = attempt.Failed ? stored with { FailedAt = attempt.At }
                : stored with { UnsavedAt = stored.UnsavedAt > attempt.At ? stored.UnsavedAt : attempt.At };
        }
    }
}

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
    /// last good value. <paramref name="answer"/> is null for a failed read. It gets the last day of the stored term and
    /// returns null when the read gave no value for it. An audit event records a changed value and the first failure after a
    /// good one. Returns false when nothing may be stored: the customer or the subscription is gone, not active or has no
    /// license term. An attempt that was not stored is kept in <see cref="EndOfTermUnsaved"/>. Owns its transaction, so the
    /// context must have no unsaved changes.
    /// </summary>
    public static async Task<bool> SaveAsync(PlatformDbContext db, IAuditService audit, Guid customerId, Guid subscriptionId,
        Func<DateOnly, EndOfTermReading?>? answer, DateTimeOffset readAt, DateTimeOffset now, CancellationToken token)
    {
        // PostgreSQL keeps microseconds. A finer time would differ from the stored one when read back.
        readAt = EndOfTermReading.Microseconds(readAt);
        var stored = false;
        try
        {
            return stored = await WriteAsync(db, audit, customerId, subscriptionId, answer, readAt, now, token);
        }
        finally
        {
            if (stored) EndOfTermUnsaved.Stored(customerId, subscriptionId, readAt);
            else EndOfTermUnsaved.Note(customerId, subscriptionId, readAt, failed: answer == null);
        }
    }

    private static async Task<bool> WriteAsync(PlatformDbContext db, IAuditService audit, Guid customerId, Guid subscriptionId,
        Func<DateOnly, EndOfTermReading?>? answer, DateTimeOffset readAt, DateTimeOffset now, CancellationToken token)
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

        var reading = answer?.Invoke(term.LastDay) is { } value ? value with { ReadAt = readAt } : null;
        // Only what the row holds: what could not be stored before must not be written with this result.
        var before = EndOfTermStored.Parse(item.EndOfTerm, item.EndOfTermReadAt);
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

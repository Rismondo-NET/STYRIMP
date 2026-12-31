using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

public sealed record EndOfTermCandidate(Customer Customer, LicenseSubscription Subscription, EndOfTermStored? Stored = null);

/// <summary>One read to make. <see cref="LastDay"/> is the term the answer has to belong to.</summary>
public sealed record EndOfTermRead(Guid CustomerId, string PartnerCenterId, Guid SubscriptionId, Guid ProviderSubscriptionId,
    DateOnly LastDay);

/// <summary>Chooses which end of term to read next. It reads and writes nothing.</summary>
public static class EndOfTermReadPlan
{
    public const int Limit = 50;
    /// <summary>One customer's part of a run while others are waiting.</summary>
    public const int PerCustomer = 10;
    public const int WindowDays = 60;
    /// <summary>
    /// A subscription read this recently is left alone, also across midnight. The hourly check of completed requests reads
    /// some subscriptions too and stores what it read.
    /// </summary>
    public static readonly TimeSpan Recent = TimeSpan.FromHours(2);

    /// <summary>
    /// At most <see cref="Limit"/> active license subscriptions whose term ends within <see cref="WindowDays"/> days,
    /// each at most once per Vienna day and not within <see cref="Recent"/> of the last attempt. Never read comes first, then the longest without a read, then the sooner end.
    /// No customer takes more than <see cref="PerCustomer"/> places while another one has a subscription waiting.
    /// </summary>
    public static IReadOnlyList<EndOfTermRead> Choose(IEnumerable<EndOfTermCandidate> candidates, DateTimeOffset now)
    {
        var today = SubscriptionDates.LocalDate(now);
        var limit = now + EndOfTermReading.ClockDrift;
        var due = new List<(EndOfTermRead Read, DateTimeOffset? Turn)>();

        // Older versions stored one provider ID in several spellings. The row seen last speaks for the subscription.
        var rows = candidates
            .Where(c => c.Subscription.CustomerId == c.Customer.Id && c.Customer.Status == "active" &&
                c.Customer.LicensesSyncEnabled && c.Customer.AllowedModules.Contains("licenses"))
            .Select(c => (Candidate: c, Valid: Guid.TryParse(c.Subscription.PartnerCenterSubscriptionId, out var id), Id: id))
            .Where(x => x.Valid && x.Id != Guid.Empty)
            .GroupBy(x => (x.Candidate.Customer.Id, x.Id))
            .Select(g => g.OrderBy(x => x.Candidate.Subscription.LastSeenAt).ThenBy(x => x.Candidate.Subscription.Id).Last());

        foreach (var (candidate, _, providerId) in rows)
        {
            var item = candidate.Subscription;
            if (!EndOfTermReading.IsActive(item) || LicenseRequestPolicy.IsUsageBased(item) ||
                EndOfTermReading.Term(item) is not { } term) continue;
            var days = term.LastDay.DayNumber - today.DayNumber;
            if (days is < 0 or > WindowDays) continue;

            var kept = candidate.Stored?.Reading;
            // An attempt whose result could not be stored takes its turn like a failed one.
            var failed = new[] { candidate.Stored?.FailedAt, candidate.Stored?.UnsavedAt }.Where(at => at <= limit).Max();
            // When it was last asked, whatever became of the value: a term that changed since does not allow a second attempt.
            var asked = new[] { failed, kept?.ReadAt <= limit ? kept.ReadAt : (DateTimeOffset?)null }.Max();
            if (asked is { } last && (SubscriptionDates.LocalDate(last) >= today || last > now - Recent)) continue;

            // A value that no longer holds counts as never read. A failed read takes a turn too, so subscriptions that never
            // answer cannot hold every place.
            var read = kept != null && kept.IsCurrent(item, now) ? kept.ReadAt : (DateTimeOffset?)null;
            var turn = failed == null || read > failed ? read : failed;

            due.Add((new(candidate.Customer.Id, candidate.Customer.PartnerCenterId, item.Id, providerId, term.LastDay), turn));
        }

        return due.GroupBy(x => x.Read.CustomerId)
            .SelectMany(customer => customer.OrderBy(x => x.Turn).ThenBy(x => x.Read.LastDay).ThenBy(x => x.Read.SubscriptionId)
                .Select((x, place) => (x.Read, x.Turn, Place: place)))
            // Past a customer's share only when places are left. Equal reads and ends alternate between customers.
            .OrderBy(x => x.Place >= PerCustomer).ThenBy(x => x.Turn).ThenBy(x => x.Read.LastDay)
            .ThenBy(x => x.Place).ThenBy(x => x.Read.CustomerId)
            .Take(Limit)
            .Select(x => x.Read)
            .ToList();
    }
}

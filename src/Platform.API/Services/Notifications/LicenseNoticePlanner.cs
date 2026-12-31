using System.Globalization;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services.Notifications;

// A detail read belongs to one subscription and term. A list's auto-renew flag is never a schedule.
internal sealed record LicenseNoticeSchedule(Guid CustomerId, string SubscriptionId, DateOnly TermEnd,
    DateTimeOffset ReadAt, EndOfTerm Action);

internal sealed record LicenseNoticeInventory(Customer Customer, IReadOnlyList<LicenseSubscription> Subscriptions,
    IReadOnlyList<LicenseCommerceAction> Requests, IReadOnlyList<LicenseNoticeSchedule> Schedules);

internal sealed record LicenseNoticeKey(Guid CustomerId, string SubscriptionId, string Kind, string Occurrence, string Stage);

internal sealed record LicenseNotice(LicenseNoticeKey Key, string Customer, string Product, DateTimeOffset Deadline,
    EndOfTerm? Action = null, bool UnconfirmedCompletion = false);

internal enum LicenseNoticeSync { Disabled, Failed, Unchecked, Stale, Current }
internal sealed record LicenseNoticePlan(LicenseNoticeSync Sync, IReadOnlyList<LicenseNotice> Due);
internal enum LicenseNoticeValidity { Valid, Changed, Obsolete }

/// <summary>One snapshot and one clock reading per run. Only the caller records the returned keys.</summary>
internal static class LicenseNoticePlanner
{
    // Most urgent first. Going back across a threshold must not revive an earlier stage.
    private static readonly (int Days, string Name)[] TermStages = [(0, "0d"), (1, "1d"), (7, "7d"), (30, "30d")];

    public static LicenseNoticePlan Plan(LicenseNoticeInventory inventory, DateTimeOffset now,
        IReadOnlySet<LicenseNoticeKey> recorded)
    {
        var customer = inventory.Customer;
        if (customer.Status != "active" || !customer.AllowedModules.Contains("licenses") || !customer.LicensesSyncEnabled)
            return new(LicenseNoticeSync.Disabled, []);
        if (customer.LicensesLastSyncStatus?.Trim().ToLowerInvariant() is "failed" or "error" or "throttled")
            return new(LicenseNoticeSync.Failed, []);
        if (customer.LicensesLastSyncStatus != "success" || customer.LicensesLastSyncSuccessAt is not { } sync || sync > now)
            return new(LicenseNoticeSync.Unchecked, []);
        if (!ReturnWindows.Fresh(sync, now)) return new(LicenseNoticeSync.Stale, []);

        var today = SubscriptionDates.LocalDate(now);
        var comparer = PartnerCenterAdapter.SubscriptionIdComparer.Instance;
        var requests = inventory.Requests.Where(a => a.CustomerId == customer.Id && a.PartnerCenterSubscriptionId != null)
            .ToLookup(a => a.PartnerCenterSubscriptionId!.Trim(), comparer);
        var schedules = inventory.Schedules.Where(s => s.CustomerId == customer.Id)
            .ToLookup(s => s.SubscriptionId.Trim(), comparer);
        var due = new List<LicenseNotice>();
        var subscriptions = inventory.Subscriptions.Where(s => s.CustomerId == customer.Id && s.LastSeenAt == sync &&
            !string.IsNullOrWhiteSpace(s.PartnerCenterSubscriptionId)).GroupBy(s => s.PartnerCenterSubscriptionId.Trim(), comparer);
        foreach (var rows in subscriptions)
        {
            // Different stored rows for aliases of one ID make the evidence ambiguous.
            var item = rows.First();
            if (rows.Any(s => s != item) || !ReturnWindows.Counts(item.Status) || LicenseRequestPolicy.IsUsageBased(item)) continue;
            var rawId = rows.Key;
            var id = Guid.TryParse(rawId, out var guid) ? guid.ToString("D") : rawId.ToUpperInvariant();
            var name = new[] { item.FriendlyName, item.SkuPartNumber, rawId }.First(n => !string.IsNullOrWhiteSpace(n))!;
            var dates = SubscriptionDates.Read(item.RawPayload, item.CommitmentEndAt);
            if (dates.CancellationAllowedUntilDate is { } until && ReturnWindows.ClosesSoon(until, now))
            {
                var stage = until - now <= TimeSpan.FromHours(24) ? "24h" : "48h";
                var key = new LicenseNoticeKey(customer.Id, id, "return_window",
                    until.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), stage);
                if (!recorded.Contains(key) && (stage == "24h" || !recorded.Contains(key with { Stage = "24h" })))
                    due.Add(new(key, customer.Name, name, until));
            }

            // The request job owns open renewals, including ones in review after the dates changed.
            // A return deadline is independent of that workflow.
            if (dates.TermEnd is not { } end || requests[id].Any(a => a.Status is "renewal_pending" or "renewal_approved"))
                continue;
            var lastDay = SubscriptionDates.LocalDate(end);
            var days = lastDay.DayNumber - today.DayNumber;
            if (days < 0 || days > TermStages[^1].Days) continue;
            var action = Schedule(schedules[id], lastDay, now, item.AutoRenewEnabled);
            var kind = action.State is "renew" or "change" ? "renewal" : "end_of_term";
            var occurrence = lastDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var stage in TermStages)
            {
                var key = new LicenseNoticeKey(customer.Id, id, kind, occurrence, stage.Name);
                if (recorded.Contains(key)) break;
                if (days > stage.Days) continue;
                // The renewal request date is the day AFTER the inclusive term end.
                var completion = requests[id].Where(a => a.Status == "executed" && a.ExecutedAt <= now &&
                    a.RenewalDate == lastDay.AddDays(1) && a.ActionType is "cancel" or "change_quantity")
                    .MaxBy(a => a.ExecutedAt);
                var unconfirmed = completion != null && LicenseCommerceService.VerificationData(completion, now).Check?.State != "confirmed";
                due.Add(new(key, customer.Name, name, end, action, unconfirmed));
                break;
            }
        }
        return new(LicenseNoticeSync.Current, due);
    }

    private static EndOfTerm Schedule(IEnumerable<LicenseNoticeSchedule> schedules, DateOnly end, DateTimeOffset now,
        bool? autoRenew)
    {
        var matching = schedules.Where(s => s.TermEnd == end);
        var read = matching.MaxBy(s => s.ReadAt);
        if (read == null || !RenewalWorkflow.Fresh(read.ReadAt, now) ||
            matching.Any(s => s.ReadAt == read.ReadAt && s.Action != read.Action)) return EndOfTerm.Unknown;
        var action = read.Action;
        if (action.EffectiveDate is { } instant)
        {
            var day = DateOnly.FromDateTime(instant.UtcDateTime);
            if (day != end && day != end.AddDays(1)) return EndOfTerm.Unknown;
        }
        return action.State switch
        {
            "renew" or "extended" when autoRenew != false => new(action.State),
            "change" when autoRenew != false && action.Quantity > 0 => new("change", action.Quantity),
            "cancel" when autoRenew != true => new("cancel"),
            _ => EndOfTerm.Unknown
        };
    }

    // Rebuild from current evidence, without suppressing the queued key itself. Never send the old
    // text after a change. A different occurrence must go through planning and deduplication again.
    public static LicenseNoticeValidity Recheck(LicenseNotice queued, LicenseNoticeInventory inventory, DateTimeOffset now)
    {
        var current = Plan(inventory, now, new HashSet<LicenseNoticeKey>()).Due.FirstOrDefault(n =>
            n.Key.CustomerId == queued.Key.CustomerId && n.Key.SubscriptionId == queued.Key.SubscriptionId &&
            n.Key.Occurrence == queued.Key.Occurrence);
        return current == null ? LicenseNoticeValidity.Obsolete :
            current == queued ? LicenseNoticeValidity.Valid : LicenseNoticeValidity.Changed;
    }
}

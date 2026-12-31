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
    // "30d" is the persisted key for the first stage even when its threshold changes.
    public const int MinLead = 8, MaxLead = EndOfTermReadPlan.WindowDays;

    internal static string CanonicalId(string id) =>
        Guid.TryParse(id, out var guid) ? guid.ToString("D") : id.Trim().ToUpperInvariant();

    public static LicenseNoticePlan Plan(LicenseNoticeInventory inventory, DateTimeOffset now,
        IReadOnlySet<LicenseNoticeKey> recorded, int leadDays = 30)
    {
        if (leadDays is < MinLead or > MaxLead) throw new ArgumentOutOfRangeException(nameof(leadDays));
        (int Days, string Name)[] stages = [(0, "0d"), (1, "1d"), (7, "7d"), (leadDays, "30d")];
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
            var id = CanonicalId(rawId);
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
            if (days < 0 || days > leadDays) continue;
            var action = Schedule(schedules[id], lastDay, now, item.AutoRenewEnabled);
            var kind = action.State is "renew" or "change" ? "renewal" : "end_of_term";
            var occurrence = lastDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var stage in stages)
            {
                var key = new LicenseNoticeKey(customer.Id, id, kind, occurrence, stage.Name);
                // A newer reading may change the action without changing the deadline.
                if (recorded.Contains(key) || recorded.Contains(key with { Kind = kind == "renewal" ? "end_of_term" : "renewal" })) break;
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
        var current = Recheck([queued.Key], inventory, now, 30).SingleOrDefault();
        return current == null ? LicenseNoticeValidity.Obsolete :
            current == queued ? LicenseNoticeValidity.Valid : LicenseNoticeValidity.Changed;
    }

    // Rebuild once per customer. A later stage belongs to its own batch, even after downtime.
    public static IEnumerable<LicenseNotice> Recheck(IEnumerable<LicenseNoticeKey> queued, LicenseNoticeInventory inventory,
        DateTimeOffset now, int leadDays)
    {
        var deadlines = queued.Select(k => (k.CustomerId, k.SubscriptionId, k.Occurrence)).ToHashSet();
        return Plan(inventory, now, new HashSet<LicenseNoticeKey>(), leadDays).Due
            .Where(n => deadlines.Contains((n.Key.CustomerId, n.Key.SubscriptionId, n.Key.Occurrence)));
    }
}

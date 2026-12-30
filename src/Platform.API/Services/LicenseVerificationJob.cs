using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

internal sealed class LicenseVerificationJob(PlatformDbContext db, IAuditService audit,
    Lazy<IPartnerCenterAdapter> adapter, InventoryRefresh refresh, TimeProvider? clock = null)
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    [DisableConcurrentExecution(timeoutInSeconds: 1)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        var now = Now;
        var oldest = now.AddHours(-48);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var completedLicenses = LicenseRequestPolicy.AzureRequests(db.LicenseCommerceActions, false)
            .Where(a => a.Status == "executed" && a.ExecutedAt != null && a.PartnerCenterSubscriptionId != null);
        var candidates = await (from a in completedLicenses
            join c in db.Customers on a.CustomerId equals c.Id
            where (a.ActionType == "change_quantity" || a.ActionType == "cancel" || a.ActionType == "suspend" || a.ActionType == "reactivate") &&
                c.Status == "active" && c.LicensesSyncEnabled && c.AllowedModules.Contains("licenses") &&
                c.LicensesLastSyncSuccessAt >= oldest && c.LicensesLastSyncSuccessAt <= now && c.LicensesLastSyncSuccessAt > a.ExecutedAt &&
                (a.Metadata == null || !EF.Functions.JsonExists(a.Metadata, "verification") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":null}""") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"pending"}}""") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"differs"}}"""))
            select new { a.Id, a.CustomerId, a.RenewalDate, a.PartnerCenterSubscriptionId, a.ExecutedAt, a.Metadata,
                a.ActionType, c.PartnerCenterId, c.LicensesLastSyncSuccessAt,
                CheckDeletion = a.ActionType == "cancel" && a.RenewalDate <= today &&
                    db.LicenseSubscriptions.Any(s => s.CustomerId == a.CustomerId && s.PartnerCenterSubscriptionId == a.PartnerCenterSubscriptionId &&
                        s.Status != null && s.Status.Trim().ToLower() == "deleted"),
                Superseded = completedLicenses.Any(later => later.CustomerId == a.CustomerId && later.Id != a.Id &&
                    later.PartnerCenterSubscriptionId!.ToLower() == a.PartnerCenterSubscriptionId!.ToLower() && later.ExecutedAt >= a.ExecutedAt)
            }).ToArrayAsync(token);

        var reads = 0;
        // A failed attempt also takes a turn. New completions join behind older outstanding reads.
        var queue = from a in candidates
                    let previous = LicenseCommerceService.VerificationData(a.Metadata).Check
                    where previous?.State is null or "pending" or "differs"
                    where a.RenewalDate == null || a.RenewalDate >= today || a.Superseded || a.CheckDeletion ||
                        (a.ActionType != "cancel" && previous?.State != "differs")
                    orderby previous?.ReadAt ?? a.ExecutedAt, a.Id
                    select a;
        foreach (var key in queue)
        {
            // Keep the provider call and pacing outside the transaction. Recheck the target and
            // the sync under lock before using the answer, even when suspension raced the read.
            SubscriptionDetails? details = null;
            string? failure = null;
            var readAt = now;
            if (!key.Superseded && !key.CheckDeletion && key.RenewalDate >= today &&
                Guid.TryParse(key.PartnerCenterSubscriptionId, out var id) && id != Guid.Empty)
            {
                if (reads >= 50) continue;
                if (reads++ > 0) await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                try
                {
                    readAt = Now;
                    details = await refresh.ReadForVerificationAsync(key.CustomerId, adapter.Value, key.PartnerCenterId, id, token);
                    if (details == null) continue;
                }
                catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests) { return; }
                catch (Exception ex) when (ex is InvalidOperationException || PartnerCenterFailure.Is(ex, token))
                {
                    failure = ex is PartnerCenterApiException { StatusCode: HttpStatusCode.Conflict }
                        ? "Renewal is in progress. Check again tomorrow." : "The end of term could not be read. Check Partner Center.";
                }
            }

            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {key.CustomerId} FOR NO KEY UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (customer?.Status != "active" || !customer.LicensesSyncEnabled || !customer.AllowedModules.Contains("licenses") ||
                customer.LicensesLastSyncSuccessAt is not { } sync || !RenewalWorkflow.Fresh(sync, Now)) continue;
            var action = await db.LicenseCommerceActions.FromSql($"""
                SELECT * FROM license_commerce_actions WHERE id = {key.Id} AND customer_id = {key.CustomerId}
                AND status = 'executed' FOR UPDATE
                """).SingleOrDefaultAsync(token);
            if (action?.ExecutedAt is not { } completed || sync <= completed || completed != key.ExecutedAt ||
                customer.PartnerCenterId != key.PartnerCenterId || action.PartnerCenterSubscriptionId != key.PartnerCenterSubscriptionId ||
                action.RenewalDate != key.RenewalDate || (action.RenewalDate != null && sync != key.LicensesLastSyncSuccessAt)) continue;
            var (total, check) = LicenseCommerceService.VerificationData(action.Metadata);
            var previous = check?.State;
            if (previous is not (null or "pending" or "differs")) continue;
            var expected = total ?? action.RequestedQuantity;
            // Completion holds FOR SHARE on the customer. Recheck after taking the conflicting
            // lock, so another request cannot finish between this check and the audit.
            var superseded = await completedLicenses.AnyAsync(later => later.CustomerId == key.CustomerId && later.Id != key.Id &&
                later.PartnerCenterSubscriptionId!.ToLower() == action.PartnerCenterSubscriptionId!.ToLower() &&
                later.ExecutedAt >= completed, token);
            var item = await db.LicenseSubscriptions.AsNoTracking().SingleOrDefaultAsync(s =>
                s.CustomerId == key.CustomerId && s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId, token);
            LicenseVerification result;
            if (superseded)
                result = new("uncheckable", sync, Reason: "Another request was completed for this subscription. Check its history in Partner Center.");
            else if (action.ActionType == "change_quantity" && expected == null)
                result = new("uncheckable", sync, Reason: "The original seat total was not recorded.");
            else if (action.RenewalDate == null)
                result = Immediate(action.ActionType, expected, item, completed, sync);
            else if (action.ActionType == "cancel" && action.RenewalDate <= DateOnly.FromDateTime(sync.UtcDateTime) &&
                item != null && string.Equals(item.Status?.Trim(), "deleted", StringComparison.OrdinalIgnoreCase) &&
                DateOnly.FromDateTime(item.LastSeenAt.UtcDateTime) >= action.RenewalDate)
                result = Compare(true, "Deleted", null, completed, sync);
            else if (action.RenewalDate < today || key.CheckDeletion)
            {
                // A later sync can still establish deletion. Never inspect a new term's instructions.
                if (action.ActionType == "cancel") continue;
                result = new("uncheckable", sync, Reason: "The requested term has ended. Check the subscription history in Partner Center.");
            }
            else if (failure != null)
                result = new("pending", readAt, Reason: failure, ExpectedTotal: expected);
            else if (item == null || details == null)
                result = new("uncheckable", sync, Reason: "The subscription could not be identified.");
            else
                result = Scheduled(action, expected, item, details, completed, readAt);

            if (result == check) continue;
            if (JsonNode.Parse(action.Metadata ?? "{}") is not JsonObject metadata) continue;
            metadata["verification"] = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
            action.Metadata = metadata.ToJsonString();
            if (result.State == previous)
                await db.SaveChangesAsync(token);
            else
                await audit.WriteAsync(key.CustomerId, null, "licenses.commerce_action.verified", "license_commerce_action",
                    key.Id, "success", new { previous, result.State, result.ReadAt }, token);
            await tx.CommitAsync(token);
        }
    }

    internal static LicenseVerification Immediate(string type, long? expected, LicenseSubscription? item,
        DateTimeOffset completed, DateTimeOffset sync)
    {
        var status = item?.Status?.Trim().ToLowerInvariant();
        var matches = type switch
        {
            "cancel" => status == "deleted",
            "suspend" => status == "suspended",
            "reactivate" => status == "active",
            "change_quantity" => expected > 0 && item?.Quantity == expected && !LicenseRequestPolicy.IsNoLongerListed(status),
            _ => false
        };
        var observed = status switch
        {
            "not_returned" => "No longer listed",
            "deleted" => "Deleted",
            _ when type == "change_quantity" && item?.Quantity is int seats => $"{seats} seats",
            "active" => "Active",
            "suspended" => "Suspended",
            _ => "Unknown"
        };
        if (type == "cancel" && status == "not_returned")
            return new(sync >= completed.AddHours(26) ? "uncheckable" : "pending", sync, observed,
                "The subscription is missing from the list. Check for deletion in Partner Center.");
        return Compare(matches, observed, expected, completed, sync);
    }

    internal static LicenseVerification Scheduled(LicenseCommerceAction action, long? expected, LicenseSubscription item,
        SubscriptionDetails details, DateTimeOffset completed, DateTimeOffset readAt)
    {
        var term = details.EndOfTerm;
        var observed = term.State switch
        {
            "cancel" => "Cancels at term end",
            "renew" => "Renews",
            "extended" => "Extended service term",
            "change" => $"Renews with {term.Quantity} seats",
            _ when details.AutoRenewOff => "Auto-renew off, cancellation not confirmed",
            _ => "Unknown"
        };
        // The next term on a subscription that has already rolled over is not the term that staff scheduled.
        var end = SubscriptionDates.Read(item.RawPayload, item.CommitmentEndAt).TermEnd;
        static DateOnly Day(DateTimeOffset date) => DateOnly.FromDateTime(date.UtcDateTime);
        var target = action.RenewalDate!.Value;
        var lastDay = target.AddDays(-1);
        var sameTerm = !LicenseRequestPolicy.IsNoLongerListed(item.Status) && end != null && Day(end.Value) == lastDay &&
            (details.CommitmentStart == null || details.CommitmentStart == action.RenewalCommitmentStart) &&
            (details.CommitmentEnd == null || Day(details.CommitmentEnd.Value) == lastDay) &&
            (term.EffectiveDate is { } effective ? Day(effective) == lastDay || Day(effective) == target :
                details.CommitmentEnd != null && Day(readAt) < target);
        if (action.ActionType == "cancel" && term.State == "unknown" && details.AutoRenewOff)
            return new("differs", readAt, observed, "Check for an explicit cancellation in Partner Center.");
        if (term.State == "unknown")
            return new("pending", readAt, observed, "The scheduled action is unclear. Check Partner Center.", expected);
        if (!sameTerm)
            return new("pending", readAt, observed, "The requested term could not be matched. Check Partner Center.", expected);
        if (action.ActionType == "cancel" && term.State == "cancel" && readAt < completed.AddHours(26))
            return new("pending", readAt, observed, "Microsoft may switch this to a paid extended term within 24 hours. STYRIMP checks again after 26 hours.");
        var seatsOnly = term.MatchesSubscription(item);
        var matches = action.ActionType == "cancel" ? term.State == "cancel" :
            term.State == "change" && expected > 0 && term.Quantity == expected && seatsOnly;
        return Compare(matches, observed, expected, completed, readAt,
            seatsOnly ? null : "Check the scheduled product, term and billing cycle in Partner Center.");
    }

    private static LicenseVerification Compare(bool matches, string observed, long? expected,
        DateTimeOffset completed, DateTimeOffset readAt, string? reason = null)
    {
        var state = matches ? "confirmed" : readAt >= completed.AddHours(26) ? "differs" : "pending";
        return new(state, readAt, observed, reason ?? state switch
        {
            "confirmed" => "Partner Center reported the requested change.",
            "differs" => "Check the change in Partner Center.",
            _ => "The requested change has not appeared yet."
        }, expected);
    }
}

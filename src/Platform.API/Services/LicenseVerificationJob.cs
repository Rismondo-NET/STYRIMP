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
        var today = SubscriptionDates.LocalDate(now);
        var completedLicenses = LicenseRequestPolicy.AzureRequests(db.LicenseCommerceActions, false)
            .Where(a => a.Status == "executed" && a.ExecutedAt != null && a.PartnerCenterSubscriptionId != null);
        const string differs = """{"verification":{"state":"differs"}}""";
        var candidates = await (from a in completedLicenses
            join c in db.Customers on a.CustomerId equals c.Id
            where (a.ActionType == "change_quantity" || a.ActionType == "cancel" || a.ActionType == "suspend" || a.ActionType == "reactivate") &&
                c.Status == "active" && c.LicensesSyncEnabled && c.AllowedModules.Contains("licenses") &&
                c.LicensesLastSyncSuccessAt >= oldest && c.LicensesLastSyncSuccessAt <= now && c.LicensesLastSyncSuccessAt > a.ExecutedAt &&
                (a.Metadata == null || !EF.Functions.JsonExists(a.Metadata, "verification") ||
                    EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"pending"}}""") ||
                    (EF.Functions.JsonContains(a.Metadata, differs) && (a.RenewalDate == null || a.RenewalDate >= today) &&
                     !completedLicenses.Any(later => later.CustomerId == a.CustomerId &&
                         later.PartnerCenterSubscriptionId == a.PartnerCenterSubscriptionId && later.ExecutedAt > a.ExecutedAt)))
            orderby a.RenewalDate != null, a.Metadata != null && EF.Functions.JsonContains(a.Metadata, differs),
                a.Metadata != null && EF.Functions.JsonExists(a.Metadata, "verification"), a.ExecutedAt, a.Id
            select new { a.Id, a.CustomerId, a.RenewalDate, a.PartnerCenterSubscriptionId, a.ExecutedAt,
                c.PartnerCenterId, c.LicensesLastSyncSuccessAt }).ToArrayAsync(token);

        var reads = 0;
        foreach (var key in candidates)
        {
            // Keep the provider call and pacing outside the transaction. Recheck the target and
            // the sync under lock before using the answer, even when suspension raced the read.
            SubscriptionDetails? details = null;
            string? failure = null;
            if (key.RenewalDate != null && Guid.TryParse(key.PartnerCenterSubscriptionId, out var id) && id != Guid.Empty)
            {
                if (reads >= 50) break;
                if (reads++ > 0) await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                try
                {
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
            var customer = await db.Customers.FromSql($"SELECT * FROM customers WHERE id = {key.CustomerId} FOR SHARE")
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
            var metadata = JsonNode.Parse(action.Metadata ?? "{}")?.AsObject() ?? new JsonObject();
            var previous = metadata["verification"]?["state"]?.GetValue<string>();
            if (previous is not (null or "pending" or "differs")) continue;
            var expected = metadata["expectedTotal"]?.GetValue<long>() ?? action.RequestedQuantity;
            var item = await db.LicenseSubscriptions.AsNoTracking().SingleOrDefaultAsync(s =>
                s.CustomerId == key.CustomerId && s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId, token);
            LicenseVerification result;
            if (action.ActionType == "change_quantity" && expected == null)
                result = new("uncheckable", sync, Reason: "The original seat total was not recorded.");
            else if (action.RenewalDate == null)
                result = Immediate(action.ActionType, expected, item, completed, sync);
            else if (item == null || (details == null && failure == null))
                result = new("uncheckable", sync, Reason: "The subscription could not be identified.");
            else
                result = Scheduled(action, expected, item, details, completed, Now, failure);

            // A correction can clear the warning. A later inconclusive read cannot.
            if (result.State == previous || previous == "differs" && result.State != "confirmed") continue;
            metadata["verification"] = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
            action.Metadata = metadata.ToJsonString();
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
            "cancel" => LicenseRequestPolicy.IsNoLongerListed(status),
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
        return Compare(matches, observed, expected, completed, sync);
    }

    internal static LicenseVerification Scheduled(LicenseCommerceAction action, long? expected, LicenseSubscription item,
        SubscriptionDetails? details, DateTimeOffset completed, DateTimeOffset readAt, string? failure = null)
    {
        var term = details?.EndOfTerm ?? EndOfTerm.Unknown;
        var observed = term.State switch
        {
            "cancel" => "Cancels at term end",
            "renew" => "Renews",
            "extended" => "Extended service term",
            "change" => $"Renews with {term.Quantity} seats",
            _ when details?.AutoRenewOff == true => "Auto-renew off, cancellation not confirmed",
            _ => "Unknown"
        };
        // The next term on a subscription that has already rolled over is not the term that staff scheduled.
        var end = SubscriptionDates.Read(item.RawPayload, item.CommitmentEndAt).TermEnd;
        var sameTerm = !LicenseRequestPolicy.IsNoLongerListed(item.Status) && end.HasValue && SubscriptionDates.LocalDate(end.Value.AddDays(1)) == action.RenewalDate &&
            (term.EffectiveDate == null || SubscriptionDates.LocalDate(term.EffectiveDate.Value) == action.RenewalDate);
        var matches = sameTerm && (action.ActionType == "cancel" ? term.State == "cancel" :
            term.State == "change" && expected > 0 && term.Quantity == expected);
        if (!matches && action.ActionType == "cancel" && details?.AutoRenewOff == true && term.State == "unknown")
            return new("differs", readAt, observed, "Check for an explicit cancellation in Partner Center.");
        return Compare(matches, observed, expected, completed, readAt, failure ??
            (sameTerm ? null : "The requested term could not be matched. Check Partner Center."));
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

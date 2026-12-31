using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Models;

namespace Platform.Core.Modules.Customers;

// Assigned seats that staff read in the Microsoft 365 admin center and typed in. STYRIMP never reads them
// itself, so they only warn. They live in the request metadata and only partner console routes return them.
public sealed partial class LicenseCommerceService
{
    public const int MaxAssignedSeats = 1_000_000;
    private static readonly TimeSpan ReadingClockTolerance = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadingOutdatedAfter = TimeSpan.FromDays(7);

    private sealed record AssignedSeatsEntry(int Seats, DateTimeOffset ReadAt, DateTimeOffset EnteredAt,
        Guid EnteredByUserId, string EnteredByName);

    private static bool SeesAssignedSeats(AuthenticatedUserContext actor) => actor.StaffRoute && LicenseRequestPolicy.IsAdmin(actor);

    private static void CheckReading(int? seats, DateTimeOffset? readAt, DateTimeOffset now)
    {
        if (seats is null)
            throw new LicenseRequestRejectedException("Enter the number of assigned seats or remove the reading time.");
        if (seats is < 0 or > MaxAssignedSeats)
            throw new LicenseRequestRejectedException("Enter assigned seats as a whole number from 0 to 1.000.000.");
        if (readAt is not { } read)
            throw new LicenseRequestRejectedException("Enter when you read the assigned seats.");
        if (read > now + ReadingClockTolerance)
            throw new LicenseRequestRejectedException("The reading time is in the future. Check the date and time.");
    }

    private static long? RequestedTotal(LicenseCommerceAction action, RequestMetadata data) =>
        (data.ExpectedTotal ?? action.RequestedQuantity ?? (long?)action.RenewalSeats + action.RequestedSeatDelta) is > 0 and var total
            ? total : null;

    /// <summary>Older rows lack the marker, so the recorded starting point or today's purchased seats decide.</summary>
    private static bool IsSeatReduction(LicenseCommerceAction action, RequestMetadata data, int? purchased)
    {
        if (action.ActionType != "change_quantity" || data.Unreadable || data.AzureSubscription) return false;
        if (data.AssignedSeats != null || data.SeatReduction == true || action.RenewalDate != null ||
            action.RequestedSeatDelta < 0) return true;
        if (action.RequestedSeatDelta > 0 || RequestedTotal(action, data) is not { } total) return false;
        return data.RequestedChange?.Before?.Seats is { } before ? before > total : purchased > total;
    }

    private async Task<string> ActorNameAsync(AuthenticatedUserContext actor, CancellationToken token) =>
        await dbContext.Users.Where(u => u.Id == actor.UserId).Select(u => u.DisplayName).SingleAsync(token);

    private Task WriteReadingAuditAsync(LicenseCommerceAction action, AuthenticatedUserContext actor,
        AssignedSeatsEntry? current, AssignedSeatsEntry? previous, long? requestedTotal, CancellationToken token) =>
        auditService.WriteAsync(action.CustomerId, actor.UserId,
            current != null ? "licenses.commerce_action.seats_recorded" : "licenses.commerce_action.seats_removed",
            "license_commerce_action", action.Id, "success", new
            {
                assignedSeats = current?.Seats, readAt = current?.ReadAt,
                previousAssignedSeats = previous?.Seats, previousReadAt = previous?.ReadAt, requestedTotal
            }, token);

    public async Task<LicenseCommerceActionSummary> SetAssignedSeatsAsync(Guid customerId, Guid actionId,
        AuthenticatedUserContext actor, int? seats, DateTimeOffset? readAt, DateTimeOffset? expectedEnteredAt,
        CancellationToken token)
    {
        if (!SeesAssignedSeats(actor))
            throw new LicenseRequestRejectedException("Only a partner administrator can enter assigned seats.", isForbidden: true);

        await using var tx = await dbContext.Database.BeginTransactionAsync(token);
        // Customer before request, the same order as decisions. The sync rewrites request metadata under the customer lock.
        var customer = await LockActiveCustomerAsync(customerId, token);
        var locked = dbContext.LicenseCommerceActions.FromSql($"""
            SELECT * FROM license_commerce_actions WHERE customer_id = {customerId} AND id = {actionId} FOR UPDATE
            """);
        var action = await LicenseRequestPolicy.AzureRequests(locked, false).SingleOrDefaultAsync(token)
            ?? throw new KeyNotFoundException();
        var data = RequestMetadata.ForDisplay(action.Metadata);
        var open = LicenseRequestPolicy.WaitingStates.Contains(action.Status) || action.Status is "approved" or "renewal_approved";
        if (!open || data.Unreadable)
            throw new RequestConflictException(action.Status,
                "Assigned seats can only be changed while the request is open. Reload the list.");
        var previous = data.AssignedSeats;
        if (previous?.EnteredAt.UtcTicks / 10 != expectedEnteredAt?.UtcTicks / 10)
            throw new RequestConflictException(action.Status,
                "Somebody else changed the assigned seats. Check the entry and try again.");
        var purchased = await dbContext.LicenseSubscriptions.Where(s => s.CustomerId == customerId &&
                s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId)
            .Select(s => s.Quantity).FirstOrDefaultAsync(token);
        if (!IsSeatReduction(action, data, purchased))
            throw new LicenseRequestRejectedException("Assigned seats can be entered for a seat reduction only.");

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        AssignedSeatsEntry? entry = null;
        if (seats != null || readAt != null)
        {
            CheckReading(seats, readAt, now);
            entry = new(seats!.Value, readAt!.Value.ToUniversalTime(), now, actor.UserId, await ActorNameAsync(actor, token));
        }
        if (entry != null || previous != null)
        {
            data.AssignedSeats = entry;
            // Removing the entry must not turn a reduction back into an unknown request.
            data.SeatReduction = true;
            action.Metadata = JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
            // UpdatedAt stays: the request itself did not change, and customers and API clients see that time.
            await WriteReadingAuditAsync(action, actor, entry, previous, RequestedTotal(action, data), token);
        }

        var creator = await CreatorAsync(action, token);
        var title = await dbContext.LicenseSubscriptions.Where(s => s.CustomerId == customerId &&
                s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId)
            .Select(s => s.FriendlyName).FirstOrDefaultAsync(token);
        var summary = ToSummary<LicenseCommerceActionSummary>(action, actor, creator, customer.AllowedModules, title);
        await AddSeatEvidenceAsync([(action, summary)], actor, token);
        await tx.CommitAsync(token);
        return summary;
    }

    /// <summary>Adds the reading and the numbers beside it to the reductions a partner administrator reads in the console.</summary>
    private async Task AddSeatEvidenceAsync(IEnumerable<(LicenseCommerceAction Action, LicenseCommerceActionSummary Summary)> rows,
        AuthenticatedUserContext actor, CancellationToken token)
    {
        if (!SeesAssignedSeats(actor)) return;
        var changes = rows.Where(r => r.Action.ActionType == "change_quantity").ToArray();
        if (changes.Length == 0) return;
        var customers = changes.Select(r => r.Action.CustomerId).Distinct().ToArray();
        var subscriptions = changes.Select(r => r.Action.PartnerCenterSubscriptionId).Distinct().ToArray();
        var purchasedSeats = (await dbContext.LicenseSubscriptions.AsNoTracking()
                .Where(s => customers.Contains(s.CustomerId) && subscriptions.Contains(s.PartnerCenterSubscriptionId))
                .Select(s => new { s.CustomerId, s.PartnerCenterSubscriptionId, s.Quantity }).ToArrayAsync(token))
            .ToLookup(s => (s.CustomerId, (string?)s.PartnerCenterSubscriptionId), s => s.Quantity);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        foreach (var (action, summary) in changes)
        {
            var data = RequestMetadata.ForDisplay(action.Metadata);
            var purchased = purchasedSeats[(action.CustomerId, action.PartnerCenterSubscriptionId)].FirstOrDefault();
            if (!IsSeatReduction(action, data, purchased)) continue;
            var total = RequestedTotal(action, data);
            var reading = data.AssignedSeats;
            summary.SeatEvidence = new(purchased, total,
                reading == null ? null : new(reading.Seats, reading.ReadAt, reading.EnteredAt, reading.EnteredByName,
                    now - reading.ReadAt > ReadingOutdatedAfter),
                total < reading?.Seats,
                LicenseRequestPolicy.WaitingStates.Contains(action.Status) || action.Status is "approved" or "renewal_approved");
        }
    }
}

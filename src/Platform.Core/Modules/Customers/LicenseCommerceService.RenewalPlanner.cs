using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

public sealed partial class LicenseCommerceService
{
    private async Task<Dictionary<string, int?>?> LastMonthAsync(Guid customerId, DateTimeOffset now, CancellationToken token)
    {
        var today = SubscriptionDates.LocalDate(now);
        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var reading = await dbContext.LicenseSeatObservations.AsNoTracking()
            .SingleOrDefaultAsync(s => s.CustomerId == customerId && s.Month == month, token);
        if (reading == null) return null;
        var day = SubscriptionDates.LocalDate(reading.ReadAt);
        if (day < month || day >= month.AddMonths(1)) return null;

        // Only complete inventory syncs persist observations. Departed rows retain earlier runs,
        // but their zero is not a reading for this subscription at the time of the snapshot.
        var rows = StoredSeat.Read(reading.FormatVersion, reading.Rows);
        var comparer = PartnerCenterAdapter.SubscriptionIdComparer.Instance;
        if (rows == null || rows.Any(r => string.IsNullOrWhiteSpace(r.SubscriptionId)) ||
            rows.DistinctBy(r => r.SubscriptionId.Trim(), comparer).Count() != rows.Length) return null;
        return rows.Where(r => !r.Departed && r.Quantity >= 0)
            .ToDictionary(r => r.SubscriptionId.Trim(), r => r.Quantity, comparer);
    }

    // Use the same evidence in the list and after the request handler has locked the subscription.
    private static (bool Stale, string? Issue) CheckRenewal(LicenseSubscription item, DateTimeOffset? sync,
        DateTimeOffset now, string partnerId, string tenantId)
    {
        var stale = !RenewalWorkflow.Fresh(sync, now) || item.LastSeenAt != sync;
        if (!SubscriptionDates.TryCommitment(item, out var start, out var end) || start == null || end == null)
            return (stale, "Sync licenses to confirm the term dates.");

        const string mismatch = "Check the subscription and offer IDs in Partner Center, then sync licenses.";
        if (item.OfferId == null || SeatKey(item) == null) return (stale, mismatch);
        // TryCommitment validated the object. SeatKey covers product and every SKU ID shape.
        using var document = JsonDocument.Parse(item.RawPayload!);
        var root = document.RootElement;
        static bool Matches(JsonElement source, string name, string? expected, IEqualityComparer<string>? comparer = null) =>
            !source.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null ||
            field.ValueKind == JsonValueKind.String && (comparer ?? StringComparer.OrdinalIgnoreCase).Equals(field.GetString()?.Trim(), expected);
        if (!Matches(root, "id", item.PartnerCenterSubscriptionId, PartnerCenterAdapter.SubscriptionIdComparer.Instance) ||
            !Matches(root, "customerId", partnerId) ||
            !Matches(root, "tenantId", tenantId) || !Matches(root, "skuPartNumber", item.SkuPartNumber) ||
            (root.TryGetProperty("offerId", out var offer) && offer.ValueKind == JsonValueKind.Object
                ? !Matches(offer, "value", item.OfferId) : !Matches(root, "offerId", item.OfferId)))
            return (stale, mismatch);
        return (stale, stale ? "Sync licenses before planning a renewal." : null);
    }
}

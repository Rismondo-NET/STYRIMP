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
        if (rows == null || rows.Any(r => string.IsNullOrWhiteSpace(r.SubscriptionId)) ||
            rows.DistinctBy(r => r.SubscriptionId.Trim(), StringComparer.OrdinalIgnoreCase).Count() != rows.Length) return null;
        return rows.Where(r => !r.Departed && r.Quantity >= 0)
            .ToDictionary(r => r.SubscriptionId, r => r.Quantity, StringComparer.OrdinalIgnoreCase);
    }

    private static string? PlanningIssue(LicenseSubscription item, string customerStatus)
    {
        if (customerStatus != "active") return "Requests are unavailable for a suspended customer.";
        if (!SubscriptionDates.TryCommitment(item, out var start, out var end) || start == null || end == null)
            return "Sync licenses to confirm the term dates.";
        const string mismatch = "Check the subscription and offer IDs in Partner Center, then sync licenses.";
        if (item.RawPayload == null || item.OfferId?.Split(':', StringSplitOptions.TrimEntries) is not [var product, var sku, ..] ||
            string.IsNullOrEmpty(product) || string.IsNullOrEmpty(sku) ||
            item.SkuId != null && !string.Equals(item.SkuId.Trim(), sku, StringComparison.OrdinalIgnoreCase)) return mismatch;

        // TryCommitment has already validated the JSON. Check all ID shapes accepted by the list
        // adapter, including a second SKU field that lost precedence during import.
        using var document = JsonDocument.Parse(item.RawPayload);
        var root = document.RootElement;
        static bool Matches(JsonElement source, string name, string expected) =>
            !source.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.String &&
                string.Equals(field.GetString()?.Trim(), expected, StringComparison.OrdinalIgnoreCase);
        bool SkuMatches(JsonElement source) => !source.TryGetProperty("sku", out var nested) ||
            nested.ValueKind == JsonValueKind.Object && Matches(nested, "id", sku);
        if (!Matches(root, "id", item.PartnerCenterSubscriptionId) || !Matches(root, "productId", product) ||
            !Matches(root, "skuId", sku) || !SkuMatches(root)) return mismatch;
        if (root.TryGetProperty("offerId", out var offer) && !(offer.ValueKind == JsonValueKind.Object
            ? Matches(offer, "value", item.OfferId) && SkuMatches(offer) : Matches(root, "offerId", item.OfferId))) return mismatch;
        return null;
    }
}

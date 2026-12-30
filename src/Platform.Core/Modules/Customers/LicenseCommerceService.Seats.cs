using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Platform.Core.Entities;

namespace Platform.Core.Modules.Customers;

public sealed partial class LicenseCommerceService
{
    // Match the catalogue's numeric SKU normalization. An ambiguous offer is never a match.
    private static string? SeatKey(LicenseSubscription item)
    {
        static string Normalize(string value) => value.All(char.IsAsciiDigit) && value.Length != 0
            ? value.TrimStart('0').PadLeft(1, '0') : value.ToUpperInvariant();

        string? product = null;
        var sku = item.SkuId?.Trim();
        if (!string.IsNullOrWhiteSpace(item.RawPayload))
        {
            try
            {
                using var doc = JsonDocument.Parse(item.RawPayload);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                if (doc.RootElement.TryGetProperty("productId", out var id) && id.ValueKind == JsonValueKind.String)
                    product = id.GetString()?.Trim();
            }
            catch (JsonException) { return null; }
        }
        if (item.OfferId?.Split(':', StringSplitOptions.TrimEntries) is [var p, var s, ..])
        {
            if (product != null && !product.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                sku != null && Normalize(sku) != Normalize(s)) return null;
            product = p;
            sku = s;
        }
        return string.IsNullOrWhiteSpace(product) || string.IsNullOrWhiteSpace(sku) ||
            product.Contains(':') || sku.Contains(':') ? null : $"{product}:{sku}";
    }

    private async Task<bool> RecordSeatsAsync(Customer customer, DateTimeOffset readAt,
        IEnumerable<LicenseSubscription> subscriptions, IDbContextTransaction transaction, CancellationToken token)
    {
        // Keep the inventory transaction usable even if PostgreSQL rejects the history write.
        const string point = "seat_history";
        await transaction.CreateSavepointAsync(point, token);
        try
        {
            var rows = subscriptions.Select(s => new SeatSubscription(customer.Id, s.PartnerCenterSubscriptionId,
                SeatKey(s), s.FriendlyName, s.Quantity, s.Status, s.TermDuration, s.IsAzurePlan,
                LicenseRequestPolicy.IsUsageBased(s))).ToArray();
            var observation = new SeatObservation(customer.Id, readAt, true, rows);
            observation.Validate(customer.Id);
            var month = observation.Month;
            var json = JsonSerializer.Serialize(rows.Where(r => r.Counts)
                .Select(r => new StoredSeat(r.SubscriptionId, r.SkuKey, r.Name, r.Quantity)));
            // PostgreSQL 18 exposes OLD on upsert. Distinguish an insert from refresh, stale read or clock skew.
            var outcome = await dbContext.Database.SqlQuery<int>($"""
                WITH clock AS (
                    SELECT {readAt} BETWEEN now() - interval '1 hour' AND now() + interval '1 hour' AS valid
                ), saved AS (
                    INSERT INTO license_seat_observations AS history (customer_id, month, read_at, rows, format_version)
                    SELECT {customer.Id}, {month}, {readAt}, {json}::jsonb, 1 FROM clock WHERE valid
                    ON CONFLICT (customer_id, month) DO UPDATE
                    SET read_at = excluded.read_at, rows = excluded.rows, format_version = excluded.format_version
                    WHERE history.read_at < excluded.read_at OR history.read_at > now() + interval '1 hour'
                    RETURNING old.customer_id IS NULL AS inserted
                )
                SELECT CASE WHEN NOT valid THEN -1 WHEN (SELECT inserted FROM saved) THEN 1 ELSE 0 END AS "Value" FROM clock
                """).ToListAsync(token);
            if (outcome.Single() < 0) throw new InvalidOperationException("Seat reading outside database clock tolerance.");
            if (outcome.Single() == 0) return false;
            // The previous month on file anchors retention if both clocks jump. Without a
            // second reading in the window, preserve the entire previous history.
            var oldest = month.AddMonths(-23);
            await dbContext.Database.ExecuteSqlAsync($"""
                DELETE FROM license_seat_observations WHERE customer_id = {customer.Id} AND month < (
                    SELECT max(month) - interval '22 months' FROM license_seat_observations
                    WHERE customer_id = {customer.Id} AND month >= {oldest} AND month < {month}
                )
                """, token);
            return true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            await transaction.RollbackToSavepointAsync(point, token);
            logger.LogWarning("Seat history could not be saved for customer {CustomerId} ({Type}).", customer.Id, ex.GetType().Name);
            customer.LicensesLastSyncError = "Subscriptions synced, but seat history could not be saved. Try syncing again.";
            return false;
        }
        finally
        {
            await transaction.ReleaseSavepointAsync(point, token);
        }
    }
}

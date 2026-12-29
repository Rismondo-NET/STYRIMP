using System.Text.Json;

namespace Platform.Core.Modules.Customers;

public sealed record SeatWindow(int Quantity, DateTimeOffset Until);
public sealed record RefundableQuantity(int Total, IReadOnlyList<SeatWindow> Windows);

public sealed partial class PartnerCenterAdapter
{
    public async Task<RefundableQuantity?> GetRefundableQuantityAsync(
        string customerId, Guid subscriptionId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(customerId, out var tenantId) || tenantId == Guid.Empty || subscriptionId == Guid.Empty)
            throw new PartnerCenterApiException("The subscription could not be identified.", null);

        var response = await SendGetAsync($"/customers/{tenantId:D}/subscriptions/{subscriptionId:D}", cancellationToken: cancellationToken);
        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !Guid.TryParse(ReadId(root, "id"), out var id) || id != subscriptionId
            || !root.TryGetProperty("refundableQuantity", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("totalQuantity", out var count) || count.ValueKind != JsonValueKind.Number
            || !count.TryGetInt32(out var total) || total < 0)
            return null;

        var seats = ReadOptionalInt32(root, "quantity");
        if (root.TryGetProperty("quantity", out _) && (seats is null || total > seats))
            return null;

        if (!data.TryGetProperty("details", out var details) || details.ValueKind == JsonValueKind.Null)
            return new(total, []);
        if (details.ValueKind != JsonValueKind.Array) return null;

        var windows = new List<SeatWindow>();
        var now = DateTimeOffset.UtcNow;
        long remaining = 0;
        foreach (var detail in details.EnumerateArray())
        {
            if (detail.ValueKind != JsonValueKind.Object
                || !detail.TryGetProperty("quantity", out var value) || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt32(out var quantity) || quantity <= 0
                || !detail.TryGetProperty("allowedUntilDateTime", out var date) || date.ValueKind != JsonValueKind.String
                || !date.TryGetDateTimeOffset(out var until) || until.Year is 1 or 9999
                || date.GetString() is not { Length: >= 17 } timestamp
                || !(timestamp.EndsWith('Z') || timestamp[^6] is '+' or '-'))
                return null;
            if (until > now) remaining += quantity;
            if (remaining > (seats ?? int.MaxValue)) return null;
            windows.Add(new(quantity, until.ToUniversalTime()));
        }
        return new(total, windows);
    }
}

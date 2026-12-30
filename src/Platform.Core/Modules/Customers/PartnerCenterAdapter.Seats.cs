using System.Text.Json;

namespace Platform.Core.Modules.Customers;

public sealed record SeatWindow(int Quantity, DateTimeOffset Until);
public sealed record RefundableQuantity(int Total, IReadOnlyList<SeatWindow> Windows);

public sealed record SubscriptionDetails(RefundableQuantity? Seats, EndOfTerm EndOfTerm, bool AutoRenewOff = false);
public sealed record EndOfTerm(string State, int? Quantity = null, DateTimeOffset? EffectiveDate = null)
{
    public static readonly EndOfTerm Unknown = new("unknown");

    internal static EndOfTerm Read(JsonElement root)
    {
        root.TryGetProperty("autoRenewEnabled", out var automatic);
        if (automatic.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined))
            return Unknown;
        root.TryGetProperty("scheduledNextTermInstructions", out var next);
        if (!root.TryGetProperty("scheduledActions", out var actions) ||
            actions.ValueKind == JsonValueKind.Array && actions.GetArrayLength() == 0)
            return automatic.ValueKind == JsonValueKind.False ? Unknown : Changes(next, null);

        // Partner Center gives scheduledActions precedence over the legacy instructions.
        if (actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() != 1 ||
            actions[0] is not { ValueKind: JsonValueKind.Object } action ||
            !action.TryGetProperty("actionType", out var type) || type.ValueKind != JsonValueKind.String)
            return Unknown;
        foreach (var name in new[] { "scheduleType", "scheduledType" })
            if (action.TryGetProperty(name, out var schedule) &&
                (schedule.ValueKind != JsonValueKind.String || schedule.GetString() != "TermEnd")) return Unknown;
        var effective = SubscriptionDates.ReadDate(action, "effectiveDate");
        if (action.TryGetProperty("effectiveDate", out _) && effective is null or { Year: 9999 }) return Unknown;
        return type.GetString() switch
        {
            "Cancel" when automatic.ValueKind != JsonValueKind.True => new("cancel", null, effective),
            _ when automatic.ValueKind == JsonValueKind.False => Unknown,
            "RenewToExtendedServiceTerm" => new("extended", null, effective),
            "RenewToNewTerm" when action.TryGetProperty("instructions", out var instructions) => Changes(instructions, effective),
            "RenewToNewTerm" when next.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null => new("renew", null, effective),
            "RenewToNewTerm" => Changes(next, effective),
            _ => Unknown
        };
    }

    private static EndOfTerm Changes(JsonElement instructions, DateTimeOffset? effective) =>
        instructions.ValueKind == JsonValueKind.Object && instructions.TryGetProperty("quantity", out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var seats) && seats > 0
            ? new("change", seats, effective) : Unknown;
}

public sealed partial class PartnerCenterAdapter
{
    public async Task<SubscriptionDetails> GetSubscriptionDetailsAsync(
        string customerId, Guid subscriptionId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(customerId, out var tenantId) || tenantId == Guid.Empty || subscriptionId == Guid.Empty)
            throw new PartnerCenterApiException("The subscription could not be identified.", null);

        var response = await SendGetAsync($"/customers/{tenantId:D}/subscriptions/{subscriptionId:D}", cancellationToken: cancellationToken, maxAttempts: 1);
        using var document = JsonDocument.Parse(response.Body, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !Guid.TryParse(ReadId(root, "id"), out var id) || id != subscriptionId)
            return new(null, EndOfTerm.Unknown);
        return new(ReadSeats(root), EndOfTerm.Read(root), root.TryGetProperty("autoRenewEnabled", out var flag) && flag.ValueKind == JsonValueKind.False);
    }

    private static RefundableQuantity? ReadSeats(JsonElement root)
    {
        if (!root.TryGetProperty("refundableQuantity", out var data) || data.ValueKind != JsonValueKind.Object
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

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Platform.API.Routes;
using Platform.Core.Entities;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

internal sealed record WebhookResult(string? Error, bool Gone = false, TimeSpan? RetryAfter = null);

internal sealed class WebhookSender(IHttpClientFactory factory, WebhookStore store)
{
    internal static Uri? Address(string? input)
    {
        if (input is not { Length: > 0 and <= 2048 } || input.Any(char.IsControl) ||
            input.Contains('#') || input.Contains('\\') || !input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0) return null;
        var end = input.IndexOfAny(['/', '?'], 8);
        return FlytimpClient.Address(end < 0 ? input : input[..end]) == null ? null : uri;
    }

    // The provider may have accepted an unconfirmed change, although the audit records a failure.
    internal static string Result(AuditEvent item) => item.Result switch
    {
        "success" or "requested" => item.Result,
        "failure" or "failed" or "partial" => Unconfirmed(item.Detail) ? "unknown" : "failure",
        _ => "unknown"
    };

    private static bool Unconfirmed(string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return false;
        using var json = JsonDocument.Parse(detail);
        return Is(json.RootElement, "outcome") || Is(json.RootElement, "Step") ||
            Property(json.RootElement, "unknown") is { ValueKind: JsonValueKind.Number } count && count.GetInt32() > 0 ||
            Property(json.RootElement, "results") is { ValueKind: JsonValueKind.Array } rows &&
            rows.EnumerateArray().Any(row => Is(row, "Status"));

        static bool Is(JsonElement item, string name) =>
            Property(item, name) is { ValueKind: JsonValueKind.String } value && value.GetString() == "unconfirmed";
        static JsonElement? Property(JsonElement item, string name) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : null;
    }

    internal async Task<WebhookResult> Send(Webhook hook, Guid id, AuditEvent? item, ActivityAction? action, CancellationToken token)
    {
        Uri? url;
        byte[] secret;
        try
        {
            url = Address(store.Address(hook));
            secret = store.Secret(hook);
        }
        catch
        {
            // Usually a restored database with another encryption key. Nothing has left STYRIMP.
            return new("Nothing was sent. STYRIMP cannot read the saved address or signing secret. Restore the original encryption key, or enter the address again and rotate the secret.");
        }
        if (url == null || url.IdnHost != hook.Host) return new("Nothing was sent. Enter the receiver address again.");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var body = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, id, type = item?.Action ?? "test", occurredAt = item?.CreatedAt ?? now,
                customerId = item?.CustomerId, area = action?.Area ?? "test",
                result = item == null ? "success" : Result(item),
                message = action?.Message ?? "This is a test from STYRIMP."
            });
            var mac = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("webhook-id", id.ToString());
            request.Headers.Add("webhook-timestamp", timestamp);
            request.Headers.Add("webhook-signature", "v1," + Convert.ToBase64String(mac));
            using var client = factory.CreateClient("Webhooks");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) return new(null);
            var retry = response.Headers.RetryAfter;
            return new($"The receiver returned HTTP {(int)response.StatusCode}. Check its settings.",
                response.StatusCode == HttpStatusCode.Gone, retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return new("Delivery could not be confirmed. Check the address and signing secret."); }
    }
}

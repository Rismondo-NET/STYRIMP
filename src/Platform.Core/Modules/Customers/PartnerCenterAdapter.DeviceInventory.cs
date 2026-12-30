using System.Net;
using System.Text.Json;

namespace Platform.Core.Modules.Customers;

public sealed partial class PartnerCenterAdapter
{
    internal const int DevicePageLimit = 1000;

    public Task<IReadOnlyCollection<PartnerCenterDeviceBatchResult>> GetDeviceBatchesAsync(string customerId,
        CancellationToken cancellationToken = default, bool requireComplete = false) =>
        ReadDevicePagesAsync($"/customers/{Uri.EscapeDataString(customerId)}/deviceBatches",
            item => ParseDeviceBatch(item, requireComplete), requireComplete, cancellationToken);

    public Task<IReadOnlyCollection<PartnerCenterBatchDeviceResult>> GetBatchDevicesAsync(string customerId, string deviceBatchId,
        CancellationToken cancellationToken = default, bool requireComplete = false) =>
        ReadDevicePagesAsync($"/customers/{Uri.EscapeDataString(customerId)}/deviceBatches/{Uri.EscapeDataString(deviceBatchId)}/devices",
            ParseBatchDevice, requireComplete, cancellationToken);

    private static PartnerCenterApiException IncompleteDeviceList() =>
        new("Partner Center did not return a complete device inventory. Refresh devices and try again.", null);

    // Batch summaries may lag their members. Only moves use absence as proof for a write.
    private static int? DeviceCount(JsonElement element, string key, bool requireComplete)
    {
        if (!element.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        var count = ReadOptionalInt32(element, key);
        if (requireComplete && count is null or < 0) throw IncompleteDeviceList();
        return count;
    }

    private async Task<IReadOnlyCollection<T>> ReadDevicePagesAsync<T>(string path, Func<JsonElement, T?> parse,
        bool requireComplete, CancellationToken token) where T : class
    {
        var items = new List<T>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        int? expected = null;
        string? continuation = null;
        do
        {
            if (tokens.Count >= DevicePageLimit) throw IncompleteDeviceList();
            var response = await SendGetAsync(path, continuation, seekNext: continuation != null, cancellationToken: token);
            try
            {
                if (response.StatusCode != HttpStatusCode.OK || response.MultipleTokens) throw IncompleteDeviceList();
                using var document = JsonDocument.Parse(response.Body, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = document.RootElement;
                var page = root.GetProperty("items");
                var length = page.GetArrayLength();
                if (requireComplete && DeviceCount(root, "totalCount", true) is int count)
                {
                    // A count equal to the page length may be local to that page.
                    if (count < length) throw IncompleteDeviceList();
                    if (count > length)
                    {
                        expected ??= count;
                        if (expected != count) throw IncompleteDeviceList();
                    }
                }
                foreach (var item in page.EnumerateArray())
                {
                    if (ReadId(item, "id") is not { } id || !ids.Add(id)) throw IncompleteDeviceList();
                    items.Add(parse(item) ?? throw IncompleteDeviceList());
                }

                // Validate any next link against this resource. Only use its opaque
                // token, never its URL or arbitrary headers, for the next request.
                var next = NextPage(path, root, response.ContinuationToken, IncompleteDeviceList);
                if (length == 0 && (continuation != null || next != null)) throw IncompleteDeviceList();
                continuation = next?.Token;
                if (next != null && (continuation == null || !tokens.Add(continuation) || items.Count >= expected))
                    throw IncompleteDeviceList();
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw IncompleteDeviceList();
            }
        }
        while (continuation != null);

        if (expected.HasValue && items.Count != expected) throw IncompleteDeviceList();
        return items;
    }
}

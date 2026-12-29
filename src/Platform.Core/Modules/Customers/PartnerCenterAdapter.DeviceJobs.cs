using System.Net;
using System.Text.Json;

namespace Platform.Core.Modules.Customers;

public sealed record PartnerCenterJobDevice(string? DeviceId, string? SerialNumber, string? ProductKey,
    string Status, string? ErrorCode, string Raw);

public sealed record PartnerCenterJobResult(string Status, IReadOnlyList<PartnerCenterJobDevice> Devices, string? RetryAfter)
{
    public bool Finished => Status is "finished" or "finished_with_errors";
}

public sealed partial class PartnerCenterAdapter
{
    // Do not resolve a Location relative to a base URI or pass it to HttpClient. Even an absolute
    // Partner Center URL must name this exact customer, route and one opaque tracking segment.
    public static string? JobPath(string customerId, string? location)
    {
        if (string.IsNullOrWhiteSpace(location) || string.IsNullOrWhiteSpace(customerId) || customerId is "." or "..")
            return null;

        const string origin = "https://api.partnercenter.microsoft.com";
        if (location.StartsWith(origin + "/", StringComparison.OrdinalIgnoreCase))
            location = location[origin.Length..];
        if (location.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase))
            location = location[3..];

        var prefix = $"/customers/{Uri.EscapeDataString(customerId)}/batchJobStatus/";
        if (!location.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var id = location[prefix.Length..];
        return id.Length is > 0 and <= 256 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? prefix + id : null;
    }

    public async Task<PartnerCenterWriteResult> AssignDeviceProfileAsync(string customerId, string deviceId, string profileId,
        CancellationToken cancellationToken = default)
    {
        var result = await SendWriteAsync(HttpMethod.Patch, $"/customers/{Uri.EscapeDataString(customerId)}/DevicePolicyUpdates",
            new
            {
                Devices = new[] { new { Id = deviceId, Policies = new[] { new { Key = "o_o_b_e", Value = profileId } } } },
                Attributes = new { ObjectType = "DevicePolicyUpdateRequest" }
            }, cancellationToken);
        if ((int)result.StatusCode is >= 200 and < 300 &&
            (result.StatusCode != HttpStatusCode.Accepted || JobPath(customerId, result.Location) == null))
            throw new PartnerCenterApiException("The profile update could not be tracked.", result.Body, retryAfter: result.RetryAfter);
        return result;
    }

    public async Task<PartnerCenterJobResult> GetBatchJobStatusAsync(string customerId, string location,
        CancellationToken cancellationToken = default)
    {
        var path = JobPath(customerId, location)
            ?? throw new PartnerCenterApiException("The job tracking address is invalid.", null);
        // Each HTTP status read must consume exactly one durable poll attempt, including a 429.
        var response = await SendGetAsync(path, cancellationToken: cancellationToken, maxAttempts: 1);
        try
        {
            if (response.StatusCode != HttpStatusCode.OK) throw new FormatException();
            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            var status = ReadId(root, "status");
            if (status is not ("unknown" or "queued" or "processing" or "finished" or "finished_with_errors")
                || response.ContinuationToken != null) throw new FormatException();

            var finished = status is "finished" or "finished_with_errors";
            var devices = new List<PartnerCenterJobDevice>();
            if (root.TryGetProperty("devicesStatus", out var array))
            {
                foreach (var item in array.EnumerateArray())
                {
                    var state = ReadId(item, "status");
                    if (state is not ("in-progress" or "finished" or "finished_with_errors") ||
                        (finished && state == "in-progress")) throw new FormatException();
                    var id = Text(item, "deviceId");
                    var serial = Text(item, "serialNumber");
                    var key = Text(item, "productKey");
                    var code = item.TryGetProperty("errorCode", out var error) && error.ValueKind == JsonValueKind.Number
                        ? error.GetInt32().ToString() : Text(item, "errorCode");
                    var errorDescription = Text(item, "errorDescription");
                    if ((id == null && serial == null && key == null)
                        || (state == "finished" && errorDescription != null)
                        || (state == "finished" && code is not (null or "0"))) throw new FormatException();
                    devices.Add(new(id, serial, key, state, code, item.GetRawText()));
                }
            }

            if (finished && (devices.Count == 0 || (status == "finished_with_errors" && devices.All(d => d.Status == "finished"))))
                throw new FormatException();
            return new(status, devices, response.RetryAfter);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new PartnerCenterApiException("Partner Center returned an unreadable job status.", response.Body,
                retryAfter: response.RetryAfter);
        }

        static string? Text(JsonElement item, string key) =>
            !item.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null ? null :
            value.ValueKind == JsonValueKind.String ? ReadId(item, key) : throw new FormatException();
    }
}

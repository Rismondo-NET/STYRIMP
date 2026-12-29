using System.Net;
using System.Text.Json;

namespace Platform.Core.Modules.Customers;

public sealed partial class PartnerCenterAdapter
{
    public async Task<IReadOnlyCollection<PartnerCenterAzureEntitlement>> GetAzureEntitlementsAsync(
        string customerId, Guid planId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(customerId, out var tenantId) || tenantId == Guid.Empty || planId == Guid.Empty)
        {
            throw new PartnerCenterApiException("The Azure plan could not be identified.", null);
        }

        var path = $"/customers/{tenantId:D}/subscriptions/{planId:D}/azureEntitlements";
        var results = new Dictionary<Guid, PartnerCenterAzureEntitlement>();
        var pages = new HashSet<(string Path, string? Token)>();
        (string Path, string? Token)? page = (path, null);
        int? expectedTotal = null;

        while (page is { } current)
        {
            if (!pages.Add(current) || pages.Count > 100)
            {
                throw UnreadableEntitlements();
            }

            var response = await SendGetAsync(current.Path, current.Token, cancellationToken: cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(response.Body);
                var root = document.RootElement;
                var items = root.GetProperty("items");
                var count = root.GetProperty("totalCount").GetInt32();
                var length = items.GetArrayLength();
                if (response.StatusCode != HttpStatusCode.OK || count < length || (length == 0 && pages.Count > 1))
                {
                    throw UnreadableEntitlements();
                }

                // Partner Center collections may count this page or declare a total for the whole collection.
                if (count != length)
                {
                    expectedTotal ??= count;
                    if (expectedTotal != count) throw UnreadableEntitlements();
                }

                foreach (var item in items.EnumerateArray())
                {
                    if (!Guid.TryParse(ReadId(item, "id"), out var id) || id == Guid.Empty
                        || !Guid.TryParse(ReadId(item, "subscriptionId"), out var parent) || parent != planId
                        || ReadId(item, "friendlyName") is not { } name || ReadId(item, "status") is not { } status
                        || !results.TryAdd(id, new(id, name, status)))
                    {
                        throw UnreadableEntitlements();
                    }
                }

                page = NextAzurePage(path, root, response.ContinuationToken);
                if (page is not null && (length == 0 || results.Count >= expectedTotal))
                {
                    throw UnreadableEntitlements();
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw UnreadableEntitlements();
            }
        }

        if (expectedTotal is not null && results.Count != expectedTotal) throw UnreadableEntitlements();
        return results.Values;
    }

    private (string Path, string? Token)? NextAzurePage(string path, JsonElement root, string? token)
    {
        void AddToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || (token is not null && token != value))
            {
                throw UnreadableEntitlements();
            }
            token = value;
        }

        if (token is not null) AddToken(token);
        if (root.TryGetProperty("continuationToken", out var bodyToken) && bodyToken.ValueKind != JsonValueKind.Null)
        {
            AddToken(bodyToken.GetString());
        }

        var query = "";
        if (root.TryGetProperty("links", out var links) && links.ValueKind != JsonValueKind.Null
            && links.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null)
        {
            // Never forward an arbitrary URL, method or headers with the integration token.
            var expected = new Uri(_partnerCenterApiUrl + path);
            var uri = ReadId(next, "uri");
            if (uri is null || !Uri.TryCreate(expected, uri, out var target)
                || target.Scheme != expected.Scheme || target.Authority != expected.Authority
                || target.UserInfo.Length != 0 || target.Fragment.Length != 0
                || !(target.AbsolutePath.Equals(expected.AbsolutePath, StringComparison.OrdinalIgnoreCase)
                    || target.AbsolutePath.Equals(path, StringComparison.OrdinalIgnoreCase))
                || (next.TryGetProperty("method", out var method) && method.GetString() != "GET"))
            {
                throw UnreadableEntitlements();
            }

            query = target.Query;
            if (next.TryGetProperty("headers", out var headers))
            {
                foreach (var header in headers.EnumerateArray())
                {
                    if (!string.Equals(ReadId(header, "key"), "MS-ContinuationToken", StringComparison.OrdinalIgnoreCase))
                        throw UnreadableEntitlements();
                    AddToken(ReadId(header, "value"));
                }
            }
            if (query.Length == 0 && token is null) throw UnreadableEntitlements();
        }

        if (token is not null && query.Length == 0) query = "?seekOperation=Next";
        return query.Length == 0 ? null : (path + query, token);
    }

    private static PartnerCenterApiException UnreadableEntitlements() =>
        new("Partner Center did not return a complete list of Azure subscriptions.", null);
}

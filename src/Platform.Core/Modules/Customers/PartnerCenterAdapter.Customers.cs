using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Platform.Core.Modules.Customers;

public sealed partial class PartnerCenterAdapter
{
    // A candidate token must never enter the live token cache.
    public async Task CheckAppAccessAsync(string bearer, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _partnerCenterApiUrl + "/customers?size=1");
        request.Headers.Authorization = new("Bearer", bearer);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new PartnerCenterApiException("The read check failed.", null, response.StatusCode, response.Headers.RetryAfter?.ToString());
        await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (json.RootElement.GetProperty("items").ValueKind != JsonValueKind.Array) throw new JsonException();
    }

    public async Task<IReadOnlyCollection<PartnerCenterCustomer>> GetCustomersAsync(CancellationToken cancellationToken = default)
    {
        static PartnerCenterApiException Incomplete() =>
            new("Partner Center did not return a complete list of customers.", null);

        var customers = new List<PartnerCenterCustomer>();
        var visited = new HashSet<(string, string?)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int? expected = null;
        (string Path, string? Token)? page = ("/customers?size=500", null);
        while (page is { } current)
        {
            if (visited.Count >= 100 || !visited.Add(current)) throw Incomplete();
            var response = await SendGetAsync(current.Path, current.Token, cancellationToken: cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(response.Body);
                var root = document.RootElement;
                var items = root.GetProperty("items");
                var length = items.GetArrayLength();
                // The total is optional.
                var count = root.TryGetProperty("totalCount", out var total) && total.ValueKind != JsonValueKind.Null ? total.GetInt32() : length;
                if (response.StatusCode != HttpStatusCode.OK || count < length)
                    throw Incomplete();

                // Some collections count just this page. Check any larger advertised total before collapsing tenants.
                if (count > length)
                {
                    expected ??= count;
                    if (expected != count) throw Incomplete();
                }
                // A page sent twice would hide the customers of the missing page. A tenant with two partner records differs in one of them.
                var texts = items.EnumerateArray().Select(item => item.GetRawText()).ToArray();
                if (length > 0 && texts.All(seen.Contains)) throw Incomplete();
                seen.UnionWith(texts);
                foreach (var item in items.EnumerateArray())
                {
                    var profile = item.GetProperty("companyProfile");
                    if (!Guid.TryParse(ReadId(profile, "tenantId"), out var tenant) || tenant == Guid.Empty)
                        throw Incomplete();
                    customers.Add(new(tenant, ReadId(profile, "companyName")?.Trim(), ReadId(profile, "domain")?.Trim(),
                        ReadId(item, "relationshipToPartner")));
                }

                page = NextPage("/customers", root, response.ContinuationToken, Incomplete);
                if (page != null && length == 0) throw Incomplete();
                // Without a position the next answer could be empty and end the list early.
                if (page is { Token: null } next && !Regex.IsMatch(next.Path, "[?&]seek=[^&]", RegexOptions.IgnoreCase)) throw Incomplete();
                if (page?.Path == "/customers?seekOperation=Next") page = ("/customers?size=500&seekOperation=Next", page.Value.Token);
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw Incomplete();
            }
        }

        if (expected != null && customers.Count != expected) throw Incomplete();
        return customers;
    }
}

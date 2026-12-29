using System.Net;
using System.Text.Json;

namespace Platform.Core.Modules.Customers;

public sealed partial class PartnerCenterAdapter
{
    public async Task<IReadOnlyCollection<PartnerCenterCustomer>> GetCustomersAsync(CancellationToken cancellationToken = default)
    {
        static PartnerCenterApiException Incomplete() =>
            new("Partner Center did not return a complete list of customers.", null);

        var customers = new List<PartnerCenterCustomer>();
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        int? expected = null;
        string? token = null;
        do
        {
            if (tokens.Count >= 100) throw Incomplete();
            var response = await SendGetAsync("/customers?size=500", token, token != null, cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(response.Body);
                var root = document.RootElement;
                var items = root.GetProperty("items");
                var length = items.GetArrayLength();
                var count = root.GetProperty("totalCount").GetInt32();
                if (response.StatusCode != HttpStatusCode.OK || count < length)
                    throw Incomplete();

                // Some collections count just this page. Check any larger advertised total before collapsing tenants.
                if (count > length)
                {
                    expected ??= count;
                    if (expected != count) throw Incomplete();
                }
                foreach (var item in items.EnumerateArray())
                {
                    var profile = item.GetProperty("companyProfile");
                    if (!Guid.TryParse(ReadId(profile, "tenantId"), out var tenant) || tenant == Guid.Empty)
                        throw Incomplete();
                    customers.Add(new(tenant, ReadId(profile, "companyName")?.Trim(), ReadId(profile, "domain")?.Trim(),
                        ReadId(item, "relationshipToPartner")));
                }

                // Customer seeks require a token. Always construct the GET locally, even for a linked token.
                var next = NextPage("/customers", root, response.ContinuationToken, Incomplete);
                token = next?.Token;
                if (next != null && (token == null || !tokens.Add(token) || length == 0 || customers.Count >= expected))
                    throw Incomplete();
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw Incomplete();
            }
        } while (token != null);

        if (expected != null && customers.Count != expected) throw Incomplete();
        return customers;
    }
}

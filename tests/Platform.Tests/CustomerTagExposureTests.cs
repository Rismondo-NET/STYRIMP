using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Platform.Tests;

/// <summary>
/// Tags are for partner administrators. Every read route of the API is called as every kind of user, and no raw answer
/// may contain a tag value. Only the routes that are meant to carry tags are exempt, and they are refused to everyone else.
/// </summary>
public sealed partial class CustomerTagExposureTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The staff list, the staff detail, the export and the tag routes. Nothing else may return a tag.
    private static readonly string[] TagRoutes =
    [
        "/api/v1/admin/customers/page", "/api/v1/admin/customers/export", "/api/v1/admin/customers/tags", "/api/admin/customers/{customerId:guid}",
    ];

    [GeneratedRegex(@"\{\*{0,2}(?<name>\w+)(?::[^}]+)?\??\}")]
    private static partial Regex Parameter();

    private static string Fill(string pattern, Guid customerId) => Parameter().Replace(pattern, match =>
        match.Groups["name"].Value == "customerId" ? customerId.ToString() : match.Value.Contains(":guid") ? Guid.NewGuid().ToString() : "x");

    [Fact]
    public async Task No_read_route_answers_a_tag_to_a_customer_user_a_device_operator_or_another_staff_route()
    {
        var tag = "Unique-" + Guid.NewGuid().ToString("N");
        var clients = new List<(string Role, HttpClient Client, Guid CustomerId)>();
        foreach (var role in new[] { "Customer.Admin", "Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader" })
        {
            var customer = await host.AddCustomerAsync(role, c => { c.Tags = [tag]; c.AllowedModules = ["autopilot", "licenses", "azure", "costs", "azure-costs", "invoices", "prices", "change-requests"]; });
            clients.Add((role, customer.Client, customer.Customer.Id));
        }
        var other = (await host.AddCustomerAsync(configure: c => c.Tags = [tag])).Customer;
        var tagged = (await host.AddCustomerAsync(configure: c => c.Tags = [tag])).Customer;
        clients.Add(("Partner.DeviceOperator", await host.AddPartnerAsync("Partner.DeviceOperator"), tagged.Id));
        clients.Add(("Partner.Admin", await host.AddPartnerAsync(), tagged.Id));

        var routes = host.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
            .Select(e => e.RoutePattern.RawText!).Where(p => p != "/health" && p != "/health/ready").Distinct().Order().ToArray();
        Assert.True(routes.Length > 100, "Every GET route is covered: " + routes.Length);
        Assert.All(TagRoutes, route => Assert.Contains(route, routes));

        var asked = 0;
        var leaks = new List<string>();
        foreach (var (role, client, customerId) in clients)
        {
            foreach (var pattern in routes)
            {
                var allowed = role == "Partner.Admin" && TagRoutes.Contains(pattern);
                var path = Fill(pattern, customerId);
                using var response = await client.GetAsync(path + (pattern == "/api/v1/admin/customers/export" ? "?columns=customer,tags" : ""), Token);
                var text = await response.Content.ReadAsStringAsync(Token);
                asked++;
                if (TagRoutes.Contains(pattern) && !allowed) Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{role} {pattern} answered {(int)response.StatusCode}");
                if (!allowed && text.Contains(tag, StringComparison.OrdinalIgnoreCase)) leaks.Add($"{role} GET {pattern}");
            }
        }
        Assert.True(asked > 600, "Asked " + asked);
        Assert.True(leaks.Count == 0, "Routes that answered a tag:\n" + string.Join("\n", leaks));

        // The routes that may carry tags do so for exact partner administrators only.
        var admin = clients[^1].Client;
        Assert.Contains(tag, await admin.GetStringAsync("/api/v1/admin/customers/page?search=" + tag, Token));
        Assert.Contains(tag, await admin.GetStringAsync($"/api/admin/customers/{tagged.Id}", Token));
        Assert.Contains(tag, await admin.GetStringAsync("/api/v1/admin/customers/tags", Token));
        Assert.Contains(tag, await admin.GetStringAsync("/api/v1/admin/customers/export?columns=customer,tags&search=" + tag, Token));
        Assert.NotEqual(other.Id, tagged.Id);
    }
}

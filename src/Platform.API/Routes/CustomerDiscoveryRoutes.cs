using System.Net;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal sealed class CustomerDiscoveryCache
{
    internal sealed record Snapshot(DateTimeOffset ReadAt, IReadOnlyCollection<PartnerCenterCustomer> Customers);
    private readonly SemaphoreSlim gate = new(1);
    private Snapshot? snapshot;

    public async Task<Snapshot> ReadAsync(IPartnerCenterAdapter adapter, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (snapshot != null && snapshot.ReadAt.AddMinutes(1) > DateTimeOffset.UtcNow) return snapshot;
            var customers = await adapter.GetCustomersAsync(token);
            return snapshot = new(DateTimeOffset.UtcNow, customers);
        }
        finally { gate.Release(); }
    }
}

internal static class CustomerDiscoveryRoutes
{
    public static void MapCustomerDiscoveryRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        app.MapGet("/api/v1/admin/customers/partner-center", async (HttpContext http, PlatformDbContext db,
            IPartnerCenterAdapter adapter, CustomerDiscoveryCache cache, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "Only partner administrators can list Partner Center customers.");

            CustomerDiscoveryCache.Snapshot snapshot;
            try { snapshot = await cache.ReadAsync(adapter, token); }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                http.Response.Headers.RetryAfter = ex.RetryAfter ?? "60";
                return jsonMessage(429, "Partner Center is busy. Wait before trying again.");
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return jsonMessage(502, "Could not read the full customer list from Partner Center. Try again later.");
            }

            var local = (await db.Customers.AsNoTracking().Select(c => new { c.TenantId, c.Id, c.Status }).ToListAsync(token))
                .Where(c => Guid.TryParse(c.TenantId, out _)).ToDictionary(c => Guid.Parse(c.TenantId));
            var groups = snapshot.Customers.GroupBy(c => c.TenantId).ToArray();
            static string Normalize(string? name) => string.Join(" ", (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var names = groups.Select(g => Normalize(g.First().Name)).Where(n => n.Length > 0)
                .CountBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(StringComparer.OrdinalIgnoreCase);
            var items = groups.Select(group =>
            {
                var customer = group.First();
                var match = local.GetValueOrDefault(customer.TenantId);
                var reasons = new List<string>();
                if (group.Count() > 1) reasons.Add("Partner Center returned this tenant more than once. Shown once.");
                if (names.GetValueOrDefault(Normalize(customer.Name)) > 1) reasons.Add("Another tenant has the same name.");
                return new
                {
                    customer.TenantId, customer.Name, customer.Domain, customer.Relationship,
                    customerId = match?.Id, status = match?.Status, possibleDuplicate = reasons.Count > 0,
                    duplicateReason = reasons.Count > 0 ? string.Join(" ", reasons) : null
                };
            });
            return Results.Ok(new { snapshot.ReadAt, items });
        }).RequireAuthorization();
    }
}

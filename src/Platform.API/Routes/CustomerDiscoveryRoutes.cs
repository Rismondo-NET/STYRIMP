using System.Net;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal sealed class CustomerDiscoveryCache(IHostApplicationLifetime lifetime)
{
    internal sealed record Snapshot(DateTimeOffset ReadAt, IReadOnlyCollection<PartnerCenterCustomer> Customers);
    private readonly SemaphoreSlim gate = new(1);
    private Snapshot? snapshot;
    internal bool HasSuccessfulRead => Volatile.Read(ref snapshot) != null;

    public async Task<Snapshot> ReadAsync(IPartnerCenterAdapter adapter, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (snapshot != null && snapshot.ReadAt.AddMinutes(1) > DateTimeOffset.UtcNow) return snapshot;
            // Others may wait for this read, so it does not end with the request that started it.
            var customers = await adapter.GetCustomersAsync(lifetime.ApplicationStopping);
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
                .Where(c => Guid.TryParse(c.TenantId, out _))
                // Older rows may hold one tenant in two notations.
                .GroupBy(c => Guid.Parse(c.TenantId)).ToDictionary(g => g.Key, g => g.OrderBy(c => c.Status != "active").ThenBy(c => c.Id).First());
            // A tenant with several partner records is shown once with everything that is known.
            var groups = snapshot.Customers.GroupBy(c => c.TenantId).Select(g => new
            {
                TenantId = g.Key, Count = g.Count(), Name = g.Select(c => c.Name).FirstOrDefault(n => !string.IsNullOrEmpty(n)),
                Domain = g.Select(c => c.Domain).FirstOrDefault(d => !string.IsNullOrEmpty(d)),
                Relationship = string.Join(", ", g.Select(c => c.Relationship).Where(r => !string.IsNullOrEmpty(r)).Distinct()) is { Length: > 0 } all ? all : null
            }).ToArray();
            static string Normalize(string? name) => string.Join(" ", (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var names = groups.Select(g => Normalize(g.Name)).Where(n => n.Length > 0)
                .CountBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(StringComparer.OrdinalIgnoreCase);
            var items = groups.Select(customer =>
            {
                var match = local.GetValueOrDefault(customer.TenantId);
                var reasons = new List<string>();
                if (customer.Count > 1) reasons.Add("Partner Center returned this tenant more than once. Shown once.");
                if (names.GetValueOrDefault(Normalize(customer.Name)) > 1) reasons.Add("Another tenant has the same name.");
                return new
                {
                    customer.TenantId, customer.Name, customer.Domain, customer.Relationship,
                    customerId = match?.Id, status = match?.Status, possibleDuplicate = reasons.Count > 0,
                    duplicateReason = reasons.Count > 0 ? string.Join(" ", reasons) : null
                };
            });
            return Results.Ok(new { snapshot.ReadAt, items });
        }).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
    }
}

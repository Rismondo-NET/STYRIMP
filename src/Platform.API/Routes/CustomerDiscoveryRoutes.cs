using System.Net;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal sealed class CustomerDiscoveryCache(IHostApplicationLifetime lifetime, TimeProvider? clock = null)
{
    internal sealed class SnapshotExpiredException : Exception;
    internal sealed record Tenant(Guid TenantId, string? Name, string? Domain, string? Relationship, string? DuplicateReason);
    internal sealed record Snapshot(DateTimeOffset ReadAt, Tenant[] Customers, string[] Relationships)
    {
        public static Snapshot Create(DateTimeOffset time, IReadOnlyCollection<PartnerCenterCustomer> customers)
        {
            // A tenant with several partner records is shown once with everything that is known.
            var groups = customers.GroupBy(c => c.TenantId).Select(g => new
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
                var reasons = new List<string>();
                if (customer.Count > 1) reasons.Add("Partner Center returned this tenant more than once. Shown once.");
                if (names.GetValueOrDefault(Normalize(customer.Name)) > 1) reasons.Add("Another tenant has the same name.");
                return new Tenant(customer.TenantId, customer.Name, customer.Domain, customer.Relationship,
                    reasons.Count > 0 ? string.Join(" ", reasons) : null);
            }).ToArray();
            return new(time, items, items.SelectMany(row => row.Relationship?.Split(", ") ?? []).Distinct().ToArray());
        }
    }

    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<DateTimeOffset, (Snapshot Data, DateTimeOffset Used)> retained = [];
    private Snapshot? snapshot;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    internal bool HasSuccessfulRead => Volatile.Read(ref snapshot) != null;

    public async Task<Snapshot> ReadAsync(IPartnerCenterAdapter adapter, CancellationToken token, DateTimeOffset? readAt = null)
    {
        // A list that is open never waits while someone else reads Partner Center.
        if (readAt.HasValue) return Use(readAt.Value) ?? throw new SnapshotExpiredException();
        await InteractiveWait.EnterAsync(gate, token);
        try
        {
            if (snapshot != null && snapshot.ReadAt.AddMinutes(1) > Now) return Use(snapshot.ReadAt) ?? snapshot;
            // Others may wait for this read, so it does not end with the request that started it.
            // This read is shared and outlives the request of its first visitor, so it gets pauses of its own, within the time that visitor has left.
            using var wait = InteractiveWait.BeginShared();
            var customers = await adapter.GetCustomersAsync(lifetime.ApplicationStopping);
            snapshot = Snapshot.Create(Now, customers);
            lock (retained)
            {
                retained[snapshot.ReadAt] = (snapshot, snapshot.ReadAt);
                if (retained.Count > 20) retained.Remove(retained.MinBy(entry => entry.Value.Used).Key);
            }
            return snapshot;
        }
        finally { gate.Release(); }
    }

    /// <summary>Snapshots stay for 15 minutes after their last use.</summary>
    private Snapshot? Use(DateTimeOffset readAt)
    {
        lock (retained)
        {
            var now = Now;
            foreach (var (key, entry) in retained.ToArray())
                if (entry.Used.AddMinutes(15) <= now) retained.Remove(key);
            if (!retained.TryGetValue(readAt, out var found)) return null;
            retained[readAt] = found with { Used = now };
            return found.Data;
        }
    }
}

internal static class CustomerDiscoveryRoutes
{
    private sealed record Mark(DateTimeOffset ReadAt, string? Value, Guid TenantId);
    private sealed record Row(Guid TenantId, string? Name, string? Domain, string? Relationship, Guid? CustomerId,
        string? Status, bool PossibleDuplicate, string? DuplicateReason);

    public static void MapCustomerDiscoveryRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        const string path = "/api/v1/admin/customers/partner-center";
        foreach (var paged in new[] { false, true })
        {
            app.MapGet(paged ? path + "/page" : path, (HttpContext http, PlatformDbContext db,
                IPartnerCenterAdapter adapter, CustomerDiscoveryCache cache, CancellationToken token) =>
                Read(http, db, adapter, cache, paged, token)).RequireAuthorization().WithMetadata(new FlytimpRoutes.NoStore());
        }

        async Task<IResult> Read(HttpContext http, PlatformDbContext db, IPartnerCenterAdapter adapter,
            CustomerDiscoveryCache cache, bool paged, CancellationToken token)
        {
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "Only partner administrators can list Partner Center customers.");

            var query = http.Request.Query;
            string Get(string key) => paged ? query[key].ToString() : "";
            var search = Get("search").Trim();
            var view = Get("view");
            var status = Get("status");
            var relationship = Get("relationship");
            var sort = Get("sort");
            var direction = Get("direction");
            var scope = new { search, view, status, relationship, sort, direction };
            Mark? mark = null;
            DateTimeOffset? readAt = null;
            IResult expired() => jsonMessage(410, "This list has expired. Try again to read it from Partner Center.");
            if (paged)
            {
                if (query.Any(pair => pair.Key is not ("search" or "view" or "status" or "relationship" or "sort" or "direction" or "cursor" or "readAt")
                        || pair.Value.Count != 1 || pair.Value.ToString().Any(char.IsControl))
                    || Get("search").Length > 256 || view is not ("" or "local" or "other" or "duplicates")
                    || status is not ("" or "active" or "suspended")
                    || sort is not ("" or "customer" or "status" or "relationship" or "duplicate" or "tenant" or "domain")
                    || direction is not ("" or "asc" or "desc"))
                    return jsonMessage(400, "Check the customer search, filters and sort order.");
                if (query.ContainsKey("readAt"))
                {
                    if (!DateTimeOffset.TryParseExact(Get("readAt"), "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time))
                        return jsonMessage(400, "Check the customer search, filters and sort order.");
                    readAt = time;
                }
                if (query.ContainsKey("cursor"))
                {
                    if (!PageCursor.TryRead(path, scope, Get("cursor"), out mark) ||
                        readAt.HasValue && mark!.ReadAt != readAt)
                        return jsonMessage(400, "This page link is invalid or expired. Reload the list and try again.");
                    readAt = mark!.ReadAt;
                }
            }

            CustomerDiscoveryCache.Snapshot snapshot;
            try { snapshot = await cache.ReadAsync(adapter, token, readAt); }
            catch (CustomerDiscoveryCache.SnapshotExpiredException) { return expired(); }
            catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return jsonMessage(429, PartnerCenterBusy.Answer(http, ex));
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return jsonMessage(502, "Could not read the full customer list from Partner Center.");
            }

            var local = (await db.Customers.AsNoTracking().Select(c => new { c.TenantId, c.Id, c.Status }).ToListAsync(token))
                .Where(c => Guid.TryParse(c.TenantId, out _))
                // Older rows may hold one tenant in two notations.
                .GroupBy(c => Guid.Parse(c.TenantId)).ToDictionary(g => g.Key, g => g.OrderBy(c => c.Status != "active").ThenBy(c => c.Id).First());
            var items = snapshot.Customers.Select(customer =>
            {
                var match = local.GetValueOrDefault(customer.TenantId);
                return new Row(customer.TenantId, customer.Name, customer.Domain, customer.Relationship,
                    match?.Id, match?.Status, customer.DuplicateReason != null, customer.DuplicateReason);
            });
            if (!paged) return Results.Ok(new { snapshot.ReadAt, items });

            var relationships = snapshot.Relationships;
            if (relationship != "" && !relationships.Contains(relationship))
                return jsonMessage(400, "Choose a relationship from this customer list.");
            bool Matches(string? value) => value?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;
            var matching = items.Where(row => (status == "" || row.Status == status)
                && (relationship == "" || row.Relationship?.Split(", ").Contains(relationship) == true)
                && (Matches(row.Name) || Matches(row.Domain) || Matches(row.TenantId.ToString()))).ToArray();
            var localCount = matching.Count(row => row.CustomerId != null);
            var counts = new Dictionary<string, int>
            {
                [""] = matching.Length, ["local"] = localCount, ["other"] = matching.Length - localCount,
                ["duplicates"] = matching.Count(row => row.PossibleDuplicate)
            };
            string? Value(Row row) => sort switch
            {
                "status" => row.Status ?? "Not in STYRIMP", "relationship" => row.Relationship,
                "duplicate" => row.DuplicateReason, "tenant" => row.TenantId.ToString(), "domain" => row.Domain,
                _ => row.Name ?? row.TenantId.ToString()
            };
            var comparer = PageCursor.Order(direction == "desc");
            var ordered = matching.Where(row => view switch
            {
                "local" => row.CustomerId != null, "other" => row.CustomerId == null,
                "duplicates" => row.PossibleDuplicate, _ => true
            }).OrderBy(Value, comparer).ThenBy(row => row.TenantId);
            var page = ordered.SkipWhile(row =>
            {
                if (mark == null) return false;
                var diff = comparer.Compare(Value(row), mark.Value);
                return diff < 0 || diff == 0 && row.TenantId.CompareTo(mark.TenantId) <= 0;
            }).Take(51).ToArray();
            var nextCursor = page.Length <= 50 ? null : PageCursor.Write(path, scope,
                new Mark(snapshot.ReadAt, Value(page[49]), page[49].TenantId));
            return Results.Ok(new { snapshot.ReadAt, relationships, available = snapshot.Customers.Length, counts, total = counts[view], nextCursor,
                items = page.Take(50).Select(row => new { id = row.TenantId, row.TenantId, row.Name, row.Domain,
                    row.Relationship, row.CustomerId, row.Status, row.PossibleDuplicate, row.DuplicateReason }) });
        }
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.GuestIsolation;
using Platform.Core.Services;
using static Platform.API.Services.GuestIsolation.DirectoryMapping;

namespace Platform.API.Services.GuestIsolation;

internal interface IGuestIsolationReader
{
    Task<Evidence> ReadAsync(Guid guest, Guid group, Guid portal, CancellationToken token);
}

internal sealed class GuestIsolationReader(IConfiguration config, IRuntimeClientSecrets secrets,
    PartnerCenterTokenCache cache, HttpMessageHandler? handler = null) : IGuestIsolationReader, IDisposable
{
    private const string Root = "https://graph.microsoft.com/v1.0/";
    private const string AppFields = "id,appId,accountEnabled,appRoleAssignmentRequired";
    private readonly HttpClient http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    internal TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(1);
    public void Dispose() => http.Dispose();

    public async Task<Evidence> ReadAsync(Guid guest, Guid group, Guid portal, CancellationToken token)
    {
        var start = DateTimeOffset.UtcNow;
        string bearer;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Limit);
            bearer = await new IntegrationGraphToken(http, config, secrets, cache)
                .Bearer(() => Task.CompletedTask, Limit, timeout.Token);
            if (string.IsNullOrWhiteSpace(bearer)) throw new JsonException();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            var failure = ex is GraphSignInProblem { Status: { } status } ? Classify(status) : Failure.Unknown;
            return new(guest, group, portal, new Read<Guest>.Failed(start, failure), new Read<Guid[]>.Failed(start, failure),
                new Read<DirectoryRole[]>.Failed(start, failure), new Read<DirectoryRole[]>.Failed(start, failure),
                new Read<bool>.Failed(start, failure), new Read<Application[]>.Failed(start, failure),
                new Read<Policy[]>.Failed(start, failure), null);
        }

        var scan = new Scan(http, cache, bearer, Limit, token);
        return new(guest, group, portal,
            await scan.One($"users/{guest}?$select=id,userType,accountEnabled,externalUserState,identities,creationType",
                j => Account(j, guest)),
            await scan.Many($"users/{guest}/transitiveMemberOf?$select=id", Group,
                groups => groups.OfType<Guid>().ToArray()),
            await scan.Many("roleManagement/directory/roleAssignments?$expand=roleDefinition($select=id,templateId)", Role),
            await scan.Many("roleManagement/directory/roleEligibilityScheduleInstances", Role),
            await scan.One("policies/authorizationPolicy?$select=guestUserRoleId,allowInvitesFrom", Visibility),
            await scan.Applications(portal, guest), await scan.Policies(), null);
    }

    private static Failure Classify(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => Failure.Permission, 429 or >= 500 => Failure.Provider, _ => Failure.Unknown
    };

    private sealed class Problem(Failure kind) : Exception
    {
        internal Failure Kind => kind;
    }

    private sealed class Stopped : Exception;

    private sealed class Scan(HttpClient http, PartnerCenterTokenCache cache, string bearer, TimeSpan limit,
        CancellationToken token)
    {
        private async Task<Read<T>> Attempt<T>(Func<CancellationToken, Task<T>> action, CancellationToken outer = default,
            int limits = 1)
        {
            var at = DateTimeOffset.UtcNow;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, outer);
            timeout.CancelAfter(limit * limits);
            try { return new Read<T>.Success(at, await action(timeout.Token)); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                return new Read<T>.Incomplete(at);
            }
            catch (Stopped) { return new Read<T>.Incomplete(at); }
            catch (Problem p) { return new Read<T>.Failed(at, p.Kind); }
            catch (Exception) when (!token.IsCancellationRequested) { return new Read<T>.Failed(at, Failure.Unknown); }
        }

        private async Task<JsonElement> Get(string url, CancellationToken ct)
        {
            var until = DateTimeOffset.UtcNow + limit;
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    try { return await IntegrationGraphToken.Json(response, limit, ct); }
                    // The body has its own time limit, which can end before the one of the whole read.
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new Stopped(); }
                }
                var kind = Classify(response.StatusCode);
                if (kind == Failure.Permission) cache.Remove(bearer);
                if (kind != Failure.Provider || attempt >= 2 || IntegrationGraphToken.Retry(response) is not { } delay ||
                    delay > until - DateTimeOffset.UtcNow) throw new Problem(kind);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            }
        }

        internal Task<Read<T>> One<T>(string path, Func<JsonElement, T> map, CancellationToken outer = default) => Attempt(async ct =>
        {
            var item = await Get(Root + path, ct);
            if (item.TryGetProperty("@odata.nextLink", out _)) throw new Stopped();
            return map(item);
        }, outer);

        internal Task<Read<T[]>> Many<T>(string path, Func<JsonElement, T> map) =>
            Many(path, map, items => items.ToArray());

        internal Task<Read<R>> Many<T, R>(string path, Func<JsonElement, T> map, Func<List<T>, R> finish) =>
            Attempt(async ct => finish(await Pages(path, map, ct)));

        private static bool Continuation(string first, string? next)
        {
            if (next == null || !next.StartsWith(first.Split('?')[0] + "?", StringComparison.Ordinal) ||
                next.Contains('#') || !Uri.TryCreate(next, UriKind.Absolute, out var uri)) return false;
            var original = QueryHelpers.ParseQuery(new Uri(first).Query);
            var query = QueryHelpers.ParseQuery(uri.Query);
            return query.Any(p => p.Key is "$skiptoken" or "$skipToken" or "$skip") &&
                query.All(p => p.Value.Count == 1 && !string.IsNullOrWhiteSpace(p.Value[0]) &&
                    (p.Key is "$skiptoken" or "$skipToken" or "$skip" ||
                     original.TryGetValue(p.Key, out var value) && value == p.Value));
        }

        private async Task<List<T>> Pages<T>(string path, Func<JsonElement, T> map, CancellationToken ct)
        {
            var items = new List<T>();
            var seen = new HashSet<string>();
            var first = Root + path;
            var url = first;
            while (seen.Count < 128 && seen.Add(url))
            {
                try
                {
                    var page = await Get(url, ct);
                    foreach (var item in page.GetProperty("value").EnumerateArray()) items.Add(map(item));
                    if (!page.TryGetProperty("@odata.nextLink", out var next)) return items;
                    if (next.ValueKind != JsonValueKind.String || !Continuation(first, next.GetString())) break;
                    url = next.GetString()!;
                }
                catch (Exception) when (seen.Count > 1 && !token.IsCancellationRequested) { throw new Stopped(); }
            }
            throw new Stopped();
        }

        internal Task<Read<Application[]>> Applications(Guid portal, Guid guest) => Attempt(async ct =>
        {
            var apps = await Pages($"servicePrincipals?$select={AppFields}&$top=100", App, ct);
            if (apps.Select(a => a.ObjectId).Distinct().Count() != apps.Count) throw new Stopped();
            var results = new Application[apps.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, apps.Count),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (index, cancel) =>
            {
                var app = apps[index];
                var grants = await Attempt(async inner =>
                {
                    // Role names matter only for STYRIMP. For another app every assignment counts.
                    var roles = new Dictionary<Guid, string?>();
                    if (app.ClientId == portal)
                    {
                        var details = await Get(Root + $"servicePrincipals(appId='{portal}')?$select={AppFields},appRoles", inner);
                        if (details.TryGetProperty("@odata.nextLink", out _)) throw new Stopped();
                        roles = Roles(details, app);
                    }
                    var path = $"servicePrincipals/{app.ObjectId}/appRoleAssignedTo?$select=principalId,principalType,appRoleId";
                    return (await Pages(path, item => Grant(item, roles, guest), inner)).ToArray();
                }, cancel);
                results[index] = new(app.ClientId, app.Enabled, app.Required, grants);
            });
            return results;
        }, limits: 5); // One call per app. A directory can hold more than a thousand.

        internal Task<Read<Policy[]>> Policies() => Attempt(async ct =>
        {
            var policies = await Pages("identity/conditionalAccess/policies", PolicyMapping.Parse, ct);
            var strengths = new Dictionary<Guid, Read<Combination[]>>();
            foreach (var id in policies.Select(p => p.StrengthId).OfType<Guid>().Distinct())
                strengths[id] = ct.IsCancellationRequested && !token.IsCancellationRequested
                    ? new Read<Combination[]>.Incomplete(DateTimeOffset.UtcNow)
                    : await One($"policies/authenticationStrengthPolicies/{id}", j => Strength(j, id), ct);
            return policies.Select(p => p.StrengthId is Guid id
                ? p.Policy with { Strength = strengths[id] } : p.Policy).ToArray();
        });
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Platform.API.Routes;

internal sealed class FlytimpFailure(string message, DateTimeOffset? retry = null) : Exception(message)
{
    public DateTimeOffset? Retry { get; } = retry;
}

internal sealed class FlytimpClient(IHttpClientFactory factory)
{
    // One limit for the whole read, apart from the timeout of each request. Tests move the clock.
    internal TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal static string? Address(string? input)
    {
        if (input == null || input.Length > 512 ||
            !Regex.IsMatch(input, @"^https://(?:[\w.-]+|\[[a-fA-F0-9:.]+\])(?::[0-9]+)?/?\z", RegexOptions.IgnoreCase) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.IsLoopback || uri.Port == 0 ||
            IPAddress.TryParse(uri.IdnHost, out var ip) && !Allowed(ip)) return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static bool Allowed(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any)
            && !ip.IsIPv6LinkLocal && ip.GetAddressBytes() is not [169, 254, _, _];
    }

    // The connection uses exactly these addresses, so a second lookup cannot replace them.
    internal static async Task<IPAddress[]> Resolve(string host, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(host, token);
        return addresses.Length > 0 && addresses.All(Allowed) ? addresses : throw new HttpRequestException();
    }

    internal static SocketsHttpHandler Handler() => Handler(null);

    internal static SocketsHttpHandler Handler(Func<IPAddress, bool>? additionalCheck) => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectCallback =
            (context, token) => Connect(context, token, additionalCheck)
    };

    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken token,
        Func<IPAddress, bool>? additionalCheck)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Resolve(endpoint.Host, token);
        if (additionalCheck != null && !addresses.All(additionalCheck)) throw new HttpRequestException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    private sealed record DirectoryItem(string? Id, string? Name, string? DirectoryId);
    private sealed record DirectoryList(DirectoryItem[] Items);

    internal async Task<(string Id, string Name, string Summary)> Read(string url, string credential,
        string tenantId, string? expectedId, CancellationToken token)
    {
        using var deadline = new CancellationTokenSource(Deadline, Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        token = linked.Token;
        using var client = factory.CreateClient("Flytimp");
        client.BaseAddress = new Uri(url + "/api/automation/v1/");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        client.DefaultRequestHeaders.Accept.Add(new("application/json"));

        async Task<T> Get<T>(string path)
        {
            using var response = await client.GetAsync(path, token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new FlytimpFailure(FlytimpHealth.Rejected);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = response.Headers.RetryAfter;
                throw new FlytimpFailure("FLYTIMP is limiting requests. Try again later.",
                    retry?.Date ?? DateTimeOffset.UtcNow.Add(retry?.Delta ?? TimeSpan.FromMinutes(15)));
            }
            if (response.StatusCode != HttpStatusCode.OK ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw new FlytimpFailure("FLYTIMP did not return a report. Check the address and permissions.");
            return await response.Content.ReadFromJsonAsync<T>(token) ?? throw new JsonException();
        }

        var directory = await Get<DirectoryList>("customers");
        if (!Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty || directory.Items == null)
            throw new JsonException();
        if (expectedId == null && directory.Items.Length != 1)
            throw new FlytimpFailure("Create a FLYTIMP credential for this customer only.");
        var matches = directory.Items.Where(c => Guid.TryParse(c.DirectoryId, out var id) && tenant == id).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].Id) ||
            expectedId != null && matches[0].Id != expectedId)
            throw new FlytimpFailure(FlytimpHealth.Mismatch);
        var customer = matches[0];
        var id = customer.Id!;
        if (!Regex.IsMatch(id, @"^[a-zA-Z0-9_-]{1,128}\z") || id.Contains(credential, StringComparison.Ordinal))
            throw new JsonException();
        var reporting = await Get<Reporting>($"customers/{id}/reporting");
        // Without the app list this is no report. Saving it would replace the last good one.
        if (reporting.Apps == null) throw new JsonException();
        var health = await Get<Health>($"customers/{id}/update-health");
        // Without the issue list nothing is known about open issues, so this is no report either.
        if (health.Issues == null) throw new JsonException();
        return (id, Label(customer.Name, credential), Reduce(reporting, health, credential));
    }

    // Any directory or app ID, also inside a longer name.
    private static readonly Regex DirectoryId = new("[0-9a-f]{8}-?(?:[0-9a-f]{4}-?){3}[0-9a-f]{12}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Label(string? value, string credential) =>
        string.IsNullOrWhiteSpace(value) || value.Length > 160 || value.Any(char.IsControl) ||
        value.Contains(credential, StringComparison.Ordinal) || value.Contains('@') || DirectoryId.IsMatch(value)
            ? "Unknown" : value;

    private static readonly string[] RequiredOutcomes = ["failed", "uninstallFailed", "notInstalled", "pendingInstall", "unknown", "notApplicable"];
    private sealed record Reporting(App[]? Apps);
    private sealed record App(string? AppId, string? Name, DateTimeOffset? CollectedAt, string? CollectionFreshness,
        bool? Complete, string? AppStatus, Report? Summary,
        bool? RemovedFromIntune, string? AssignmentDisposition, bool? ReportCollectionPaused)
    {
        // FLYTIMP keeps reports of removed apps for a while. Until the removal is confirmed the app stays listed, but not as healthy.
        public bool MaybeRemoved => RemovedFromIntune == true || AssignmentDisposition == "removed-from-intune";
        public bool Removed => RemovedFromIntune == true || MaybeRemoved && ReportCollectionPaused == true;
    }
    private sealed record Report(bool? Available, bool? Complete, Dictionary<string, int>? Counts,
        int? StaleOrUndatedDevices, int? UnidentifiedObservations);
    private sealed record Health(Issue[]? Issues);
    private sealed record Issue(string? AppId, string? Status);

    // FLYTIMP calls a collection stale after a day. An older date contradicts "fresh", so do not trust it.
    private static bool Recent(DateTimeOffset? at) =>
        at > DateTimeOffset.UtcNow.AddDays(-2) && at < DateTimeOffset.UtcNow.AddHours(1);

    // Overview shows the saved summary without a new read. After a day it no longer proves that an app is healthy.
    internal static JsonNode? Current(string? saved, DateTimeOffset? at)
    {
        var summary = saved == null ? null : JsonNode.Parse(saved);
        if (summary == null || at > DateTimeOffset.UtcNow.AddDays(-1)) return summary;
        if ((int?)summary["healthy"] is { } healthy)
        {
            summary["healthy"] = 0;
            summary["unknown"] = ((int?)summary["unknown"] ?? 0) + healthy;
        }
        foreach (var app in summary["apps"] as JsonArray ?? [])
            if ((string?)app?["state"] == "healthy") app!["state"] = "unknown";
        return summary;
    }

    private static string Reduce(Reporting reporting, Health health, string credential)
    {
        var issues = health.Issues!;
        var open = issues.Where(i => i.Status == "open").ToArray();
        var affected = open.Select(i => i.AppId).OfType<string>().ToHashSet();
        int? openIssues = issues.All(i => i.Status is "open" or "resolved" or "dismissed") ? open.Length : null;
        var apps = reporting.Apps!.Where(app => !app.Removed).ToArray();
        var rows = apps.Select(app =>
        {
            var counts = app.Summary?.Counts;
            var issue = app.AppId != null && affected.Contains(app.AppId) ? "Open update issue"
                : counts?.GetValueOrDefault("failed") > 0 || counts?.GetValueOrDefault("uninstallFailed") > 0 ? "Deployment failed"
                : counts?.GetValueOrDefault("notInstalled") > 0 ? "Not installed" : null;
            // A new collection can still hold old device results or miss a part. Only complete and current evidence is healthy.
            var healthy = !app.MaybeRemoved && !string.IsNullOrWhiteSpace(app.AppId) && Recent(app.CollectedAt) && app.CollectionFreshness == "fresh" && openIssues != null &&
                app is { Complete: true, AppStatus: "available" } &&
                app.Summary is { Available: true, Complete: true, StaleOrUndatedDevices: 0, UnidentifiedObservations: 0 } && counts != null &&
                counts.GetValueOrDefault("installed") > 0 &&
                RequiredOutcomes.All(counts.ContainsKey) &&
                counts.All(c => c.Value == 0 || c.Key is "installed" or "notApplicable");
            return new { name = Label(app.Name, credential), state = issue != null ? "attention" : healthy ? "healthy" : "unknown", issue };
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            total = rows.Length, healthy = rows.Count(a => a.state == "healthy"),
            attention = rows.Count(a => a.state == "attention"), unknown = rows.Count(a => a.state == "unknown"),
            openIssues, newestReportAt = apps.Max(a => a.CollectedAt),
            apps = rows.OrderByDescending(a => a.issue != null).Take(20)
        });
    }
}

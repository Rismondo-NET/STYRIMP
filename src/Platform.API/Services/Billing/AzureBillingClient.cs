using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

internal sealed class SyncProblem(string code, TimeSpan? retry = null, bool shared = false) : Exception(code)
{
    /// <summary>The answer came from the sign-in, which both periods use.</summary>
    internal bool Shared => shared;
    internal string Code => Message;
    internal TimeSpan? Retry => retry;
}

internal sealed class AzureBillingClient(HttpClient http, IConfiguration config, IRuntimeClientSecrets secrets,
    [FromKeyedServices("azure-billing")] PartnerCenterTokenCache cache)
{
    private const string Root = "https://graph.microsoft.com/v1.0/reports/partners/billing/";
    private const string Operations = Root + "operations/";
    internal const string NavigationLink = "@odata.navigationLink";
    internal Func<Task> CheckEnabled { get; set; } = () => Task.CompletedTask;
    private Guid Tenant => Guid.TryParse(config["PartnerCenter:TenantId"], out var id) ? id : throw new SyncProblem("signin");

    private static TimeSpan? Retry(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;

    // HttpClient stops counting once the headers arrive. A stalled body must not hold the job lock.
    internal TimeSpan BodyTimeout { get; init; } = TimeSpan.FromMinutes(1);

    private async Task<JsonElement> Json(HttpResponseMessage response, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(BodyTimeout);
        await response.Content.LoadIntoBufferAsync(1024 * 1024, timeout.Token);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(timeout.Token),
            new JsonSerializerOptions { AllowDuplicateProperties = false });
    }

    private async Task<string> Bearer(CancellationToken token)
    {
        var secret = secrets.GetCurrent(ClientSecretKeys.PartnerCenter);
        var client = config["PartnerCenter:ClientId"] ?? throw new SyncProblem("signin");
        return await cache.GetAsync($"{Tenant}:{client}:{secret.Revision}", async () =>
        {
            await CheckEnabled();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials", ["client_id"] = client, ["client_secret"] = secret.Value,
                    ["scope"] = "https://graph.microsoft.com/.default"
                })
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
                throw new SyncProblem((int)response.StatusCode is 400 or 401 or 403 ? "signin" : "temporary", Retry(response), true);
            var json = await Json(response, token);
            return (json.GetProperty("access_token").GetString()!, DateTime.UtcNow.AddSeconds(json.GetProperty("expires_in").GetInt32()));
        }, token);
    }

    private static bool NoData(JsonElement json) => json.ValueKind == JsonValueKind.Object &&
        ((json.TryGetProperty("code", out var code) && code.ToString() == "5000") ||
         (json.TryGetProperty("error", out var error) && NoData(error)));

    internal async Task<(string? Id, JsonElement? Manifest, TimeSpan? Delay)> Step(string period, string currency,
        string? operation, CancellationToken token)
    {
        if (operation != null && !Regex.IsMatch(operation, @"\A[A-Za-z0-9_-]{1,200}\z")) throw new SyncProblem("invalid");
        using var request = operation == null
            ? new HttpRequestMessage(HttpMethod.Post, Root + "usage/unbilled/export")
            { Content = JsonContent.Create(new { currencyCode = currency, billingPeriod = period, attributeSet = "full" }) }
            : new HttpRequestMessage(HttpMethod.Get, Operations + operation);
        var bearer = await Bearer(token);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        await CheckEnabled();
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var retry = Retry(response);
        // A token issued before consent lacks the role. Ask for a new one next time.
        if ((int)response.StatusCode is 401 or 403) cache.Remove(bearer);
        if ((int)response.StatusCode is 401 or 403) throw new SyncProblem("permission", retry);
        if ((int)response.StatusCode == 404 && operation == null) return default;
        if ((int)response.StatusCode is 404 or 410) throw new SyncProblem("expired", retry);
        if (!response.IsSuccessStatusCode)
        {
            try { if (NoData(await Json(response, token))) return default; }
            // A broken or stalled error body must not hide the status and its waiting time.
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is JsonException or HttpRequestException or IOException or OperationCanceledException) { }
            throw new SyncProblem((int)response.StatusCode == 400 ? "rejected" : "temporary", retry);
        }
        if (operation == null)
        {
            var location = response.Headers.Location?.OriginalString;
            if (response.StatusCode != HttpStatusCode.Accepted || location == null ||
                !location.StartsWith(Operations, StringComparison.Ordinal) ||
                !Regex.IsMatch(location[Operations.Length..], @"\A[A-Za-z0-9_-]{1,200}\z")) throw new SyncProblem("invalid");
            return (location[Operations.Length..], null, retry);
        }
        var body = await Json(response, token);
        if (NoData(body)) return default;
        // Microsoft documents both success words, and the manifest inline or as a navigation link.
        var status = body.GetProperty("status").GetString();
        if (status is "succeeded" or "completed" && !body.TryGetProperty("resourceLocation", out _))
        {
            const string manifests = Root + "manifests/";
            var link = body.GetProperty("resourceLocation" + NavigationLink).GetString();
            if (link == null || !link.StartsWith(manifests, StringComparison.Ordinal) ||
                !Regex.IsMatch(link[manifests.Length..], @"\A[A-Za-z0-9_-]{1,200}\z")) throw new SyncProblem("invalid");
            using var get = new HttpRequestMessage(HttpMethod.Get, link);
            get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            await CheckEnabled();
            using var manifest = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)manifest.StatusCode is 401 or 403) cache.Remove(bearer);
            if ((int)manifest.StatusCode is 401 or 403) throw new SyncProblem("permission", Retry(manifest));
            if ((int)manifest.StatusCode is 404 or 410) throw new SyncProblem("expired", Retry(manifest));
            if (!manifest.IsSuccessStatusCode) throw new SyncProblem("temporary", Retry(manifest));
            return (null, await Json(manifest, token), null);
        }
        return status switch
        {
            "succeeded" or "completed" => (null, body.GetProperty("resourceLocation"), null),
            "running" or "notStarted" => (operation, null, retry ?? TimeSpan.FromSeconds(10)),
            _ => throw new SyncProblem("failed", retry)
        };
    }

    internal async Task Download(JsonElement manifest, List<FileStream> parts, CancellationToken token)
    {
        if (manifest.GetProperty("partnerTenantId").GetGuid() != Tenant ||
            manifest.GetProperty("dataFormat").GetString() != "compressedJSON") throw new SyncProblem("invalid");
        var blobs = manifest.GetProperty("blobs");
        if (blobs.GetArrayLength() > 128 || blobs.GetArrayLength() != manifest.GetProperty("blobCount").GetInt32())
            throw new SyncProblem("invalid");
        if (blobs.GetArrayLength() == 0) return;
        var root = manifest.GetProperty("rootDirectory").GetString()!;
        var sas = manifest.GetProperty("sasToken").GetString()!.TrimStart('?');
        if (!Uri.TryCreate(root, UriKind.Absolute, out var host) || host.Scheme != "https" || !host.IsDefaultPort ||
            !host.Host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase) || host.UserInfo != "" ||
            host.Query != "" || host.Fragment != "" || sas.Length == 0 || sas.Contains('#')) throw new SyncProblem("invalid");
        var names = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var blob in blobs.EnumerateArray())
        {
            var name = blob.GetProperty("name").GetString()!;
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_-][A-Za-z0-9._-]{0,254}\z") || !names.Add(name))
                throw new SyncProblem("invalid");
        }
        foreach (var name in names)
        {
            var url = new Uri(host.AbsoluteUri.TrimEnd('/') + "/" + name + "?" + sas);
            if (url.Authority != host.Authority) throw new SyncProblem("invalid");
            await CheckEnabled();
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new SyncProblem((int)response.StatusCode is 403 or 410 ? "expired" : "temporary", Retry(response));
            if (response.Content.Headers.ContentLength is not long length || length is < 18 or > PriceListReader.MaxFile ||
                (total += length) > 512L * 1024 * 1024) throw new SyncProblem("invalid");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var part = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
            parts.Add(part);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[65536];
            while (await stream.ReadAsync(buffer, timeout.Token) is var n && n > 0)
            {
                if (part.Position + n > length) throw new SyncProblem("invalid");
                await part.WriteAsync(buffer.AsMemory(0, n), timeout.Token);
            }
            if (part.Length != length) throw new SyncProblem("invalid");
            part.Position = 0;
        }
    }
}

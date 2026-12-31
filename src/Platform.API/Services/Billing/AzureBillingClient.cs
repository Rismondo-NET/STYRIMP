using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services.Billing;

internal sealed class SyncProblem(string code, TimeSpan? retry = null, bool shared = false, string? reason = null) : Exception(code)
{
    /// <summary>A fixed reason checked by AzureSyncReason or PartnerInvoiceFailure.</summary>
    internal string? Reason => reason;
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
    internal TimeSpan BodyTimeout { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>A stalled file ends after this long.</summary>
    internal TimeSpan FileTimeout { get; init; } = TimeSpan.FromMinutes(3);
    /// <summary>All files of one export together. Without it 128 slow files could each use their own limit.</summary>
    internal TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>Counts both download limits.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    private readonly IntegrationGraphToken credential = new(http, config, secrets, cache);

    private Task<JsonElement> Json(HttpResponseMessage response, CancellationToken token) =>
        IntegrationGraphToken.Json(response, BodyTimeout, token);

    private async Task<string> Bearer(CancellationToken token)
    {
        try { return await credential.Bearer(CheckEnabled, BodyTimeout, token); }
        catch (GraphSignInProblem problem)
        {
            throw new SyncProblem(problem.Message, problem.Retry, problem.Status != null);
        }
    }

    internal static SyncProblem Invalid(string reason) => new("invalid", reason: reason);

    // Anything unexpected in an answer is refused with the stage that read it. Its text stays out of the error.
    private static async Task<T> Read<T>(string reason, Func<Task<T>> read)
    {
        try { return await read(); }
        catch (Exception ex) when (ex.InnerException is not DbException &&
            ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or UriFormatException)
        {
            throw Invalid(reason);
        }
    }

    private static bool NoData(JsonElement json) => json.ValueKind == JsonValueKind.Object &&
        ((json.TryGetProperty("code", out var code) && code.ToString() == "5000") ||
         (json.TryGetProperty("error", out var error) && NoData(error)));

    internal async Task<(string? Id, JsonElement? Manifest, TimeSpan? Delay)> Step(string period, string currency,
        string? operation, CancellationToken token, string? invoiceId = null)
    {
        if (operation != null && !Regex.IsMatch(operation, @"\A[A-Za-z0-9_-]{1,200}\z")) throw Invalid("operation-answer");
        using var request = operation == null
            ? invoiceId != null
                ? new HttpRequestMessage(HttpMethod.Post, Root + "reconciliation/billed/export")
                { Content = JsonContent.Create(new { invoiceId, attributeSet = "full" }) }
                : new HttpRequestMessage(HttpMethod.Post, Root + "usage/unbilled/export")
                { Content = JsonContent.Create(new { currencyCode = currency, billingPeriod = period, attributeSet = "full" }) }
            : new HttpRequestMessage(HttpMethod.Get, Operations + operation);
        var bearer = invoiceId == null ? await Bearer(token) : await Read("signin-answer", () => Bearer(token));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        await CheckEnabled();
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        var retry = IntegrationGraphToken.Retry(response);
        // A token issued before consent lacks the role. Ask for a new one next time.
        if ((int)response.StatusCode is 401 or 403) cache.Remove(bearer);
        if ((int)response.StatusCode is 401 or 403) throw new SyncProblem("permission", retry);
        if ((int)response.StatusCode == 404 && operation == null && invoiceId == null) return default;
        if ((int)response.StatusCode is 404 or 410) throw new SyncProblem("expired", retry);
        if (!response.IsSuccessStatusCode)
        {
            try { if (invoiceId == null && NoData(await Json(response, token))) return default; }
            // A broken or stalled error body must not hide the status and its waiting time.
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is JsonException or HttpRequestException or IOException or OperationCanceledException) { }
            throw new SyncProblem((int)response.StatusCode == 400 ? "rejected" : "temporary", retry,
                reason: invoiceId != null && (int)response.StatusCode == 429 ? "invoice-throttled" : null);
        }
        if (operation == null)
        {
            var location = response.Headers.Location?.OriginalString;
            if (response.StatusCode != HttpStatusCode.Accepted || location == null ||
                !location.StartsWith(Operations, StringComparison.Ordinal) ||
                !Regex.IsMatch(location[Operations.Length..], @"\A[A-Za-z0-9_-]{1,200}\z")) throw Invalid("export-link");
            return (location[Operations.Length..], null, retry);
        }
        var body = await Read("operation-answer", () => Json(response, token));
        if (NoData(body))
        {
            if (invoiceId != null) throw new SyncProblem("invalid", retry, reason: "no-data");
            return default;
        }
        var status = await Read("operation-answer", () => Task.FromResult(body.GetProperty("status").GetString()?.ToLowerInvariant()));
        switch (status)
        {
            // Microsoft documents both success words.
            case "succeeded" or "completed": break;
            case "running" or "notstarted": return (operation, null, retry ?? TimeSpan.FromSeconds(10));
            case null: throw Invalid("operation-answer");
            default: throw new SyncProblem("failed", retry);
        }
        // It also documents the manifest inside the answer, as a navigation link and as a plain address.
        var inside = body.TryGetProperty("resourceLocation", out var resource) && resource.ValueKind == JsonValueKind.Object;
        if (inside && (resource.TryGetProperty("rootDirectory", out _) || resource.TryGetProperty("blobs", out _))) return (null, resource, null);
        var link = body.TryGetProperty("resourceLocation" + NavigationLink, out var navigation) ? navigation : resource;
        if (invoiceId != null && !inside && link.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw Invalid("manifest-missing");
        if (link.ValueKind != JsonValueKind.String) throw Invalid(inside ? "manifest-answer" : "manifest-link");
        using var get = new HttpRequestMessage(HttpMethod.Get, ManifestAddress(link.GetString()!));
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        await CheckEnabled();
        using var manifest = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, token);
        if ((int)manifest.StatusCode is 401 or 403) cache.Remove(bearer);
        if ((int)manifest.StatusCode is 401 or 403) throw new SyncProblem("permission", IntegrationGraphToken.Retry(manifest), reason: "manifest-refused");
        if ((int)manifest.StatusCode is 404 or 410) throw new SyncProblem("expired", IntegrationGraphToken.Retry(manifest), reason: "manifest-expired");
        if (!manifest.IsSuccessStatusCode) throw new SyncProblem("temporary", IntegrationGraphToken.Retry(manifest));
        return (null, await Read("manifest-answer", () => Json(manifest, token)), null);
    }

    // OData allows relative links and keys in parentheses. The token only ever goes to the manifest address built here.
    private static string ManifestAddress(string link)
    {
        var id = Regex.Match(link, @"\A(?:https://graph\.microsoft\.com/v1\.0/|/v1\.0/)?reports/partners/billing/manifests(?:/([A-Za-z0-9_-]{1,200})|\('([A-Za-z0-9_-]{1,200})'\))\z");
        return id.Success ? Root + "manifests/" + id.Groups[1].Value + id.Groups[2].Value : throw Invalid("manifest-link");
    }

    // The public endpoints Microsoft documents for a storage account: Blob and Data Lake, each with or without a DNS zone.
    // Exactly one account label, so a look-alike domain or a private link name never matches.
    private static readonly Regex Storage = new(
        @"\A[a-z0-9]{3,24}\.(?:(?:blob|dfs)\.core\.windows\.net|z(?:[0-9]{2}|[1-9])\.(?:blob|dfs)\.storage\.azure\.net)\z",
        RegexOptions.CultureInvariant);

    // Microsoft also delivers exports through Azure Front Door. Like a storage account, such a name does not show who owns it.
    // What makes an address trustworthy is its source: the manifest of our own export, read from graph.microsoft.com with our
    // token, as Microsoft documents. No other caller, setting or file can supply it. This pattern only limits where that may
    // lead: one endpoint, at most one Front Door zone. The download carries no token of ours and follows no redirect.
    private static readonly Regex FrontDoor = new(
        @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.(?:[a-z][0-9]{2}\.)?azurefd\.net\z", RegexOptions.CultureInvariant);

    private static (List<string> Names, Uri? Root, string Sas) Files(JsonElement manifest, Guid tenant)
    {
        if (manifest.GetProperty("partnerTenantId").GetGuid() != tenant) throw Invalid("manifest-tenant");
        // Two names for the same thing in Microsoft's documentation: gzip files with one JSON object per line.
        if (manifest.GetProperty("dataFormat").GetString()?.ToLowerInvariant() is not ("compressedjson" or "compressedjsonlines"))
            throw Invalid("manifest-format");
        var blobs = manifest.GetProperty("blobs");
        if (blobs.GetArrayLength() > 128 || blobs.GetArrayLength() != manifest.GetProperty("blobCount").GetInt32())
            throw Invalid("manifest-files");
        if (blobs.GetArrayLength() == 0) return ([], null, "");
        var names = new List<string>();
        foreach (var blob in blobs.EnumerateArray())
        {
            var name = blob.GetProperty("name").GetString() ?? "";
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_-][A-Za-z0-9._-]{0,254}\z") || names.Contains(name)) throw Invalid("manifest-files");
            names.Add(name);
        }
        if (!manifest.TryGetProperty("rootDirectory", out var address) || !Uri.TryCreate(address.GetString(), UriKind.Absolute, out var host) || host.Scheme != "https" ||
            !host.IsDefaultPort || host.UserInfo != "" || host.Query != "" || host.Fragment != "") throw Invalid("manifest-address");
        var frontDoor = FrontDoor.IsMatch(host.Host);
        if (!frontDoor && !Storage.IsMatch(host.Host)) throw Invalid(AzureSyncReason.StorageHost(host));
        var sas = manifest.TryGetProperty("sasToken", out var key) ? key.GetString()?.TrimStart('?') ?? "" : "";
        if (sas.Length == 0 || sas.Contains('#') || frontDoor && !Regex.IsMatch(sas, @"(?:\A|&)sig=[^&]")) throw Invalid("manifest-access");
        return (names, host, sas);
    }

    internal long MaxFile { get; init; } = PriceListReader.MaxFile;
    internal long MaxTotal { get; init; } = 512L * 1024 * 1024;

    internal async Task<long> Download(JsonElement manifest, List<FileStream> parts, CancellationToken token)
    {
        var tenant = IntegrationGraphToken.TenantId(config) ?? throw new SyncProblem("signin");
        var (names, host, sas) = await Read("manifest-answer", () => Task.FromResult(Files(manifest, tenant)));
        long total = 0;
        // Nothing is published until every file has arrived, so ending early never stores a part of a month.
        using var wholeLimit = new CancellationTokenSource(DownloadTimeout, Clock);
        using var whole = CancellationTokenSource.CreateLinkedTokenSource(token, wholeLimit.Token);
        foreach (var name in names)
        {
            var url = new Uri(host!.AbsoluteUri.TrimEnd('/') + "/" + name + "?" + sas);
            if (url.Authority != host.Authority) throw Invalid("manifest-address");
            await CheckEnabled();
            // The file limit also covers the wait for the headers.
            using var fileLimit = new CancellationTokenSource(FileTimeout, Clock);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(whole.Token, fileLimit.Token);
            // A limit can pass while a call still succeeds, so every transfer step asks again. The caller's own
            // cancellation stays a cancellation.
            void Within()
            {
                token.ThrowIfCancellationRequested();
                if (wholeLimit.IsCancellationRequested) throw new SyncProblem("temporary", reason: "download-too-slow");
                if (fileLimit.IsCancellationRequested) throw new SyncProblem("temporary", reason: "download-interrupted");
            }
            // A broken connection or a passed limit. Its message can name the address, so it goes no further.
            async Task<T> Transfer<T>(Func<Task<T>> read)
            {
                try { return await read(); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    Within();
                    throw new SyncProblem("temporary", reason: "download-interrupted");
                }
            }
            // Also covers a limit that passed during the check above: no request is sent then.
            Within();
            using var response = await Transfer(() => http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token));
            token.ThrowIfCancellationRequested();
            // A refusal keeps its own reason and waiting time, also when it arrives after a limit.
            if (response.StatusCode != HttpStatusCode.OK)
                throw (int)response.StatusCode is 403 or 410
                    ? new SyncProblem("expired", IntegrationGraphToken.Retry(response), reason: "download-refused")
                    : new SyncProblem("temporary", IntegrationGraphToken.Retry(response), reason: "download-interrupted");
            Within();
            // A proxy may leave the length out. The limits then apply while reading. Without a length only a chunked answer
            // or HTTP/2 shows where the file ends. A plain connection that just closes could be cut between two gzip members.
            var stated = response.Content.Headers.ContentLength;
            var length = stated ?? Math.Min(MaxFile, MaxTotal - total);
            if (stated == null && response.Headers.TransferEncodingChunked != true && response.Version.Major < 2 ||
                stated != null && (length < 18 || length > MaxFile || total + length > MaxTotal)) throw Invalid("file-size");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var part = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
            parts.Add(part);
            await using var stream = await Transfer(() => response.Content.ReadAsStreamAsync(timeout.Token));
            Within();
            var buffer = new byte[65536];
            while (true)
            {
                var n = await Transfer(() => stream.ReadAsync(buffer, timeout.Token).AsTask());
                Within();
                if (n == 0) break;
                if (part.Position + n > length) throw Invalid("file-size");
                await part.WriteAsync(buffer.AsMemory(0, n), token);
                Within();
            }
            if (part.Length < 18 || stated != null && part.Length != length) throw Invalid("file-size");
            total += part.Length;
            part.Position = 0;
            Within();
        }
        return total;
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

public sealed partial class PartnerCenterAdapter(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<PartnerCenterAdapter> logger,
    IRuntimeClientSecrets clientSecrets,
    PartnerCenterTokenCache tokenCache,
    InventoryRefresh? refresh = null) : IPartnerCenterAdapter, IDisposable
{
    private readonly HttpClient _httpClient = httpClientFactory.CreateClient("PartnerCenter");
    private readonly ILogger<PartnerCenterAdapter> _logger = logger;
    private readonly string _tokenEndpoint = $"https://login.microsoftonline.com/{configuration["PartnerCenter:TenantId"] ?? throw new InvalidOperationException("PartnerCenter:TenantId required")}/oauth2/v2.0/token";
    private readonly string _partnerCenterApiUrl = "https://api.partnercenter.microsoft.com/v1";

    private static readonly JsonSerializerOptions WriteJsonSerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<PartnerCenterCustomerResult> GetCustomerByTenantAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await SendGetAsync($"/customers/{Uri.EscapeDataString(tenantId)}", cancellationToken: cancellationToken);
            return ParseCustomerResponse(response.Body);
        }
        catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new PartnerCenterCustomerResult { IsCustomer = false };
        }
        catch (PartnerCenterAuthorizationException ex)
        {
            return new PartnerCenterCustomerResult
            {
                IsCustomer = false,
                ProviderErrorRaw = ex.ProviderErrorRaw,
                IsTransientError = true,
                IsCredentialRejected = true
            };
        }
        catch (PartnerCenterApiException ex)
        {
            return new PartnerCenterCustomerResult
            {
                IsCustomer = false,
                ProviderErrorRaw = ex.ProviderErrorRaw,
                IsTransientError = ex.StatusCode is null || ex.StatusCode >= HttpStatusCode.InternalServerError
                    || ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout,
                IsThrottled = ex.StatusCode == HttpStatusCode.TooManyRequests,
                RetryAfter = ex.StatusCode == HttpStatusCode.TooManyRequests ? RetryAdvice.Seconds(ex.RetryAfter) : null
            };
        }
        catch (HttpRequestException ex)
        {
            return new PartnerCenterCustomerResult { IsCustomer = false, ProviderErrorRaw = $"Network error: {ex.Message}", IsTransientError = true };
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new PartnerCenterCustomerResult { IsCustomer = false, ProviderErrorRaw = $"Timeout: {ex.Message}", IsTransientError = true };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // An unreadable answer says nothing about the customer, so it must not count as a refusal.
            return new PartnerCenterCustomerResult { IsCustomer = false, ProviderErrorRaw = $"Unreadable answer: {ex.Message}", IsTransientError = true };
        }
    }

    public async Task<IReadOnlyCollection<PartnerCenterSubscriptionResult>> GetSubscriptionsAsync(string customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetPagedCollectionAsync(
            $"/customers/{Uri.EscapeDataString(customerId)}/subscriptions",
            ParseSubscription,
            cancellationToken,
            everyItemRequired: true, rejectDuplicates: true);
        SubscriptionIds(subscriptions);
        return subscriptions;
    }

    internal static HashSet<string> SubscriptionIds(IReadOnlyCollection<PartnerCenterSubscriptionResult> subscriptions)
    {
        var ids = subscriptions.Select(s => s.Id).ToHashSet(SubscriptionIdComparer.Instance);
        if (ids.Count != subscriptions.Count) throw new PartnerCenterApiException("Partner Center returned duplicate subscriptions.", null);
        return ids;
    }

    /// <summary>The same GUID can be written in several formats. Other IDs are compared as they are, ignoring case.</summary>
    public sealed class SubscriptionIdComparer : IEqualityComparer<string>
    {
        public static readonly SubscriptionIdComparer Instance = new();
        // The formats that differ only in punctuation. The request history is filtered by the same rule in SQL.
        private static readonly string[] Formats = ["D", "N", "B", "P"];
        private static string Key(string id)
        {
            foreach (var format in Formats)
                if (Guid.TryParseExact(id, format, out var guid)) return guid.ToString();
            return id;
        }
        public bool Equals(string? x, string? y) => x == null || y == null ? x == y
            : string.Equals(Key(x), Key(y), StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(string id) => StringComparer.OrdinalIgnoreCase.GetHashCode(Key(id));
    }

    public Task<IReadOnlyCollection<PartnerCenterCatalogProductResult>> GetCatalogProductsAsync(string country, string targetView, string? targetSegment = null, CancellationToken cancellationToken = default)
    {
        var path = $"/products?country={Uri.EscapeDataString(country)}&targetView={Uri.EscapeDataString(targetView)}";
        if (!string.IsNullOrWhiteSpace(targetSegment))
        {
            path += $"&targetSegment={Uri.EscapeDataString(targetSegment)}";
        }

        return GetPagedCollectionAsync(path, ParseCatalogProduct, cancellationToken);
    }

    public Task<IReadOnlyCollection<PartnerCenterCatalogSkuResult>> GetCatalogSkusAsync(string productId, string country, CancellationToken cancellationToken = default)
    {
        return GetPagedCollectionAsync(
            $"/products/{Uri.EscapeDataString(productId)}/skus?country={Uri.EscapeDataString(country)}",
            ParseCatalogSku,
            cancellationToken);
    }

    public Task<IReadOnlyCollection<PartnerCenterCatalogAvailabilityResult>> GetCatalogAvailabilitiesAsync(string productId, string skuId, string country, CancellationToken cancellationToken = default)
    {
        return GetPagedCollectionAsync(
            $"/products/{Uri.EscapeDataString(productId)}/skus/{Uri.EscapeDataString(skuId)}/availabilities?country={Uri.EscapeDataString(country)}",
            ParseCatalogAvailability,
            cancellationToken);
    }

    public Task<PartnerCenterWriteResult> CreateDeviceBatchAsync(string customerId, string batchId, IReadOnlyList<PartnerCenterDeviceRegistrationRequest> devices, CancellationToken cancellationToken = default)
    {
        var payload = new DeviceBatchCreationRequest
        {
            BatchId = batchId,
            Devices = devices
        };

        return SendWriteAsync(
            HttpMethod.Post,
            $"/customers/{Uri.EscapeDataString(customerId)}/deviceBatches",
            payload,
            cancellationToken);
    }

    public Task<PartnerCenterWriteResult> UploadDevicesToExistingBatchAsync(string customerId, string deviceBatchId, IReadOnlyList<PartnerCenterDeviceRegistrationRequest> devices, CancellationToken cancellationToken = default)
    {
        return SendWriteAsync(
            HttpMethod.Post,
            $"/customers/{Uri.EscapeDataString(customerId)}/deviceBatches/{Uri.EscapeDataString(deviceBatchId)}/devices",
            devices,
            cancellationToken);
    }

    public Task<PartnerCenterWriteResult> DeleteDeviceAsync(string customerId, string deviceBatchId, string deviceId, CancellationToken cancellationToken = default)
    {
        return SendWriteAsync(
            HttpMethod.Delete,
            $"/customers/{Uri.EscapeDataString(customerId)}/deviceBatches/{Uri.EscapeDataString(deviceBatchId)}/devices/{Uri.EscapeDataString(deviceId)}",
            payload: null,
            cancellationToken);
    }

    /// <summary>
    /// Reads every page. An answer that is not a collection is a failure, never an empty list, because callers retire
    /// stored records that are not returned. <paramref name="everyItemRequired"/> applies the same rule to a single item.
    /// </summary>
    private async Task<IReadOnlyCollection<T>> GetPagedCollectionAsync<T>(
        string relativePath,
        Func<JsonElement, T?> map,
        CancellationToken cancellationToken,
        bool everyItemRequired = false, bool rejectDuplicates = false)
        where T : class
    {
        var items = new List<T>();
        string? continuationToken = null;
        var seekNext = false;

        do
        {
            var response = await SendGetAsync(relativePath, continuationToken, seekNext, cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(response.Body, new JsonDocumentOptions { AllowDuplicateProperties = !rejectDuplicates });
                foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
                {
                    var mapped = map(item);
                    if (mapped is not null)
                    {
                        items.Add(mapped);
                    }
                    else if (everyItemRequired)
                    {
                        throw new FormatException("An item has no ID.");
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new PartnerCenterApiException("Partner Center returned an unreadable answer.", $"{ex.GetType().Name}: {ex.Message}");
            }

            continuationToken = response.ContinuationToken;
            seekNext = !string.IsNullOrWhiteSpace(continuationToken);
        }
        while (!string.IsNullOrWhiteSpace(continuationToken));

        return items;
    }

    private (string Path, string? Token)? NextPage(string path, JsonElement root, string? token,
        Func<PartnerCenterApiException> unreadable)
    {
        // Compare one decoded segment at a time. An escaped slash must not change the route.
        static bool SamePath(string actual, string expected) =>
            actual.Split('/').Select(Uri.UnescapeDataString).SequenceEqual(
                expected.Split('/').Select(Uri.UnescapeDataString), StringComparer.OrdinalIgnoreCase);

        void AddToken(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || (token is not null && token != value))
            {
                throw unreadable();
            }
            token = value;
        }

        if (token is not null) AddToken(token);
        if (root.TryGetProperty("continuationToken", out var bodyToken) && bodyToken.ValueKind != JsonValueKind.Null
            && !bodyToken.ValueEquals(""))
        {
            AddToken(bodyToken.GetString());
        }

        var query = "";
        if (root.TryGetProperty("links", out var links) && links.ValueKind != JsonValueKind.Null
            && links.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null)
        {
            // Never forward an arbitrary URL, method or headers with the integration token.
            var expected = new Uri(_partnerCenterApiUrl + path);
            var uri = ReadId(next, "uri");
            if (uri is null || !Uri.TryCreate(expected, uri, out var target)
                || target.Scheme != expected.Scheme || target.Authority != expected.Authority
                || target.UserInfo.Length != 0 || target.Fragment.Length != 0
                || !(SamePath(target.AbsolutePath, expected.AbsolutePath) || SamePath(target.AbsolutePath, path))
                || (next.TryGetProperty("method", out var method) && !string.Equals(method.GetString() ?? "GET", "GET", StringComparison.OrdinalIgnoreCase)))
            {
                throw unreadable();
            }

            query = target.Query;
            if (next.TryGetProperty("headers", out var headers) && headers.ValueKind != JsonValueKind.Null)
            {
                foreach (var header in headers.EnumerateArray())
                {
                    if (!string.Equals(ReadId(header, "key"), "MS-ContinuationToken", StringComparison.OrdinalIgnoreCase))
                        throw unreadable();
                    AddToken(ReadId(header, "value"));
                }
            }
            if (query.Length == 0 && token is null) throw unreadable();
        }

        if (token is not null && query.Length == 0) query = "?seekOperation=Next";
        return query.Length == 0 ? null : (path + query, token);
    }

    private async Task<PartnerCenterHttpResponse> SendGetAsync(
        string relativePath,
        string? continuationToken = null,
        bool seekNext = false,
        CancellationToken cancellationToken = default,
        int maxAttempts = 5)
    {
        // A person's request shares one waiting budget over all its reads. Jobs and automatic reads have their own.
        var person = InteractiveWait.Current;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var signingIn = false;
            // Also ends a slow answer, so several attempts cannot add up to minutes.
            using var overall = person == null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                if (person != null)
                {
                    await person.BeforeRequestAsync(cancellationToken);
                    overall!.CancelAfter(person.Remaining);
                }
                signingIn = IsDeviceGroupPath(relativePath) || IsCustomerLookupPath(relativePath);
                var ct = overall?.Token ?? cancellationToken;
                var token = await AcquireTokenAsync(ct);
                signingIn = false;
                var requestUri = BuildRequestUri(relativePath, seekNext);

                using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (!string.IsNullOrWhiteSpace(continuationToken))
                {
                    request.Headers.TryAddWithoutValidation("MS-ContinuationToken", continuationToken);
                }

                if (refresh != null) await refresh.BeforeRequestAsync(ct);
                // Another read of this request, or the sign-in just now, may have been told to wait. Nothing is sent before that time.
                if (person != null) await person.BeforeRequestAsync(ct);
                using var response = await _httpClient.SendAsync(request, ct);
                var body = await response.Content.ReadAsStringAsync(ct);

                if (response.IsSuccessStatusCode)
                {
                    var tokens = response.Headers.TryGetValues("MS-ContinuationToken", out var headerValues)
                        ? headerValues.ToArray() : [];
                    return new PartnerCenterHttpResponse(body, tokens.FirstOrDefault(), response.Headers.RetryAfter?.ToString(),
                        response.StatusCode, tokens.Length > 1);
                }

                refresh?.Pause(response.Headers.RetryAfter?.ToString(), response.StatusCode == HttpStatusCode.TooManyRequests);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    tokenCache.Remove(token);
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new PartnerCenterAuthorizationException(
                        "Partner Center refused the request. Check the app permissions and the partner relationship.",
                        $"{(int)response.StatusCode} - {body}",
                        response.StatusCode);
                }

                // A person waits only as long as the shared budget allows. Anything longer is answered with the time to try again.
                if (person != null && ShouldRetry(response.StatusCode))
                {
                    var asked = response.Headers.RetryAfter;
                    var delay = GetRetryDelay(asked, attempt, person.Now);
                    var until = person.Now + delay;
                    var named = RetryAdvice.Parse(asked?.ToString(), person.Now) != null;
                    // A person is told to wait in both cases, so a 503 with a time is classified here once.
                    var status = named && response.StatusCode == HttpStatusCode.ServiceUnavailable ? HttpStatusCode.TooManyRequests : response.StatusCode;
                    // Whatever else this request reads must not start before Microsoft's time either.
                    if (named || status == HttpStatusCode.TooManyRequests) person.Hold(until, named);
                    if (attempt < maxAttempts && person.TryReserve(until))
                    {
                        _logger.LogWarning(
                            "Partner Center request returned {StatusCode}. Retrying in {DelaySeconds}s (attempt {Attempt}/{MaxAttempts}).",
                            (int)response.StatusCode, delay.TotalSeconds, attempt, maxAttempts);
                        await person.WaitUntilAsync(until, cancellationToken);
                        continue;
                    }

                    // Without a named time the provider gave no advice. The one minute default is applied where the answer is written.
                    var advice = named ? RetryAdvice.Seconds(until - person.Now) : null;
                    throw new PartnerCenterApiException(
                        $"Partner Center request failed with status {(int)response.StatusCode}.",
                        $"{(int)response.StatusCode} - {body}", status, advice);
                }

                // An automatic read waits out the shared pause. A shorter sleep would only end in it and hide the failure.
                var pause = InventoryRefresh.IsAutomatic && response is { StatusCode: HttpStatusCode.TooManyRequests, Headers.RetryAfter: null }
                    ? InventoryRefresh.DefaultPause : GetRetryDelay(response.Headers.RetryAfter, attempt);
                if (ShouldRetry(response.StatusCode) && attempt < maxAttempts && InventoryRefresh.TryWait(pause))
                {
                    _logger.LogWarning(
                        "Partner Center request returned {StatusCode}. Retrying in {DelaySeconds}s (attempt {Attempt}/{MaxAttempts}).",
                        (int)response.StatusCode,
                        pause.TotalSeconds,
                        attempt,
                        maxAttempts);
                    await Task.Delay(pause, cancellationToken);
                    continue;
                }

                throw new PartnerCenterApiException(
                    $"Partner Center request failed with status {(int)response.StatusCode}.",
                    $"{(int)response.StatusCode} - {body}",
                    response.StatusCode, response.Headers.RetryAfter?.ToString());
            }
            // Only a refused or unreadable sign-in points to the app registration. Throttling keeps
            // its Retry-After, and connection failures are retried like any other read.
            catch (Exception ex) when (signingIn && (
                ex is PartnerCenterApiException { StatusCode: not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) } ||
                ex is HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                    and not HttpStatusCode.RequestTimeout }))
            {
                throw new PartnerCenterAuthorizationException("Partner Center sign-in failed.", null,
                    (ex as HttpRequestException)?.StatusCode ?? HttpStatusCode.BadGateway);
            }
            catch (HttpRequestException) when (attempt < maxAttempts && CanRetry(person, attempt, out _))
            {
                var delay = Backoff(person, attempt);
                _logger.LogWarning("Partner Center network failure. Retrying in {DelaySeconds}s (attempt {Attempt}/{MaxAttempts}).", delay.TotalSeconds, attempt, maxAttempts);
                await WaitAsync(person, delay, cancellationToken);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < maxAttempts && CanRetry(person, attempt, out _))
            {
                var delay = Backoff(person, attempt);
                _logger.LogWarning("Partner Center timeout. Retrying in {DelaySeconds}s (attempt {Attempt}/{MaxAttempts}).", delay.TotalSeconds, attempt, maxAttempts);
                await WaitAsync(person, delay, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                throw new PartnerCenterApiException("Partner Center could not be reached.", $"Network error: {ex.Message}");
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PartnerCenterApiException("Partner Center did not answer in time.", $"Timeout: {ex.Message}");
            }
        }

        throw new PartnerCenterApiException("Partner Center request failed after retry attempts.", null);
    }

    // A connection failure has no Retry-After. Its short pause counts against the same budget for a person.
    private static bool CanRetry(InteractiveWait? person, int attempt, out TimeSpan delay)
    {
        delay = GetRetryDelay(null, attempt);
        return person == null ? InventoryRefresh.TryWait(delay) : person.TryReserve(person.Now + delay);
    }

    private static TimeSpan Backoff(InteractiveWait? person, int attempt) => GetRetryDelay(null, attempt, person?.Now);

    private static Task WaitAsync(InteractiveWait? person, TimeSpan delay, CancellationToken token) =>
        person == null ? Task.Delay(delay, token) : person.WaitUntilAsync(person.Now + delay, token);

    private static PartnerCenterCatalogProductResult? ParseCatalogProduct(JsonElement element)
    {
        var id = ReadOptionalString(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return new PartnerCenterCatalogProductResult
        {
            Id = id,
            Title = ReadOptionalString(element, "title") ?? ReadOptionalString(element, "name"),
            ProductTypeId = ReadNestedOptionalString(element, "productType", "id"),
            ProductTypeDisplayName = ReadNestedOptionalString(element, "productType", "displayName"),
            PublisherName = ReadNestedOptionalString(element, "publisher", "name") ?? ReadOptionalString(element, "publisherName")
        };
    }

    private static PartnerCenterCatalogSkuResult? ParseCatalogSku(JsonElement element)
    {
        var id = ReadOptionalString(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return new PartnerCenterCatalogSkuResult
        {
            Id = id,
            ProductId = ReadOptionalString(element, "productId") ?? string.Empty,
            Title = ReadOptionalString(element, "title") ?? ReadOptionalString(element, "name"),
            MinimumQuantity = ReadOptionalInt32(element, "minimumQuantity"),
            MaximumQuantity = ReadOptionalInt32(element, "maximumQuantity")
        };
    }

    private static PartnerCenterCatalogAvailabilityResult? ParseCatalogAvailability(JsonElement element)
    {
        var id = ReadOptionalString(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return new PartnerCenterCatalogAvailabilityResult
        {
            Id = id,
            ProductId = ReadOptionalString(element, "productId"),
            SkuId = ReadOptionalString(element, "skuId"),
            CatalogItemId = ReadOptionalString(element, "catalogItemId"),
            Segment = ReadOptionalString(element, "segment"),
            Country = ReadOptionalString(element, "country"),
            CurrencyCode = ReadNestedOptionalString(element, "defaultCurrency", "code"),
            IsPurchasable = ReadOptionalBoolean(element, "isPurchasable"),
            IsRenewable = ReadOptionalBoolean(element, "isRenewable"),
            Terms = ReadCatalogTerms(element)
        };
    }

    private static IReadOnlyCollection<PartnerCenterCatalogTermResult> ReadCatalogTerms(JsonElement element)
    {
        if (!element.TryGetProperty("terms", out var terms) || terms.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<PartnerCenterCatalogTermResult>();
        }

        var results = new List<PartnerCenterCatalogTermResult>();
        foreach (var term in terms.EnumerateArray())
        {
            var id = ReadOptionalString(term, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            results.Add(new PartnerCenterCatalogTermResult
            {
                Id = id,
                Duration = ReadOptionalString(term, "duration"),
                BillingCycle = ReadOptionalString(term, "billingCycle"),
                Description = ReadOptionalString(term, "description")
            });
        }

        return results;
    }

    private static PartnerCenterSubscriptionResult? ParseSubscription(JsonElement element)
    {
        var id = ReadId(element, "id")?.Trim();
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        string? ReadNestedOptionalString(JsonElement root, params string[] path)
        {
            var current = root;
            foreach (var part in path)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
                {
                    return null;
                }
            }

            return current.ValueKind switch
            {
                JsonValueKind.String => current.GetString(),
                JsonValueKind.Number => current.GetRawText(),
                JsonValueKind.True => bool.TrueString,
                JsonValueKind.False => bool.FalseString,
                _ => null
            };
        }

        bool? ReadNestedOptionalBoolean(JsonElement root, params string[] path)
        {
            var current = root;
            foreach (var part in path)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
                {
                    return null;
                }
            }

            if (current.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return current.GetBoolean();
            }

            if (current.ValueKind == JsonValueKind.String && bool.TryParse(current.GetString(), out var parsed))
            {
                return parsed;
            }

            return null;
        }

        var offerName = ReadNestedOptionalString(element, "offerName")
            ?? ReadNestedOptionalString(element, "offerName", "friendlyName")
            ?? ReadNestedOptionalString(element, "offerName", "value");
        var friendlyName = ReadOptionalString(element, "friendlyName") ?? offerName;
        var offerId = ReadNestedOptionalString(element, "offerId") ?? ReadNestedOptionalString(element, "offerId", "value");
        var skuId = ReadNestedOptionalString(element, "offerId", "sku", "id")
            ?? ReadNestedOptionalString(element, "skuId")
            ?? ReadNestedOptionalString(element, "sku", "id");
        var skuPartNumber = ReadNestedOptionalString(element, "offerId", "sku", "name")
            ?? ReadNestedOptionalString(element, "skuPartNumber")
            ?? ReadNestedOptionalString(element, "sku", "name");
        var termDuration = ReadOptionalString(element, "termDuration");
        var billingCycle = ReadOptionalString(element, "billingCycle");
        var status = ReadOptionalString(element, "status");
        var quantity = ReadOptionalInt32(element, "quantity");
        var autoRenewEnabled = ReadNestedOptionalBoolean(element, "autoRenewEnabled") ?? ReadNestedOptionalBoolean(element, "autoRenewEnabled", "value");
        var rawPayload = element.GetRawText();
        // A friendly name is editable. Other Azure products and legacy MS-AZR-0145P are not plans.
        var isAzurePlan = ReadNestedOptionalString(element, "productType", "id") == "Azure"
            && ReadNestedOptionalString(element, "productType", "subType", "id") == "Azure";

        return new PartnerCenterSubscriptionResult
        {
            Id = id,
            OfferId = offerId,
            OfferName = offerName,
            FriendlyName = friendlyName,
            SkuId = skuId,
            SkuPartNumber = skuPartNumber,
            Quantity = quantity,
            Status = status,
            TermDuration = termDuration,
            BillingCycle = billingCycle,
            AutoRenewEnabled = autoRenewEnabled,
            IsAzurePlan = isAzurePlan,
            RawPayload = rawPayload
        };
    }

    private async Task<PartnerCenterWriteResult> SendWriteAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken)
    {
        // Every change at Partner Center goes through this method. Only Device Groups can be changed: orders, carts and
        // subscriptions are refused here whatever the settings say.
        if (!IsDeviceGroupPath(relativePath))
        {
            throw new PartnerCenterApiException("STYRIMP changes nothing at Partner Center except Device Groups.", providerErrorRaw: null, HttpStatusCode.Forbidden);
        }

        if (!DeviceProviderWrites.AreEnabled(configuration))
        {
            throw new PartnerCenterApiException(DeviceProviderWrites.DisabledMessage, providerErrorRaw: null, HttpStatusCode.Forbidden);
        }

        // Only a failure *before* dispatch proves that the device request was never
        // sent. A timeout or 5xx from SendAsync can follow a successful write.
        var token = await AcquireDeviceTokenAsync(cancellationToken);
        var requestUri = BuildRequestUri(relativePath, seekNext: false);

        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            var body = JsonSerializer.Serialize(payload, WriteJsonSerializerOptions);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            tokenCache.Remove(token);
        }

        var responseBody = response.Content is null
            ? null
            : await response.Content.ReadAsStringAsync(cancellationToken);

        return new PartnerCenterWriteResult
        {
            StatusCode = response.StatusCode,
            Body = responseBody,
            Location = response.Headers.Location?.OriginalString ?? GetHeaderValue(response.Headers, "Location"),
            RequestId = GetHeaderValue(response.Headers, "MS-RequestId"),
            CorrelationId = GetHeaderValue(response.Headers, "MS-CorrelationId"),
            RetryAfter = response.Headers.RetryAfter?.Delta is { } delta
                ? Math.Ceiling(delta.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : response.Headers.RetryAfter?.Date?.ToString("R")
        };
    }

    private static string? GetHeaderValue(HttpResponseHeaders headers, string headerName)
    {
        return headers.TryGetValues(headerName, out var values)
            ? values.FirstOrDefault()
            : null;
    }

    private sealed class DeviceBatchCreationRequest
    {
        public string BatchId { get; init; } = string.Empty;
        public IReadOnlyCollection<PartnerCenterDeviceRegistrationRequest> Devices { get; init; } = Array.Empty<PartnerCenterDeviceRegistrationRequest>();
    }

    private string BuildRequestUri(string relativePath, bool seekNext)
    {
        var absoluteUri = relativePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relativePath
            : $"{_partnerCenterApiUrl}/{(relativePath.StartsWith("/") ? relativePath[1..] : relativePath)}";

        if (!seekNext)
        {
            return absoluteUri;
        }

        return absoluteUri.Contains("?", StringComparison.Ordinal)
            ? $"{absoluteUri}&seekOperation=Next"
            : $"{absoluteUri}?seekOperation=Next";
    }

    private static bool ShouldRetry(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
    }

    private static TimeSpan GetRetryDelay(RetryConditionHeaderValue? retryAfter, int attempt, DateTimeOffset? now = null)
    {
        if (retryAfter?.Delta is { } delta)
        {
            return delta < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var delay = date - (now ?? DateTimeOffset.UtcNow);
            if (delay > TimeSpan.Zero)
            {
                return delay;
            }
        }

        return TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
    }

    private PartnerCenterCustomerResult ParseCustomerResponse(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        return new PartnerCenterCustomerResult
        {
            IsCustomer = true,
            PartnerCenterId = ReadId(root, "id"),
            Name = ReadProfile("companyName"),
            Domain = ReadProfile("domain")
        };

        string? ReadProfile(string name) => ReadNestedOptionalString(root, "companyProfile", name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
    }

    private static PartnerCenterDeviceBatchResult? ParseDeviceBatch(JsonElement element, bool requireComplete)
    {
        var id = ReadId(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var count = DeviceCount(element, "devicesCount", requireComplete);
        var alternate = DeviceCount(element, "deviceCount", requireComplete);
        if (requireComplete && count.HasValue && alternate.HasValue && count != alternate)
            throw IncompleteDeviceList();

        return new PartnerCenterDeviceBatchResult
        {
            Id = id,
            Name = ReadOptionalString(element, "name") ?? id,
            CreationDate = ReadOptionalDateTimeOffset(element, "creationDate"),
            DevicesCount = count ?? alternate,
            DevicesUri = element.TryGetProperty("devicesLink", out var devicesLink)
                ? ReadOptionalString(devicesLink, "uri")
                : null
        };
    }

    private static PartnerCenterBatchDeviceResult? ParseBatchDevice(JsonElement element)
    {
        var id = ReadId(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var explicitProfileId = ReadOptionalString(element, "profileId");
        var explicitPolicyId = ReadOptionalString(element, "policyId");
        var policyAssignments = ReadPolicyAssignments(element);
        // Missing or damaged policy data is not evidence that a device is unassigned.
        var hasProfile = element.TryGetProperty("profileId", out var profile);
        var hasPolicies = element.TryGetProperty("policies", out var policies);
        var readable = (hasProfile || hasPolicies)
            && (!hasProfile || profile.ValueKind == JsonValueKind.Null || ReadId(element, "profileId") != null)
            && (!hasPolicies || ReadablePolicies(policies, explicitProfileId ?? policyAssignments.ProfileDisplay))
            && policyAssignments.ProfileDisplay?.Contains(" / ") != true
            && (!hasProfile || policyAssignments.ProfileDisplay == null || explicitProfileId == policyAssignments.ProfileDisplay);

        return new PartnerCenterBatchDeviceResult
        {
            Id = id,
            SerialNumber = ReadId(element, "serialNumber"),
            ProductKey = ReadId(element, "productKey"),
            HardwareHash = ReadId(element, "hardwareHash"),
            ModelName = ReadId(element, "modelName"),
            OemManufacturerName = ReadId(element, "oemManufacturerName"),
            UploadedBy = ReadOptionalString(element, "uploadedBy"),
            UploadedDate = ReadOptionalDateTimeOffset(element, "uploadedDate"),
            ProfileReadable = readable,
            ProfileId = explicitProfileId ?? policyAssignments.ProfileDisplay,
            PolicyId = explicitPolicyId ?? policyAssignments.PolicyDisplay
        };
    }

    private static bool ReadablePolicies(JsonElement policies, string? profileId)
    {
        if (policies.ValueKind != JsonValueKind.Array) return false;
        foreach (var policy in policies.EnumerateArray())
        {
            if (policy.ValueKind != JsonValueKind.Object || ReadId(policy, "key") is not { } key ||
                !policy.TryGetProperty("value", out var value)) return false;
            // Microsoft returns an explicit null OOBE policy for a device awaiting assignment.
            if (value.ValueKind == JsonValueKind.Null && key.Equals("o_o_b_e", StringComparison.OrdinalIgnoreCase)
                && profileId == null) continue;
            if (ReadId(policy, "value") == null) return false;
        }
        return true;
    }

    private static (string? ProfileDisplay, string? PolicyDisplay) ReadPolicyAssignments(JsonElement element)
    {
        if (!element.TryGetProperty("policies", out var policies)
            || policies.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        var profileValues = new List<string>();
        var policyValues = new List<string>();

        foreach (var policy in policies.EnumerateArray())
        {
            if (policy.ValueKind != JsonValueKind.Object) continue;
            var key = ReadOptionalString(policy, "key");
            var value = ReadOptionalString(policy, "value");
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (string.Equals(key, "o_o_b_e", StringComparison.OrdinalIgnoreCase))
            {
                profileValues.Add(value);
                continue;
            }

            policyValues.Add(string.IsNullOrWhiteSpace(key)
                ? value
                : $"{key}: {value}");
        }

        return (
            profileValues.Count > 0 ? string.Join(" / ", profileValues.Distinct(StringComparer.OrdinalIgnoreCase)) : null,
            policyValues.Count > 0 ? string.Join(" / ", policyValues.Distinct(StringComparer.OrdinalIgnoreCase)) : null);
    }

    private static bool HasPresentString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        return property.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(property.GetString());
    }

    private static string? ReadNestedOptionalString(JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var part in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => null
        };
    }

    /// <summary>Accepts only text. Anything else in this place means that the answer is damaged.</summary>
    private static string? ReadId(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()
            : null;
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            return property.ToString();
        }

        var value = property.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool? ReadOptionalBoolean(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        if (property.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return property.GetBoolean();
        }

        return property.ValueKind == JsonValueKind.String && bool.TryParse(property.GetString(), out var parsed)
            ? parsed
            : null;
    }

    private static DateTimeOffset? ReadOptionalDateTimeOffset(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return DateTimeOffset.TryParse(property.GetString(), out var value) ? value : null;
    }

    private static int? ReadOptionalInt32(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetInt32(out var intValue) => intValue,
            JsonValueKind.String when int.TryParse(property.GetString(), out var parsedValue) => parsedValue,
            _ => null
        };
    }

    private async Task<string> AcquireDeviceTokenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await AcquireTokenAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is PartnerCenterApiException or HttpRequestException or OperationCanceledException or TimeoutException or IOException)
        {
            throw new PartnerCenterAuthorizationException("Partner Center sign-in failed.", null,
                (ex as PartnerCenterApiException)?.StatusCode ?? (ex as HttpRequestException)?.StatusCode ?? HttpStatusCode.BadGateway)
            {
                RetryAfter = (ex as PartnerCenterApiException)?.RetryAfter
            };
        }
    }

    private async Task<string> AcquireTokenAsync(CancellationToken cancellationToken)
    {
        return await tokenCache.GetCurrentAsync("partner:" + _tokenEndpoint, clientSecrets,
            pair => SignInAsync(pair, cancellationToken), cancellationToken);
    }

    private async Task<(string Token, DateTime ExpiresAt)> SignInAsync(CurrentClientSecret pair, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _tokenEndpoint);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = pair.ClientId ?? throw new InvalidOperationException("Partner Center client ID required."),
            ["client_secret"] = pair.Value,
            ["scope"] = "https://api.partnercenter.microsoft.com/.default"
        });

        // The next sign-in waits for this one, so it must already see the pause.
        refresh?.ThrowIfPaused();
        var person = InteractiveWait.Current;
        person?.ThrowIfHeld();
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            refresh?.Pause(response.Headers.RetryAfter?.ToString(), response.StatusCode == HttpStatusCode.TooManyRequests);
        // For a person a 503 that names a time is a throttle like a 429, and the sign-in is not tried again before that time.
        var asked = response.StatusCode == HttpStatusCode.ServiceUnavailable && person != null
            && RetryAdvice.Parse(response.Headers.RetryAfter?.ToString(), person.Now) != null;
        if (person != null && (asked || response.StatusCode == HttpStatusCode.TooManyRequests))
            person.Hold(person.Now + RetryAdvice.From(response.Headers.RetryAfter?.ToString(), person.Now),
                RetryAdvice.Parse(response.Headers.RetryAfter?.ToString(), person.Now) != null);
        if (response.StatusCode == HttpStatusCode.TooManyRequests || asked || (InventoryRefresh.IsAutomatic &&
            response is { StatusCode: HttpStatusCode.ServiceUnavailable, Headers.RetryAfter: not null }))
            throw new PartnerCenterApiException("Partner Center sign-in was throttled.", null,
                asked ? HttpStatusCode.TooManyRequests : response.StatusCode, response.Headers.RetryAfter?.ToString());
        response.EnsureSuccessStatusCode();

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        string token;
        int expiresIn;
        try
        {
            using var document = JsonDocument.Parse(content);
            token = document.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("No access token returned by Entra.");
            expiresIn = document.RootElement.GetProperty("expires_in").GetInt32();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // The answer can hold a token, so nothing of it is kept.
            throw new PartnerCenterApiException("The Partner Center sign-in returned an unreadable answer.", null);
        }

        return (token, DateTime.UtcNow.AddSeconds(expiresIn));
    }

    /// <summary>The single-customer lookup used to verify a tenant. Only its sign-in is read as a refusal of the app.</summary>
    private static bool IsCustomerLookupPath(string relativePath) =>
        relativePath.Split('/') is ["", "customers", { Length: > 0 }] && relativePath.IndexOfAny(['?', '#', '\\']) < 0;

    public static bool IsDeviceGroupPath(string relativePath)
    {
        var segments = relativePath.Split('/');
        return (segments is ["", "customers", { Length: > 0 }, "deviceBatches", ..]
            or ["", "customers", { Length: > 0 }, "DevicePolicyUpdates"])
            && relativePath.IndexOfAny(['?', '#', '\\']) < 0
            && !segments.Any(segment => Uri.UnescapeDataString(segment) is "." or "..");
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed record PartnerCenterHttpResponse(string Body, string? ContinuationToken, string? RetryAfter, HttpStatusCode StatusCode, bool MultipleTokens);
}

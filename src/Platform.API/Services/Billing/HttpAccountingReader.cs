using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Platform.API.Routes;

namespace Platform.API.Services.Billing;

internal sealed class HttpAccountingReader : IAccountingReader, IDisposable
{
    internal const int MaxJsonBytes = 2 * 1024 * 1024;
    private readonly HttpClient client;
    internal SemaphoreSlim? Dispatch { get; set; }
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    internal HttpAccountingReader(string origin, string bearer, bool allowPrivate = false)
        : this(origin, bearer, FlytimpClient.Handler(ip => Allowed(ip, allowPrivate))) { }

    // Test seam for the offline bridge fixtures.
    internal HttpAccountingReader(string origin, string bearer, HttpMessageHandler handler)
    {
        var address = FlytimpClient.Address(origin) ?? throw new ArgumentException("Invalid bridge address.");
        if (string.IsNullOrWhiteSpace(bearer) || !Regex.IsMatch(bearer, @"\A[A-Za-z0-9._~+/-]+=*\z"))
            throw new ArgumentException("Invalid bridge token.");
        client = new(handler) { BaseAddress = new(address + "/v1/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
    }

    public void Dispose() => client.Dispose();

    // Applied to every resolved address after the webhook handler's mandatory checks.
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Private = [new(new IPAddress([10, 0, 0, 0]), 8), new(new IPAddress([172, 16, 0, 0]), 12),
        new(new IPAddress([192, 168, 0, 0]), 16), IPNetwork.Parse("fc00::/7")];
    private static readonly IPNetwork Shared = new(new IPAddress([100, 64, 0, 0]), 10);
    private static readonly IPNetwork[] Reserved = new[] { "0.0.0.0/8", "192.0.0.0/24",
        "192.0.2.0/24", "192.88.99.0/24", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
        "224.0.0.0/3", "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20" }.Select(IPNetwork.Parse).Append(Shared).ToArray();

    internal static bool Allowed(IPAddress ip, bool allowPrivate)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (Private.Any(x => x.Contains(ip))) return allowPrivate;
        return (ip.AddressFamily != AddressFamily.InterNetworkV6 || GlobalV6.Contains(ip)) && !Reserved.Any(x => x.Contains(ip));
    }

    private static string Segment(string value) => AccountingReader.Identifier(value)
        ? Uri.EscapeDataString(value) : throw new InvalidDataException();

    public Task<AccountingInfo> InfoAsync(CancellationToken token) => Json<AccountingInfo>("info", token);

    public Task<InvoicePage> ListAsync(string customerNumber, string? cursor, CancellationToken token) =>
        Json<InvoicePage>($"customers/{Segment(customerNumber)}/invoices" +
            (cursor == null ? "" : "?cursor=" + Uri.EscapeDataString(cursor)), token);

    public Task<BalanceRead> BalanceAsync(string customerNumber, CancellationToken token) =>
        Json<BalanceRead>($"customers/{Segment(customerNumber)}/balances", token);

    public Task<ExternalDocument> OpenAsync(string customerNumber, string id, long version, CancellationToken token)
    {
        var path = $"customers/{Segment(customerNumber)}/invoices/{Segment(id)}/document?version=" +
            version.ToString(CultureInfo.InvariantCulture);
        return Get(path, "application/pdf", AccountingReader.MaxPdfBytes, (response, bytes) =>
        {
            string Header(string name) => response.Headers.GetValues(name).Single();
            if (Header("Accounting-Customer") != Segment(customerNumber)) throw new ForeignCustomer();
            if (Header("Accounting-Id") != Segment(id)
                || Header("Accounting-Version") != version.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException();
            return new ExternalDocument(customerNumber, id, version, "application/pdf", bytes);
        }, token);
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new Money(), new Kind(), new UtcTime() }
    };

    private abstract class ReadOnlyConverter<T> : JsonConverter<T>
    {
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }

    private sealed class Kind : ReadOnlyConverter<AccountingInvoiceKind>
    {
        public override AccountingInvoiceKind Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.GetString() switch
            {
                "invoice" => AccountingInvoiceKind.Invoice,
                "creditNote" => AccountingInvoiceKind.CreditNote,
                _ => throw new JsonException()
            };
    }

    private sealed class UtcTime : ReadOnlyConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.GetString() is { } text && text.EndsWith('Z') && text.Contains('T') &&
            reader.TryGetDateTimeOffset(out var value) ? value : throw new JsonException();
    }

    private sealed class Money : ReadOnlyConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { Length: <= 30 } value ||
                !Regex.IsMatch(value, @"\A-?(0|[1-9][0-9]{0,17})\.[0-9]{1,10}\z")) throw new JsonException();
            return decimal.Parse(value, CultureInfo.InvariantCulture);
        }
    }

    private Task<T> Json<T>(string path, CancellationToken token) where T : class =>
        Get(path, "application/json", MaxJsonBytes, (_, bytes) =>
            JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new JsonException(), token);

    private async Task<T> Get<T>(string path, string type, int limit,
        Func<HttpResponseMessage, byte[], T> parse, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Timeout);
        // Serialize only the start of SendAsync with a settings commit, never the response.
        var dispatch = Dispatch;
        if (dispatch != null) await dispatch.WaitAsync(deadline.Token);
        Task<HttpResponseMessage> pending;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            pending = client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        }
        finally { dispatch?.Release(); }
        using var response = await pending;
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var retry = response.Headers.RetryAfter;
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                response.StatusCode == HttpStatusCode.ServiceUnavailable && retry != null)
            {
                var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMinutes(1);
                throw new TryLater(delay < TimeSpan.Zero ? TimeSpan.Zero : delay);
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException();
            if ((int)response.StatusCode >= 500) throw new HttpRequestException();
            throw new InvalidDataException();
        }
        var headers = response.Content.Headers;
        if (!string.Equals(headers.ContentType?.MediaType, type, StringComparison.OrdinalIgnoreCase)
            || headers.ContentLength > limit || headers.ContentRange != null) throw new InvalidDataException();
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var body = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, limit + 1 - (int)body.Length)), deadline.Token);
            if (count == 0) break;
            if (body.Length + count > limit) throw new InvalidDataException();
            body.Write(buffer, 0, count);
        }
        if (headers.ContentLength is long length && body.Length != length) throw new InvalidDataException();
        return parse(response, body.ToArray());
    }
}

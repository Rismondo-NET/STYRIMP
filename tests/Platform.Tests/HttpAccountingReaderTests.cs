using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Platform.API.Services.Billing;
using Platform.API.Routes;

namespace Platform.Tests;

public sealed class HttpAccountingReaderTests
{
    private const string Origin = "https://bridge.invalid";
    private const string Info = """{"interfaceVersion":1,"source":"Example","timeZone":"UTC"}""";
    private const string First = """
        {"customerNumber":"A/B","readAt":"2026-06-08T22:00:00Z","page":1,"end":false,"nextCursor":"a+b&?",
         "invoices":[{"customerNumber":"A/B","id":"X/?#","version":2,"number":"INV-1","kind":"invoice",
         "date":"2026-06-01","due":"2026-06-09","currency":"EUR","total":"10.35","open":"2.00",
         "disputed":true,"cancelled":false,"hasDocument":true}]}
        """;
    private const string Final = """
        {"customerNumber":"A/B","readAt":"2026-06-08T22:00:00Z","page":2,"end":true,"nextCursor":null,
         "invoices":[{"customerNumber":"A/B","id":"Y","version":1,"number":"CN-1","kind":"creditNote",
         "date":"2026-06-01","due":"2026-06-09","currency":"USD","total":"-3.015","open":"-3.015",
         "disputed":false,"cancelled":false,"hasDocument":false},
         {"customerNumber":"A/B","id":"Z","version":1,"number":"INV-2","kind":"invoice",
         "date":"2026-06-01","due":"2026-06-09","currency":"EUR","total":"5.00","open":"0.00",
         "disputed":false,"cancelled":true,"hasDocument":false}]}
        """;
    private const string Balances = """
        {"customerNumber":"A/B","readAt":"2026-06-08T22:00:00Z","balances":[
         {"customerNumber":"A/B","currency":"EUR","open":"2.00"},
         {"customerNumber":"A/B","currency":"USD","open":"-3.015"}]}
        """;

    private static readonly Guid Customer = Guid.NewGuid();
    private static readonly AccountingLink[] Links = [new(Customer, "A/B")];
    private static readonly DateTimeOffset Now = new(2026, 6, 8, 22, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Last = Now.AddHours(-1);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Bridge(params object[] replies) : HttpMessageHandler
    {
        internal readonly List<string> Paths = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer synthetic", request.Headers.Authorization?.ToString());
            Assert.Equal(Origin, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Paths.Add(request.RequestUri.PathAndQuery);
            var reply = replies[Paths.Count - 1];
            return Task.FromResult(reply as HttpResponseMessage ?? new HttpResponseMessage
            {
                Content = new StringContent((string)reply, Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task<AccountView> Read(params object[] replies)
    {
        using var reader = new HttpAccountingReader(Origin, "synthetic", new Bridge(replies));
        return await AccountingReader.ReadAsync(reader, Customer, Links, () => Now, TimeSpan.FromMinutes(5), Last, Token);
    }

    private static void Unknown(AccountView view)
    {
        Assert.True(view.Unknown);
        Assert.Equal(Last, view.LastGoodRead);
        Assert.Null(view.Invoices);
        Assert.Null(view.Balances);
    }

    [Fact]
    public async Task Complete_pages_use_source_zone_and_decimal_text()
    {
        var view = await Read(Info, First, Final, Balances);
        Assert.Equal(Now, view.LastGoodRead);
        Assert.Equal(-3.015m, view.Balances!["USD"]);
        var rows = view.Invoices!;
        Assert.Equal(3, rows.Length);
        Assert.Equal(PaymentState.PartPaid, rows[0].Payment);
        Assert.Equal(DueState.Upcoming, rows[0].Timing);
        Assert.True(rows[0].Invoice.Disputed);
        Assert.Equal("INV-1", rows[0].Invoice.Number);
        Assert.Equal(new DateOnly(2026, 6, 1), rows[0].Invoice.Date);
        Assert.Equal(PaymentState.CreditNote, rows[1].Payment);
        Assert.Equal(PaymentState.Cancelled, rows[2].Payment);
    }

    [Fact]
    public async Task Source_and_invoice_number_are_bounded_and_control_free()
    {
        Assert.False((await Read(Info.Replace("Example", new string('A', 200)),
            First.Replace("INV-1", new string('B', 128)), Final, Balances)).Unknown);
        foreach (var bad in new[] { new string('A', 201), @"A\nB", @"A\u0085B" })
            Unknown(await Read(Info.Replace("Example", bad), First, Final, Balances));
        foreach (var bad in new[] { new string('A', 129), @"A\tB", @"A\u007fB" })
            Unknown(await Read(Info, First.Replace("INV-1", bad), Final, Balances));
    }

    [Theory]
    [InlineData(429, true)]
    [InlineData(503, true)]
    [InlineData(401, false)]
    [InlineData(500, false)]
    public async Task Retry_after_only_pauses_for_temporary_limits(int status, bool wait)
    {
        var reply = new HttpResponseMessage((HttpStatusCode)status);
        reply.Headers.RetryAfter = new(TimeSpan.FromDays(10));
        var view = await Read(reply);
        Unknown(view);
        Assert.Equal(wait ? TimeSpan.FromMinutes(15) : (TimeSpan?)null, view.RetryAfter);
    }

    [Fact]
    public void Revision_clears_the_pause_but_preserves_the_check_limit()
    {
        using var reads = new AccountingReads();
        reads.Invalidate(1);
        reads.Reserve(check: true);
        reads.Delay(TimeSpan.MaxValue, 1);
        Assert.InRange(Assert.Throws<TryLater>(() => reads.Reserve()).Delay, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        reads.Invalidate(2);
        reads.Delay(TimeSpan.FromDays(1), 1);
        reads.Reserve();
        Assert.Throws<TryLater>(() => reads.Reserve(check: true));
        using var stale = reads.Begin(1, Token);
        Assert.True(stale.IsCancellationRequested);
    }

    [Fact]
    public async Task A_request_waiting_for_a_commit_cannot_start_on_the_old_revision()
    {
        using var reads = new AccountingReads();
        using var operation = reads.Begin(1, Token);
        var bridge = new Bridge(Info);
        using var reader = new HttpAccountingReader(Origin, "synthetic", bridge) { Dispatch = reads.Dispatch };
        await reads.Dispatch.WaitAsync(Token);
        var pending = reader.InfoAsync(operation.Token);
        reads.Invalidate(2);
        reads.Dispatch.Release();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(bridge.Paths);
    }

    [Fact]
    public async Task Broken_pages_and_conflicting_snapshots_discard_every_row()
    {
        foreach (var page in new[] { "{", First, Final.Replace("\"page\":2", "\"page\":3"),
            Final.Replace("\"end\":true,", ""), Final.Replace("\"end\":true", "\"end\":false"),
            Final.Replace("22:00", "21:59"), Final.Replace("A/B", "B"),
            Final.Replace("\"Y\"", "\"X/?#\""), Final.Replace("\"-3.015\"", "-3.015"),
            Final.Replace("\"open\":\"0.00\",", ""), Final.Replace("\"0.00\"", "\"0.00000000001\""),
            Final.Replace("\"end\":true", "\"end\":false").Replace("null", "\"a+b&?\"") })
            Unknown(await Read(Info, First, page, Balances));
        Unknown(await Read(Info, First, Final, Balances.Replace("\"2.00\"", "2.00")));
        Unknown(await Read(Info, First, Final, Balances.Replace("22:00", "22:02")));
        Unknown(await Read(Info, First, Final, Balances.Replace("22:00", "21:54")));
        Unknown(await Read(Info, First, Final, Balances.Replace("00Z", "00")));
        Unknown(await Read(Info, First.Replace("invoice\"", "INVOICE\""), Final, Balances));
        Unknown(await Read(Info.Replace("UTC", "invalid"), First, Final, Balances));
    }

    [Theory]
    [InlineData("2", true)]
    [InlineData("3", false)]
    public async Task Escapes_segments_and_cursor_and_checks_document_version(string version, bool valid)
    {
        var pdf = new HttpResponseMessage { Content = new ByteArrayContent("%PDF-1.7\n%%EOF"u8.ToArray()) };
        pdf.Content.Headers.ContentType = new("application/pdf");
        pdf.Headers.Add("Accounting-Customer", "A%2FB");
        pdf.Headers.Add("Accounting-Id", "X%2F%3F%23");
        pdf.Headers.Add("Accounting-Version", version);
        var bridge = new Bridge(Info, First, Final, Balances, pdf);
        using var reader = new HttpAccountingReader(Origin, "synthetic", bridge);
        var result = await AccountingReader.DownloadAsync(reader, Customer, Links, "X/?#", 2, () => Now,
            TimeSpan.FromMinutes(5), Last, Token);
        Assert.Equal(valid, result != null);
        Assert.Equal(["/v1/info", "/v1/customers/A%2FB/invoices", "/v1/customers/A%2FB/invoices?cursor=a%2Bb%26%3F",
            "/v1/customers/A%2FB/balances", "/v1/customers/A%2FB/invoices/X%2F%3F%23/document?version=2"], bridge.Paths);
    }

    [Fact]
    public async Task No_redirects_cookies_proxy_or_retry()
    {
        using var handler = FlytimpClient.Handler(HttpPublic);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
        static bool HttpPublic(IPAddress ip) => HttpAccountingReader.Allowed(ip, false);
        foreach (var origin in new[] { "http://bridge.invalid", "https://user@bridge.invalid", Origin + "/path",
            "https://127.0.0.1", "https://169.254.1.1", "https://[::1]" })
            Assert.Throws<ArgumentException>(() => new HttpAccountingReader(origin, "synthetic"));
        foreach (var ip in new[] { new IPAddress([10, 1, 2, 3]), new IPAddress([192, 168, 0, 1]).MapToIPv6(),
            new IPAddress([172, 16, 0, 0]), new IPAddress([172, 31, 255, 255]), IPAddress.Parse("fd00::1") })
        {
            Assert.False(HttpPublic(ip));
            Assert.True(HttpAccountingReader.Allowed(ip, true));
        }
        // Shared provider space is refused even when private addresses are allowed.
        foreach (var ip in new[] { new IPAddress([100, 64, 0, 0]), new IPAddress([100, 127, 255, 255]) })
            Assert.False(HttpAccountingReader.Allowed(ip, true));
        // Both sides next to a private range are public.
        Assert.True(HttpPublic(new([172, 15, 255, 255])) && HttpPublic(new([172, 32, 0, 0])) && HttpPublic(new([11, 0, 0, 0])));
        Unknown(await Read(new HttpResponseMessage(HttpStatusCode.Redirect)));
        var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
        var view = await Read(Info, First, busy);
        Unknown(view);
        Assert.Equal(TimeSpan.FromSeconds(90), view.RetryAfter);
    }

    private sealed class Stalled : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    [Fact]
    public async Task Deadline_covers_the_body_after_headers_arrive()
    {
        var response = new HttpResponseMessage { Content = new StreamContent(new Stalled()) };
        response.Content.Headers.ContentType = new("application/json");
        using var reader = new HttpAccountingReader(Origin, "synthetic", new Bridge(response))
            { Timeout = TimeSpan.FromMilliseconds(50) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.InfoAsync(Token).WaitAsync(TimeSpan.FromSeconds(3), Token));
    }

    private sealed class Chunked(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        internal long Consumed;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            var count = await base.ReadAsync(buffer, token);
            Consumed += count;
            return count;
        }
    }

    [Fact]
    public async Task Stops_after_one_excess_byte_without_content_length()
    {
        var stream = new Chunked(new byte[HttpAccountingReader.MaxJsonBytes + 100]);
        var response = new HttpResponseMessage { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new("application/json");
        Assert.Null(response.Content.Headers.ContentLength);
        Unknown(await Read(response));
        Assert.Equal(HttpAccountingReader.MaxJsonBytes + 1, stream.Consumed);
    }
}

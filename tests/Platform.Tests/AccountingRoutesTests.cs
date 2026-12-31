using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class AccountingRoutesTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Address = "https://bridge.invalid";
    private const string Secret = "synthetic-token";
    private const string Settings = "/api/v1/admin/accounting";
    private readonly DatabaseFactory host = new();
    private readonly Bridge bridge = new();
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>? app;
    private HttpClient admin = null!, customer = null!;
    private Guid id;
    private string Own => $"/api/v1/customers/{id}/accounting";
    private string Staff => $"/api/v1/admin/customers/{id}/accounting";
    private string FileName => Path.Combine(host.AccessDirectory, "accounting-token.json");

    private HttpClient As(HttpClient source)
    {
        var client = app!.CreateClient();
        client.DefaultRequestHeaders.Authorization = source.DefaultRequestHeaders.Authorization;
        return client;
    }

    public async ValueTask InitializeAsync()
    {
        await host.InitializeAsync();
        var user = await host.AddCustomerAsync("Customer.BillingReader", c => c.AllowedModules = ["invoices"]);
        id = user.Customer.Id;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CLIENT_SECRETS_ROOT"] = host.AccessDirectory,
            ["CLIENT_SECRETS_ENCRYPTION_KEY"] = Convert.ToBase64String(new byte[32])
        }).Build();
        app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(new AccountingTokenStore(new EncryptedClientSecretStore(config), config));
            services.AddSingleton<AccountingReaderFactory>((address, bearer, _) => new HttpAccountingReader(address, bearer, bridge));
        }));
        admin = As(await host.AddPartnerAsync());
        customer = As(user.Client);
    }

    public async ValueTask DisposeAsync()
    {
        if (app != null) await app.DisposeAsync();
        await host.DisposeAsync();
    }

    private Task<HttpResponseMessage> Save(int revision, string? token = Secret, bool enabled = true, string? address = Address, bool removeToken = false) =>
        admin.PutAsJsonAsync(Settings, new { revision, address, allowPrivateAddress = false, enabled, token, removeToken }, Ct);
    private Task<HttpResponseMessage> Link(int revision, string? number = "001", Guid? target = null) =>
        admin.PutAsJsonAsync($"{Settings}/customers/{target ?? id}", new { revision, number }, Ct);
    private async Task Setup()
    {
        (await Save(0)).EnsureSuccessStatusCode();
        (await Link(1)).EnsureSuccessStatusCode();
    }
    private static Task<JsonElement> Get(HttpClient client, string path) => client.GetFromJsonAsync<JsonElement>(path, Ct);
    private string Pdf => Own + "/document?id=doc&version=2&revision=2";

    [Fact]
    public async Task Install_and_upgrade_start_off_and_down_preserves_customers()
    {
        Assert.False((await Get(admin, Settings)).GetProperty("enabled").GetBoolean());
        await Setup();
        await host.UseDatabaseAsync(async db =>
        {
            var previous = db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_AddAccountingConnection", StringComparison.Ordinal)).Last();
            await db.Database.MigrateAsync(previous, Ct);
            Assert.True(await db.Customers.AnyAsync(c => c.Id == id, Ct));
            await db.Database.MigrateAsync(Ct);
            Assert.False((await db.Set<AccountingConnection>().SingleAsync(Ct)).Enabled);
            Assert.Null((await db.Customers.SingleAsync(c => c.Id == id, Ct)).AccountingNumber);
            return true;
        });
        Assert.Equal("disabled", (await Get(customer, Own + "/invoices")).GetProperty("state").GetString());
        Assert.Empty(bridge.Paths);
    }

    [Fact]
    public async Task Only_staff_admins_manage_the_connection_and_billing_readers_see_only_their_own_active_module()
    {
        var device = As(await host.AddPartnerAsync("Partner.DeviceOperator"));
        var viewer = await host.AddCustomerAsync("Customer.Viewer", c => c.AllowedModules = ["invoices"]);
        var off = await host.AddCustomerAsync("Customer.Admin");
        var other = await host.AddCustomerAsync("Customer.Admin", c => c.AllowedModules = ["invoices"]);
        await Setup();
        foreach (var client in new[] { customer, device, As(other.Client) })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Settings, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Settings, new { }, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Staff + "/invoices", Ct)).StatusCode);
        }
        foreach (var path in new[] { "/invoices", "/balances", "/document" })
        {
            foreach (var user in new[] { viewer, off })
                Assert.Equal(HttpStatusCode.Forbidden, (await As(user.Client).GetAsync($"/api/v1/customers/{user.Customer.Id}/accounting{path}", Ct)).StatusCode);
            var denied = await As(other.Client).GetAsync(Own + path, Ct);
            Assert.True(denied.Headers.CacheControl?.NoStore);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        Assert.Empty(bridge.Paths);
        Assert.Contains("INV-1", await admin.GetStringAsync(Staff + "/invoices", Ct));
        Assert.Contains("INV-1", await customer.GetStringAsync(Own + "/invoices", Ct));
        Assert.Equal("8.50", (await Get(customer, Own + "/balances")).GetProperty("balances").GetProperty("EUR").GetString());
        Assert.Equal(3, bridge.Paths.Count);
        await ChangeAccess("suspend");
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync(Own + "/invoices", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Staff + "/invoices", Ct)).StatusCode);
    }

    [Fact]
    public async Task Number_can_be_linked_only_once_and_stale_edits_are_refused()
    {
        var other = await host.AddCustomerAsync();
        var results = await Task.WhenAll(Link(0), Link(0, target: other.Customer.Id));
        Assert.Single(results, x => x.IsSuccessStatusCode);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
        var linked = await host.UseDatabaseAsync(db => db.Customers.SingleAsync(c => c.AccountingNumber == "001", Ct));
        Assert.Equal(HttpStatusCode.Conflict, (await Link(1, target: linked.Id == id ? other.Customer.Id : id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Save(0)).StatusCode);
        Assert.DoesNotContain(host.Logs, line => line.Contains(linked.Name));
    }

    [Fact]
    public async Task Token_is_write_only_address_bound_and_unreadable_is_distinct_from_missing()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(0, null)).StatusCode);
        (await Save(0)).EnsureSuccessStatusCode();
        Assert.Equal("unlinked", (await Get(customer, Own + "/invoices")).GetProperty("state").GetString());
        var store = app!.Services.GetRequiredService<AccountingTokenStore>();
        store.CheckArchive();
        Assert.Equal("unreadable", store.State(Address + "/", 1, out var otherToken));
        Assert.Null(otherToken);
        Assert.DoesNotContain(Secret, await File.ReadAllTextAsync(FileName, Ct));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(FileName));
        var page = await admin.GetStringAsync(Settings, Ct);
        Assert.DoesNotContain(Secret, page);
        Assert.Contains("saved", page);
        const string next = "https://other.invalid";
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(1, null, address: next)).StatusCode);
        (await Save(1, null, false, next)).EnsureSuccessStatusCode();
        Assert.False(File.Exists(FileName));
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(2, null, address: next)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(2, null)).StatusCode);
        (await Save(2)).EnsureSuccessStatusCode();
        (await Link(3)).EnsureSuccessStatusCode();
        await File.WriteAllTextAsync(FileName, "invalid", Ct);
        Assert.Throws<ClientSecretException>(store.CheckArchive);
        Assert.Equal("unreadable", (await Get(admin, Settings)).GetProperty("tokenState").GetString());
        Assert.Equal("unreadable", (await Get(customer, Own + "/invoices")).GetProperty("state").GetString());
        (await Save(4, null, false, removeToken: true)).EnsureSuccessStatusCode();
        Assert.Equal("missing", (await Get(admin, Settings)).GetProperty("tokenState").GetString());
        Assert.Empty(bridge.Paths);
        Assert.DoesNotContain(host.Logs, line => line.Contains(Secret));
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.Action.StartsWith("accounting.")).ToArrayAsync(Ct));
        Assert.Equal(5, events.Length);
        Assert.DoesNotContain(events, e => e.Detail!.Contains(Secret));
    }

    [Fact]
    public async Task A_newer_file_cannot_be_activated_by_an_unrelated_edit()
    {
        await Setup();
        var store = app!.Services.GetRequiredService<AccountingTokenStore>();
        await store.ReplaceAsync(Address, 3, "synthetic-uncommitted", Ct);
        Assert.Equal("unreadable", (await Get(admin, Settings)).GetProperty("tokenState").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Link(2, null)).StatusCode);
        Assert.Equal("unreadable", (await Get(customer, Own + "/invoices")).GetProperty("state").GetString());
        Assert.Empty(bridge.Paths);
        (await Save(2)).EnsureSuccessStatusCode();
        Assert.Contains("INV-1", await customer.GetStringAsync(Own + "/invoices", Ct));
    }

    [Fact]
    public async Task Empty_requires_a_complete_read_and_relink_invalidates_the_cache_and_old_pdf_links()
    {
        await Setup();
        Assert.Contains("INV-1", await customer.GetStringAsync(Own + "/invoices", Ct));
        (await Link(2, null)).EnsureSuccessStatusCode();
        (await Link(3)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await customer.GetAsync(Pdf, Ct)).StatusCode);
        bridge.Empty = true;
        var empty = await Get(customer, Own + "/invoices");
        Assert.Equal("ready", empty.GetProperty("state").GetString());
        Assert.Empty(empty.GetProperty("invoices").EnumerateArray());
        Assert.Equal("8.50", empty.GetProperty("balances").GetProperty("EUR").GetString());
        Assert.Equal(6, bridge.Paths.Count);
    }

    [Fact]
    public async Task Linking_keeps_the_evidence_of_the_unchanged_connection_and_saving_it_does_not()
    {
        await Setup();
        (await admin.PostAsJsonAsync(Settings + "/check", new { revision = 2 }, Ct)).EnsureSuccessStatusCode();
        var lastRead = (await Get(customer, Own + "/invoices")).GetProperty("lastGoodRead").GetString();
        async Task<JsonElement> Row() => (await Get(admin, "/api/v1/admin/connection-status")).GetProperty("rows").EnumerateArray()
            .Single(r => r.GetProperty("name").GetString() == "Accounting").GetProperty("status");
        var checkedAt = (await Row()).GetProperty("lastSuccessAt").GetString();
        var savedAt = (await Get(admin, Settings)).GetProperty("updatedAt").GetString();

        var other = await host.AddCustomerAsync();
        (await Link(2, "002", other.Customer.Id)).EnsureSuccessStatusCode();
        (await Link(3, null, other.Customer.Id)).EnsureSuccessStatusCode();
        Assert.Equal("Working", (await Row()).GetProperty("state").GetString());
        Assert.Equal(checkedAt, (await Row()).GetProperty("lastSuccessAt").GetString());
        Assert.Equal(savedAt, (await Get(admin, Settings)).GetProperty("updatedAt").GetString());
        bridge.Throttle = true;
        await customer.GetAsync(Own + "/invoices", Ct);
        var failed = await Get(customer, Own + "/invoices");
        Assert.Equal("unreadable", failed.GetProperty("state").GetString());
        Assert.Equal(lastRead, failed.GetProperty("lastGoodRead").GetString());

        (await Save(4, null)).EnsureSuccessStatusCode();
        Assert.NotEqual(savedAt, (await Get(admin, Settings)).GetProperty("updatedAt").GetString());
        Assert.NotEqual("Working", (await Row()).GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, (await Get(customer, Own + "/invoices")).GetProperty("lastGoodRead").ValueKind);
    }

    [Fact]
    public async Task Check_reads_only_info_once_per_minute()
    {
        await Setup();
        Task<HttpResponseMessage> Check() => admin.PostAsJsonAsync(Settings + "/check", new { revision = 2 }, Ct);
        (await Check()).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Check()).StatusCode);
        await AssertCheck("success", "Working");
        Assert.Equal(["/v1/info"], bridge.Paths);
    }

    private async Task AssertCheck(string result, string state)
    {
        var entry = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.Action == "accounting.check", Ct));
        Assert.Equal(ActivityAudience.Administrator, ActivityActions.All[entry.Action].Audience);
        Assert.Null(entry.CustomerId);
        Assert.Null(entry.TargetId);
        Assert.Equal("{}", entry.Detail);
        Assert.Equal(result, entry.Result);
        var rows = (await Get(admin, "/api/v1/admin/connection-status")).GetProperty("rows");
        Assert.Equal(state, rows.EnumerateArray().Single(r => r.GetProperty("name").GetString() == "Accounting")
            .GetProperty("status").GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(true, HttpStatusCode.TooManyRequests)]
    [InlineData(false, HttpStatusCode.BadGateway)]
    public async Task ConnectionStatus_records_a_failed_check_without_provider_details(bool throttle, HttpStatusCode expected)
    {
        await Setup();
        bridge.Throttle = throttle;
        bridge.InvalidInfo = !throttle;
        var response = await admin.PostAsJsonAsync(Settings + "/check", new { revision = 2 }, Ct);
        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("sensitive", await response.Content.ReadAsStringAsync(Ct));
        if (!throttle) await AssertCheck("failure", "Needs attention");
        else Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "accounting.check", Ct)));
        Assert.Equal(["/v1/info"], bridge.Paths);
    }

    [Fact]
    public async Task A_check_ended_by_a_settings_change_does_not_blame_the_address_or_token()
    {
        await Setup();
        bridge.Pause = "/info";
        var pending = admin.PostAsJsonAsync(Settings + "/check", new { revision = 2 }, Ct);
        await bridge.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        try
        {
            (await Save(2, null, false)).EnsureSuccessStatusCode();
            var response = await pending.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("Settings changed", await response.Content.ReadAsStringAsync(Ct));
            Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "accounting.check", Ct)));
        }
        finally { bridge.Resume.SetResult(); }
    }

    private Task<int> ChangeAccess(string change) => host.UseDatabaseAsync(async db =>
    {
        var c = await db.Customers.SingleAsync(c => c.Id == id, Ct);
        if (change == "suspend") c.Status = "suspended";
        if (change == "disable") c.DisabledModules = ["invoices"];
        if (change == "withdraw") c.AllowedModules = [];
        return await db.SaveChangesAsync(Ct);
    });

    [Theory]
    [InlineData("unlink", false)]
    [InlineData("unlink", true)]
    [InlineData("disable", false)]
    [InlineData("withdraw", true)]
    [InlineData("suspend", true)]
    public async Task Access_change_during_slow_read_wins(string change, bool pdf)
    {
        await Setup();
        bridge.Pause = pdf ? "/document" : "/balances";
        var pending = customer.GetAsync(pdf ? Pdf : Own + "/invoices", Ct);
        await bridge.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        try
        {
            if (change == "unlink") (await Link(2, null)).EnsureSuccessStatusCode();
            else await ChangeAccess(change);
        }
        finally { bridge.Resume.SetResult(); }
        var response = await pending;
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("INV-1", body);
        Assert.DoesNotContain("%PDF", body);
        if (change != "unlink") Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Foreign_number_is_logged_once_with_only_the_local_customer_id()
    {
        await Setup();
        bridge.Number = "foreign-synthetic";
        var response = await Get(customer, Own + "/invoices");
        Assert.Equal("unreadable", response.GetProperty("state").GetString());
        var line = Assert.Single(host.Logs, line => line.Contains("Accounting read failed"));
        Assert.Contains(id.ToString(), line);
        Assert.Contains("ForeignCustomerNumber", line);
        Assert.DoesNotContain(bridge.Number, line);
        Assert.DoesNotContain(Address, line);
        Assert.DoesNotContain(Secret, line);
    }

    [Fact]
    public async Task Turning_off_cancels_the_list_before_any_further_request()
    {
        await Setup();
        bridge.Pause = "/invoices";
        var pending = Get(customer, Own + "/invoices");
        await bridge.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        try
        {
            (await Save(2, null, false)).EnsureSuccessStatusCode();
            var response = await pending.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal("changed", response.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, response.GetProperty("invoices").ValueKind);
            Assert.Equal(JsonValueKind.Null, response.GetProperty("balances").ValueKind);
            Assert.Equal(["/v1/info", "/v1/customers/001/invoices"], bridge.Paths);
        }
        finally { bridge.Resume.SetResult(); }
    }

    [Fact]
    public async Task Download_rechecks_list_version_and_audits_before_sending_an_attachment()
    {
        await Setup();
        var page = await customer.GetStringAsync(Own + "/invoices", Ct);
        Assert.DoesNotContain("customerNumber", page);
        bridge.Version = 3;
        Assert.Equal(HttpStatusCode.Conflict, (await customer.GetAsync(Pdf, Ct)).StatusCode);
        Assert.DoesNotContain(bridge.Paths, path => path.EndsWith("/document"));
        bridge.Version = 2;
        var result = await customer.GetAsync(Pdf, Ct);
        Assert.True(result.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", result.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("attachment", result.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("document.pdf", result.Content.Headers.ContentDisposition?.FileName);
        Assert.StartsWith("%PDF-", await result.Content.ReadAsStringAsync(Ct));
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.Action == "accounting.download", Ct));
        var detail = JsonSerializer.Deserialize<JsonElement>(audit.Detail!);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("doc"u8)),
            detail.GetProperty("documentIdSha256").GetString());
        Assert.DoesNotContain("\"doc\"", audit.Detail);
        Assert.DoesNotContain(host.Logs, line => line.Contains(Secret));
    }

    [Fact]
    public async Task Concurrent_reads_share_a_snapshot_and_retry_after_never_becomes_a_zero_balance()
    {
        await Setup();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => customer.GetStringAsync(Own + "/invoices", Ct)));
        Assert.Equal(3, bridge.Paths.Count);
        bridge.Throttle = true;
        await customer.GetAsync(Pdf, Ct);
        var failed = await Get(customer, Own + "/invoices");
        Assert.Equal("unreadable", failed.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("balances").ValueKind);
        Assert.Equal(JsonValueKind.String, failed.GetProperty("lastGoodRead").ValueKind);
        Assert.Equal(4, bridge.Paths.Count);
    }

    private sealed class Bridge : HttpMessageHandler
    {
        internal readonly List<string> Paths = [];
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Pause;
        internal string Number = "001";
        internal long Version = 2;
        internal bool Throttle, Empty, InvalidInfo;
        protected override void Dispose(bool disposing) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("bridge.invalid", request.RequestUri!.Host);
            Assert.Equal(Secret, request.Headers.Authorization?.Parameter);
            var path = request.RequestUri.AbsolutePath;
            Paths.Add(path);
            if (Pause != null && path.EndsWith(Pause))
            {
                Entered.SetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            if (Throttle) return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(1)) } };
            var readAt = DateTime.UtcNow;
            var customerNumber = Number;
            if (path.EndsWith("/document"))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-1.7\n%%EOF"u8.ToArray()) };
                response.Content.Headers.ContentType = new("application/pdf");
                response.Headers.Add("Accounting-Customer", customerNumber);
                response.Headers.Add("Accounting-Id", "doc");
                response.Headers.Add("Accounting-Version", "2");
                return response;
            }
            object data = path switch
            {
                "/v1/info" => new { interfaceVersion = InvalidInfo ? 0 : 1, source = "sensitive", timeZone = "UTC" },
                "/v1/customers/001/balances" => new { customerNumber, readAt, balances = new[] { new { customerNumber, currency = "EUR", open = "8.50" } } },
                "/v1/customers/001/invoices" => new { customerNumber, readAt, page = 1, end = true, nextCursor = (string?)null,
                    invoices = Empty ? Array.Empty<object>() : new object[] { new { customerNumber, id = "doc", version = Version, number = "INV-1", kind = "invoice",
                        date = "2026-03-01", due = "2026-04-01", currency = "EUR", total = "10.00", open = "8.50",
                        disputed = false, cancelled = false, hasDocument = true } } },
                _ => throw new InvalidOperationException()
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Routes;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class FlytimpTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>, IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Credential = "synthetic-flytimp-secret";
    private const string Address = "https://software.example.test:8443";

    [Fact]
    public async Task Only_https_origins_with_allowed_destination_addresses_are_used()
    {
        // Partners run FLYTIMP inside their own network, so a private address is allowed.
        var inside = "https://10" + ".2.3.4:8443";
        Assert.Equal(inside, FlytimpClient.Address(inside + "/"));
        foreach (var value in new[] { "http://example.test", "https://user@example.test", Address + "/path",
            Address + "?q", Address + "#f", "https://127.1", "https://[::ffff:127.0.0.1]", "https://[fe80::1]",
            "https://0.0.0.0", "https://[::]", "https://169.254.169.254" })
            Assert.Null(FlytimpClient.Address(value));
        await Assert.ThrowsAsync<HttpRequestException>(() => FlytimpClient.Resolve("localhost", Token));
        using var handler = FlytimpClient.Handler();
        Assert.False(handler.AllowAutoRedirect || handler.UseProxy || handler.UseCookies);
        Assert.NotNull(handler.ConnectCallback);
    }

    private readonly Reports fake = new();
    private readonly object input = new { baseUrl = Address, credential = Credential };
    private Guid id;
    private string path => $"/api/v1/admin/customers/{id}/flytimp";
    private string portal => $"/api/v1/customers/{id}/software";
    private HttpClient admin = null!, reader = null!, viewer = null!;
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory = null!;

    public void Dispose() => factory?.Dispose();

    private async Task Setup(bool link = true, string role = "Customer.Viewer", Action<IServiceCollection>? configure = null)
    {
        var customer = await host.AddCustomerAsync(role);
        id = customer.Customer.Id;
        fake.Directory = customer.Customer.TenantId;
        factory = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(new FlytimpCredentialStore(Convert.ToBase64String(new byte[32])));
            services.AddHttpClient("Flytimp").ConfigurePrimaryHttpMessageHandler(() => fake);
            configure?.Invoke(services);
        }));
        HttpClient As(HttpClient user)
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = user.DefaultRequestHeaders.Authorization;
            return client;
        }
        admin = As(await host.AddPartnerAsync());
        reader = As(await host.AddPartnerAsync("Partner.DeviceOperator"));
        viewer = As(customer.Client);
        if (link) (await admin.PutAsJsonAsync(path, input, Token)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_different_directory_cannot_be_linked()
    {
        await Setup(false);
        fake.Directory = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, input, Token)).StatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.FlytimpLinks.AnyAsync(l => l.CustomerId == id, Token)));
    }

    [Fact]
    public async Task Only_admins_control_visibility_and_unlinking_never_exposes_the_credential()
    {
        await Setup(false);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(path, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync(path, input, Token)).StatusCode);
        var response = await admin.PutAsJsonAsync(path, input, Token);
        Assert.DoesNotContain(Credential, await response.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var hidden = await viewer.GetAsync(portal, Token);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.True(hidden.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.DeleteAsync(path, Token)).StatusCode);
        (await admin.PutAsJsonAsync(path + "/visibility", new { showToCustomer = true }, Token)).EnsureSuccessStatusCode();
        var visible = await viewer.GetStringAsync(portal, Token);
        Assert.DoesNotContain(Address, visible);
        Assert.DoesNotContain(Credential, visible);
        Assert.DoesNotContain("private", visible);
        Assert.DoesNotContain(fake.Directory, visible);
        var saved = await host.UseDatabaseAsync(db => db.FlytimpLinks.SingleAsync(l => l.CustomerId == id, Token));
        Assert.DoesNotContain(Credential, saved.CredentialEncrypted);
        Assert.DoesNotContain("private", saved.Summary!);
        Assert.DoesNotContain(fake.Directory, saved.Summary!, StringComparison.OrdinalIgnoreCase);
        var status = await reader.GetStringAsync(path, Token);
        Assert.DoesNotContain(Credential, status);
        var summary = JsonDocument.Parse(status).RootElement.GetProperty("summary");
        Assert.Equal(20, summary.GetProperty("apps").GetArrayLength());
        Assert.Equal(1, summary.GetProperty("healthy").GetInt32());
        Assert.Equal(20, summary.GetProperty("unknown").GetInt32());
        Assert.Equal(1, summary.GetProperty("attention").GetInt32());
        Assert.Equal(1, summary.GetProperty("openIssues").GetInt32());

        (await admin.DeleteAsync(path, Token)).EnsureSuccessStatusCode();
        Assert.False(await host.UseDatabaseAsync(db => db.FlytimpLinks.AnyAsync(l => l.CustomerId == id, Token)));
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == id && e.Action.StartsWith("flytimp.")).ToListAsync(Token));
        Assert.Equal(3, events.Count);
        Assert.DoesNotContain(events, e => e.Detail?.Contains(Credential) == true);
        Assert.DoesNotContain(host.Logs, line => line.Contains(Credential));
    }

    [Fact]
    public async Task A_role_unknown_here_reads_no_report()
    {
        await Setup(role: "Customer.Retired");
        (await admin.PutAsJsonAsync(path + "/visibility", new { showToCustomer = true }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(portal, Token)).StatusCode);
    }

    [Theory]
    [InlineData("complete", false)]
    [InlineData("collectedAt", "2020-01-01T00:00:00Z")]
    [InlineData("collectedAt", "2100-01-01T00:00:00Z")]
    [InlineData("collectedAt", null)]
    [InlineData("appStatus", "unavailable")]
    [InlineData("staleOrUndatedDevices", 1)]
    [InlineData("unidentifiedObservations", 1)]
    [InlineData("unidentifiedObservations", null)]
    public async Task Incomplete_or_old_evidence_is_never_healthy(string field, object? value)
    {
        fake.Change = (field, value);
        await Setup();
        var summary = (await admin.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("healthy").GetInt32());
        Assert.Equal(21, summary.GetProperty("unknown").GetInt32());
    }

    [Fact]
    public async Task A_saved_report_is_not_healthy_after_a_day()
    {
        await Setup();
        var stored = path + "?storedOnly=true";
        var summary = (await admin.GetFromJsonAsync<JsonElement>(stored, Token)).GetProperty("summary");
        var healthy = summary.GetProperty("healthy").GetInt32();
        var unknown = summary.GetProperty("unknown").GetInt32();
        Assert.True(healthy > 0);
        await host.UseDatabaseAsync(db => db.FlytimpLinks.Where(l => l.CustomerId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.SummaryAt, DateTimeOffset.UtcNow.AddHours(-25)), Token));
        summary = (await admin.GetFromJsonAsync<JsonElement>(stored, Token)).GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("healthy").GetInt32());
        Assert.Equal(healthy + unknown, summary.GetProperty("unknown").GetInt32());
        Assert.DoesNotContain(summary.GetProperty("apps").EnumerateArray(), app => app.GetProperty("state").GetString() == "healthy");
    }

    [Fact]
    public async Task A_refresh_during_a_replacement_reports_that_nothing_was_read()
    {
        await Setup();
        using (factory.Services.GetRequiredService<FlytimpRefresh>().Reserve(id))
            Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsync(path + "/refresh", null, Token)).StatusCode);
        Assert.Equal(1, fake.ReportingCalls);
    }

    [Fact]
    public async Task A_read_that_cannot_be_saved_is_reported()
    {
        await Setup();
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION refuse_flytimp() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'no'; END $$;
            CREATE TRIGGER refuse_flytimp BEFORE UPDATE ON flytimp_links FOR EACH ROW EXECUTE FUNCTION refuse_flytimp();
            """, Token));
        try { Assert.Equal(HttpStatusCode.ServiceUnavailable, (await reader.PostAsync(path + "/refresh", null, Token)).StatusCode); }
        finally { await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync("DROP FUNCTION refuse_flytimp CASCADE", Token)); }
    }

    [Theory]
    [InlineData("removedFromIntune", true, true)]
    [InlineData("reportCollectionPaused", true, true)]
    [InlineData("reportCollectionPaused", false, false)]
    public async Task A_removed_app_is_not_healthy_and_leaves_the_list_once_confirmed(string field, bool value, bool gone)
    {
        fake.Change = (field, value);
        await Setup();
        var summary = (await admin.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("healthy").GetInt32());
        Assert.Equal(gone ? 21 : 22, summary.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Opening_a_stale_page_returns_the_snapshot_before_the_read_finishes()
    {
        await Setup();
        var fresh = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.False(fresh.GetProperty("refreshing").GetBoolean());
        await host.UseDatabaseAsync(db => db.FlytimpLinks.Where(l => l.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.LastAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-16)), Token));
        fake.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (await admin.GetAsync(ListPath, Token)).EnsureSuccessStatusCode();
        (await admin.GetAsync(ListPath + "/page?customerId=" + id, Token)).EnsureSuccessStatusCode();
        Assert.False(fake.Started.Task.IsCompleted);
        var overview = await reader.GetFromJsonAsync<JsonElement>(path + "?storedOnly=true", Token);
        Assert.False(overview.GetProperty("refreshing").GetBoolean());
        Assert.Equal(fresh.GetProperty("summaryAt").GetString(), overview.GetProperty("summaryAt").GetString());
        Assert.False(fake.Started.Task.IsCompleted);
        var stale = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        Assert.True(stale.GetProperty("refreshing").GetBoolean());
        Assert.Equal(fresh.GetProperty("summaryAt").GetString(), stale.GetProperty("summaryAt").GetString());
        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var read = factory.Services.GetRequiredService<FlytimpRefresh>().Run(id, false);
        fake.Pause.SetResult();
        await read;
        Assert.Equal(2, fake.ReportingCalls);
    }

    [Fact]
    public async Task Parallel_refreshes_share_one_read_and_suspension_stops_reads()
    {
        await Setup();
        var refresh = path + "/refresh";
        fake.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = reader.PostAsync(refresh, null, Token);
        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var service = factory.Services.GetRequiredService<FlytimpRefresh>();
        var parallel = service.Run(id, true);
        fake.Pause.SetResult();
        await parallel;
        (await first).EnsureSuccessStatusCode();
        Assert.Equal(2, fake.ReportingCalls);

        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, "suspended"), Token));
        Assert.Equal(HttpStatusCode.Conflict, (await reader.PostAsync(refresh, null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(path + "/test", input, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(path, input, Token)).StatusCode);
        (await admin.DeleteAsync(path, Token)).EnsureSuccessStatusCode();
        Assert.Equal(2, fake.ReportingCalls);
    }

    [Fact]
    public async Task Failed_reads_keep_the_last_report_and_throttling_defers_new_reads()
    {
        await Setup();
        var refresh = path + "/refresh";
        var before = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        var summary = before.GetProperty("summary");
        foreach (var error in new[] { "redirect", "malformed", "oversize", "timeout", "network", "503", "403", "401", "429" })
        {
            fake.Error = error;
            var result = await admin.PostAsync(refresh, null, Token);
            var body = await result.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal(before.GetProperty("summaryAt").GetString(), body.GetProperty("summaryAt").GetString());
            Assert.True(body.GetProperty("unavailable").GetBoolean(), error);
            Assert.Equal(error is not ("401" or "403"), body.GetProperty("ready").GetBoolean());
            Assert.Equal(summary.GetRawText(), body.GetProperty("summary").GetRawText());
            if (error == "401") Assert.Contains("revoked", body.GetProperty("userErrorReason").GetString());
        }
        var calls = fake.ReportingCalls;
        (await admin.PostAsync(refresh, null, Token)).EnsureSuccessStatusCode();
        Assert.Equal(calls, fake.ReportingCalls);
    }

    [Fact]
    public void Expiry_is_inclusive_in_Vienna()
    {
        var now = DateTimeOffset.UtcNow;
        var today = Platform.Core.Modules.Customers.SubscriptionDates.LocalDate(now);
        Assert.True(FlytimpHealth.Check(true, now, today, null).Ready);
        Assert.False(FlytimpHealth.Check(true, now, today.AddDays(-1), null).Ready);
    }

    private const string ListPath = "/api/v1/admin/flytimp";
    private Task<HttpResponseMessage> Show(bool show = true) =>
        admin.PutAsJsonAsync(path + "/visibility", new { showToCustomer = show }, Token);

    private async Task CheckState(string state, bool ready, bool shown, bool? visible = null)
    {
        var list = await admin.GetAsync(ListPath, Token);
        Assert.True(list.Headers.CacheControl?.NoStore);
        var body = await list.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain(Credential, body);
        Assert.DoesNotContain("credentialEncrypted", body);
        var row = JsonDocument.Parse(body).RootElement.EnumerateArray().Single(r => r.GetProperty("customerId").GetGuid() == id);
        var status = await reader.GetFromJsonAsync<JsonElement>(path, Token);
        foreach (var value in new[] { row, status })
        {
            Assert.Equal(state, value.GetProperty("state").GetString());
            Assert.Equal(ready, value.GetProperty("ready").GetBoolean());
            Assert.Equal(ready, value.GetProperty("readyReason").GetString() == null);
            Assert.Equal(visible ?? shown, value.GetProperty("portalVisible").GetBoolean());
            Assert.Equal(shown, value.TryGetProperty("showToCustomer", out var flag) && flag.GetBoolean());
        }
    }

    [Theory]
    [InlineData("suspended", false)]
    [InlineData("active", true)]
    public async Task A_closed_portal_preserves_permission_and_connection_health(string status, bool held)
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        await CheckState("ready", true, true);
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Status, status).SetProperty(c => c.AccessHold, held), Token));
        await CheckState("ready", true, true, visible: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(portal, Token)).StatusCode);
    }

    [Fact]
    public async Task Only_admins_can_list_test_and_manage_connections()
    {
        await Setup(false);
        foreach (var client in new[] { reader, viewer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(ListPath, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/test", input, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, input, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path + "/visibility", new { showToCustomer = true }, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(path, Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Unconfigured_visibility_and_missing_reports_are_refused()
    {
        await Setup(false);
        Assert.Equal(HttpStatusCode.Conflict, (await Show()).StatusCode);
        (await admin.PutAsJsonAsync(path, input, Token)).EnsureSuccessStatusCode();
        await host.UseDatabaseAsync(db => db.FlytimpLinks.Where(l => l.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.SummaryAt, (DateTimeOffset?)null)
                .SetProperty(l => l.Summary, (string?)null), Token));
        Assert.Equal(HttpStatusCode.Conflict, (await Show()).StatusCode);
        await CheckState("unavailable", false, false);
    }

    [Fact]
    public async Task Test_reads_without_saving_and_save_checks_the_mapping_again()
    {
        await Setup(false);
        using (factory.Services.GetRequiredService<FlytimpRefresh>().Reserve(id))
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(path + "/test", input, Token)).StatusCode);
        var test = await admin.PostAsJsonAsync(path + "/test", input, Token);
        Assert.True(test.Headers.CacheControl?.NoStore);
        var match = await test.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.DoesNotContain(Credential, match.GetRawText());
        Assert.Equal("test", match.GetProperty("flytimpCustomerId").GetString());
        Assert.Equal("Test", match.GetProperty("flytimpCustomerName").GetString());
        Assert.Equal(fake.Directory, match.GetProperty("tenantId").GetString());
        await CheckState("not_configured", false, false);
        fake.CustomerId = "changed";
        var result = await admin.PutAsJsonAsync(path, new { baseUrl = Address, credential = Credential, flytimpCustomerId = "test" }, Token);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Equal(2, fake.ReportingCalls);
        await CheckState("not_configured", false, false);
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.CustomerId == id && e.Action.StartsWith("flytimp."), Token)));
        Assert.DoesNotContain(host.Logs, line => line.Contains(Credential));
    }

    [Fact]
    public async Task Broad_credentials_work_only_for_existing_reads()
    {
        await Setup();
        fake.Extra = true;
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(path + "/test", input, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, input, Token)).StatusCode);
        (await reader.PostAsync(path + "/refresh", null, Token)).EnsureSuccessStatusCode();
        await CheckState("ready", true, false);
        Assert.Equal(2, fake.ReportingCalls);
    }

    [Theory]
    [InlineData("401")]
    [InlineData("mapping")]
    [InlineData("expired")]
    [InlineData("encryption")]
    public async Task Definite_failures_block_enabling_but_never_hide_a_visible_report(string failure)
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        if (failure == "401") fake.Error = failure;
        if (failure == "mapping") fake.CustomerId = "changed";
        if (failure == "expired") await host.UseDatabaseAsync(db => db.FlytimpLinks.Where(l => l.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.CredentialExpiresAt, DateOnly.MinValue), Token));
        if (failure == "encryption") await host.UseDatabaseAsync(db => db.FlytimpLinks.Where(l => l.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.CredentialEncrypted, "broken"), Token));
        (await reader.PostAsync(path + "/refresh", null, Token)).EnsureSuccessStatusCode();
        await CheckState("needs_attention", false, true);
        (await viewer.GetAsync(portal, Token)).EnsureSuccessStatusCode();
        (await Show(false)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await Show()).StatusCode);
        await CheckState("needs_attention", false, false);
    }

    [Theory]
    [InlineData("The FLYTIMP credential has expired or was revoked. Replace it.")]
    [InlineData("FLYTIMP must have exactly one matching customer. Check the directory and credential scope.")]
    [InlineData("The FLYTIMP credential could not be secured. Check the encryption key and replace the credential.")]
    public async Task Failures_saved_by_earlier_releases_still_block_enabling(string saved)
    {
        await Setup();
        await host.UseDatabaseAsync(db => db.FlytimpLinks.Where(l => l.CustomerId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(l => l.UserErrorReason, saved), Token));
        await CheckState("needs_attention", false, false);
        Assert.Equal(HttpStatusCode.Conflict, (await Show()).StatusCode);
    }

    [Fact]
    public async Task Testing_a_connected_customer_saves_nothing()
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        Task<string> Saved() => host.UseDatabaseAsync(async db =>
            JsonSerializer.Serialize(await db.FlytimpLinks.AsNoTracking().SingleAsync(l => l.CustomerId == id, Token)));
        var before = await Saved();
        fake.CustomerId = "changed";
        (await admin.PostAsJsonAsync(path + "/test", new { baseUrl = "https://new.example.test", credential = Credential }, Token)).EnsureSuccessStatusCode();
        Assert.Equal(before, await Saved());
    }

    [Fact]
    public async Task Temporary_failure_preserves_access_and_defers_test_and_save()
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        fake.Error = "429";
        (await reader.PostAsync(path + "/refresh", null, Token)).EnsureSuccessStatusCode();
        await CheckState("unavailable", true, true);
        (await Show(false)).EnsureSuccessStatusCode();
        (await Show()).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(path + "/test", input, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, input, Token)).StatusCode);
        Assert.Equal(2, fake.ReportingCalls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Only_rotation_keeps_visibility(bool origin, bool mapping)
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        var baseUrl = origin ? "https://new.example.test" : Address + "/";
        if (mapping) fake.CustomerId = "changed";
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, new { baseUrl }, Token)).StatusCode);
        fake.Error = "401";
        var replacement = new { baseUrl, credential = Credential };
        var before = await admin.GetStringAsync(path, Token);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, replacement, Token)).StatusCode);
        Assert.Equal(before, await admin.GetStringAsync(path, Token));
        fake.Error = null;
        (await admin.PutAsJsonAsync(path, replacement, Token)).EnsureSuccessStatusCode();
        await CheckState("ready", true, !origin && !mapping);
        var detail = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == id && e.Action == "flytimp.credential.replaced")
            .Select(e => e.Detail).SingleAsync(Token));
        Assert.DoesNotContain(Credential, detail!);
        Assert.Equal(origin || mapping, detail!.Contains("visibilityTurnedOff", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Visibility_cannot_cross_a_concurrent_replacement_in_either_order()
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        fake.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.CustomerId = "changed";
        var replacement = admin.PutAsJsonAsync(path, input, Token);
        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(HttpStatusCode.Conflict, (await Show()).StatusCode);
        fake.Pause.SetResult();
        var saved = await replacement;
        saved.EnsureSuccessStatusCode();
        Assert.Contains("Portal visibility was turned off", await saved.Content.ReadAsStringAsync(Token));
        await CheckState("ready", true, false);
        await host.UseDatabaseAsync(async db =>
        {
            var stale = await db.FlytimpLinks.SingleAsync(l => l.CustomerId == id, Token);
            fake.CustomerId = "test";
            (await admin.PutAsJsonAsync(path, input, Token)).EnsureSuccessStatusCode();
            stale.ShowToCustomer = true;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(Token));
            return true;
        });
        await CheckState("ready", true, false);
    }

    private Task<JsonElement> Refresh() => Read(reader.PostAsync(path + "/refresh", null, Token));
    private static async Task<JsonElement> Read(Task<HttpResponseMessage> request)
    {
        var response = await request;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"apps":null}""")]
    [InlineData("""{"applications":[]}""")]
    [InlineData("""{"apps":[null]}""")]
    [InlineData("""{"apps":{}}""")]
    [InlineData("null")]
    public async Task An_answer_without_a_readable_app_list_keeps_the_last_report(string body)
    {
        await Setup();
        var before = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        fake.ReportingBody = body;
        var after = await Refresh();
        Assert.True(after.GetProperty("unavailable").GetBoolean());
        Assert.Equal(before.GetProperty("summaryAt").GetString(), after.GetProperty("summaryAt").GetString());
        Assert.Equal(before.GetProperty("summary").GetRawText(), after.GetProperty("summary").GetRawText());
    }

    [Fact]
    public async Task An_unknown_issue_status_is_not_counted_as_no_issues()
    {
        fake.IssueStatus = "snoozed";
        await Setup();
        var summary = (await admin.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("summary");
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("openIssues").ValueKind);
        Assert.Equal(0, summary.GetProperty("healthy").GetInt32());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("foreign")]
    [InlineData("remapped")]
    public async Task A_customer_that_disappears_or_points_elsewhere_is_not_read_and_recovers(string change)
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        var before = await Read(viewer.GetAsync(portal, Token));
        var own = fake.Directory;
        if (change == "missing") fake.Missing = true;
        else if (change == "foreign") fake.Directory = Guid.NewGuid().ToString();
        else fake.CustomerId = "changed";
        fake.Requests.Clear();
        var broken = await Refresh();
        Assert.Equal(FlytimpHealth.Mismatch, broken.GetProperty("userErrorReason").GetString());
        Assert.Equal(["/api/automation/v1/customers"], fake.Requests); // Only the directory, nothing of any record.

        // The customer keeps the last own report, marked as unavailable, without the reason or the connection.
        var shown = await Read(viewer.GetAsync(portal, Token));
        Assert.Equal(["refreshing", "summary", "summaryAt", "unavailable"], shown.EnumerateObject().Select(p => p.Name).Order());
        Assert.True(shown.GetProperty("unavailable").GetBoolean());
        Assert.Equal(before.GetProperty("summary").GetRawText(), shown.GetProperty("summary").GetRawText());

        fake.Missing = false;
        fake.Directory = own;
        fake.CustomerId = "test";
        fake.Name = "Renamed";
        var recovered = await Refresh();
        Assert.False(recovered.GetProperty("unavailable").GetBoolean());
        Assert.Equal("Renamed", recovered.GetProperty("flytimpCustomerName").GetString());
        Assert.True(recovered.GetProperty("portalVisible").GetBoolean());
        Assert.NotEqual(before.GetProperty("summaryAt").GetString(), recovered.GetProperty("summaryAt").GetString());
        await CheckState("ready", true, true);
    }

    [Fact]
    public async Task The_whole_read_has_one_deadline_and_keeps_the_last_report()
    {
        // No request timeout here, so only the deadline of the read can end it. Time moves only when this test says so.
        var clock = new ManualClock();
        await Setup(configure: services =>
        {
            services.AddHttpClient("Flytimp", client => client.Timeout = Timeout.InfiniteTimeSpan);
            services.AddSingleton(provider => new FlytimpClient(provider.GetRequiredService<IHttpClientFactory>())
                { Clock = clock });
        });
        Task<string?> Saved() => host.UseDatabaseAsync(db => db.FlytimpLinks.Where(l => l.CustomerId == id)
            .Select(l => l.Summary).SingleAsync(Token));
        var summary = await Saved();
        var before = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        var waiting = Channel.CreateUnbounded<TaskCompletionSource>();
        fake.Gate = async token =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Writer.TryWrite(gate);
            await gate.Task.WaitAsync(token);
        };
        // These limits only stop a broken test from hanging. They do not decide the result.
        async Task<TaskCompletionSource> Request() =>
            await waiting.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Token);
        var refresh = reader.PostAsync(path + "/refresh", null, Token);
        var directory = await Request();
        clock.Advance(TimeSpan.FromSeconds(6));
        directory.SetResult();
        var reporting = await Request();
        // 12 seconds for the read, but only 6 for this request.
        clock.Advance(TimeSpan.FromSeconds(6));
        fake.Gate = null;
        reporting.TrySetResult();
        var after = await Read(refresh.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.True(after.GetProperty("unavailable").GetBoolean());
        Assert.Equal(before.GetProperty("summaryAt").GetString(), after.GetProperty("summaryAt").GetString());
        Assert.Equal(summary, await Saved());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"issues":null}""")]
    [InlineData("""{"items":[]}""")]
    public async Task An_answer_without_an_issue_list_keeps_the_last_report(string body)
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        var before = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        var shownBefore = await Read(viewer.GetAsync(portal, Token));
        fake.HealthBody = body;
        var after = await Refresh();
        var shown = await Read(viewer.GetAsync(portal, Token));
        foreach (var (old, value) in new[] { (before, after), (shownBefore, shown) })
        {
            Assert.True(value.GetProperty("unavailable").GetBoolean());
            Assert.Equal(old.GetProperty("summaryAt").GetString(), value.GetProperty("summaryAt").GetString());
            Assert.Equal(old.GetProperty("summary").GetRawText(), value.GetProperty("summary").GetRawText());
        }
    }

    [Fact]
    public async Task An_empty_issue_list_is_a_complete_answer()
    {
        await Setup();
        (await Show()).EnsureSuccessStatusCode();
        var before = await admin.GetFromJsonAsync<JsonElement>(path, Token);
        fake.HealthBody = """{"issues":[]}""";
        var after = await Refresh();
        var shown = await Read(viewer.GetAsync(portal, Token));
        foreach (var value in new[] { after, shown })
        {
            Assert.False(value.GetProperty("unavailable").GetBoolean());
            Assert.NotEqual(before.GetProperty("summaryAt").GetString(), value.GetProperty("summaryAt").GetString());
            Assert.Equal(0, value.GetProperty("summary").GetProperty("openIssues").GetInt32());
        }
    }

    private sealed class Reports : HttpMessageHandler
    {
        public string Directory = Guid.NewGuid().ToString();
        public bool Extra;
        public string CustomerId = "test";
        public string Name = "Test";
        public bool Missing;
        public string? ReportingBody;
        public string? HealthBody;
        public System.Collections.Concurrent.ConcurrentQueue<string> Requests = new();
        public string IssueStatus = "open";
        public string? Error;
        public (string Field, object? Value)? Change;
        private object? Value(string field, object? value) => Change?.Field == field ? Change.Value.Value : value;
        public int ReportingCalls;
        public TaskCompletionSource? Pause;
        public Func<CancellationToken, Task>? Gate;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Get || request.Headers.Authorization?.Parameter != Credential)
                throw new InvalidOperationException();
            const string root = "/api/automation/v1/customers";
            Requests.Enqueue(request.RequestUri!.AbsolutePath);
            if (Gate is { } gate) await gate(token);
            switch (request.RequestUri!.AbsolutePath)
            {
                case root:
                    var items = new[] { new { id = CustomerId, name = Name, directoryId = Directory } }.ToList();
                    if (Missing) items.Clear();
                    if (Extra) items.Add(new { id = "other", name = "Other", directoryId = Guid.NewGuid().ToString() });
                    return new() { Content = JsonContent.Create(new { items }) };
                case root + "/changed/update-health":
                case root + "/test/update-health":
                    if (HealthBody != null) return new() { Content = new StringContent(HealthBody, null, "application/json") };
                    return new() { Content = JsonContent.Create(new { issues = new[] { new { appId = "abc", status = IssueStatus, message = "private-user" } } }) };
                case root + "/changed/reporting":
                case root + "/test/reporting":
                    ReportingCalls++;
                    if (Pause != null) { Started.TrySetResult(); await Pause.Task.WaitAsync(token); }
                    if (ReportingBody != null) return new() { Content = new StringContent(ReportingBody, null, "application/json") };
                    return Error switch
                    {
                        "timeout" => throw new TaskCanceledException(),
                        "network" => throw new HttpRequestException(),
                        "503" => new(HttpStatusCode.ServiceUnavailable),
                        "403" => new(HttpStatusCode.Forbidden),
                        "401" => new(HttpStatusCode.Unauthorized),
                        "429" => new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromHours(1)) } },
                        "redirect" => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(Address) } },
                        "malformed" => new() { Content = new StringContent("{", null, "application/json") },
                        "oversize" => new() { Content = JsonContent.Create(new { apps = Array.Empty<object>(), other = new string('x', 2100000) }) },
                        _ => new() { Content = JsonContent.Create(new { apps = Enumerable.Range(0, 22).Select(n => new
                        {
                            appId = n == 0 ? "abc" : n.ToString(), name = n == 0 ? $"Editor ({Directory})" : "Editor", device = "private-device",
                            collectedAt = Value("collectedAt", DateTimeOffset.UtcNow), collectionFreshness = "fresh", complete = Value("complete", true), appStatus = Value("appStatus", "available"),
                            removedFromIntune = n == 1 ? Value("removedFromIntune", false) : false,
                            reportCollectionPaused = n == 1 ? Value("reportCollectionPaused", null) : null,
                            assignmentDisposition = n == 1 && Change?.Field == "reportCollectionPaused" ? "removed-from-intune" : null,
                            summary = n != 1 ? null : new { available = true, complete = true, staleOrUndatedDevices = Value("staleOrUndatedDevices", 0),
                                unidentifiedObservations = Value("unidentifiedObservations", 0), counts = new
                            {
                                installed = 4, failed = 0, uninstallFailed = 0, notInstalled = 0, pendingInstall = 0, unknown = 0, notApplicable = 0
                            } }
                        }) }) }
                    };
                default: throw new InvalidOperationException();
            }
        }
    }
}

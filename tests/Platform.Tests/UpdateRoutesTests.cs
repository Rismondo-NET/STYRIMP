using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class UpdateRoutesTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>, IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string PathBase = "/api/v1/admin/updates";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("platform-updates-");
    private static readonly object Selection = new { version = "1.2.3", releaseId = 123 };
    private string RequestFile => Path.Combine(_root.FullName, "inbox", "request.json");

    public void Dispose() => _root.Delete(true);

    private async Task<HttpClient> Admin()
    {
        _root.CreateSubdirectory("inbox");
        File.WriteAllText(Path.Combine(_root.FullName, "work.lock"), "");
        File.WriteAllText(Path.Combine(_root.FullName, "queue.lock"), "");
        File.WriteAllText(MaintenanceLock, "");
        var admin = await host.AddPartnerAsync();
        var factory = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new UpdateExchange(_root.FullName, "1.0.0"))));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        return client;
    }

    private string MaintenanceLock => Path.Combine(_root.FullName, "maintenance.lock");

    private void Status(string state, object? lastResult = null, DateTimeOffset? retryAt = null) =>
        File.WriteAllText(Path.Combine(_root.FullName, "status.json"), JsonSerializer.Serialize(new
        {
            state, installedVersion = "1.0.0", release = new { version = "1.2.3", releaseId = 123, notes = "<b>release</b>" },
            lastResult, retryAt, privateField = "never return this"
        }));

    [Fact]
    public void Ready_to_check_is_distinct_from_a_failed_trial_readiness_probe()
    {
        Assert.Null(new UpdateStatus("ready", "1.0.0").Message);
        Assert.Contains("did not become ready", new UpdateStatus("failed", "1.0.0", Cause: "ready").Message);
    }

    [Fact]
    public async Task Reports_only_measured_downloads_and_notes_for_the_installed_version()
    {
        using var client = await Admin();
        foreach (var (state, done, version, measured) in new[] {
            ("preparing", 50, "1.0.0", true), ("failed", 50, "1.2.3", false), ("preparing", 101, "1.0.0", false) })
        {
            File.WriteAllText(Path.Combine(_root.FullName, "status.json"), JsonSerializer.Serialize(new
            {
                state, installedVersion = "1.0.0", fromVersion = "0.9.0",
                progress = new { done, total = 100, path = "private" },
                installedRelease = new { version, releaseId = 42, notes = "## Changes", notesTruncated = true }
            }));
            var body = await client.GetStringAsync(PathBase, Token);
            Assert.DoesNotContain("private", body);
            var result = JsonSerializer.Deserialize<UpdateStatus>(body, JsonSerializerOptions.Web)!;
            Assert.Equal(measured ? new UpdateProgress(50, 100) : null, result.Progress);
            Assert.Equal(version == "1.0.0", result.InstalledRelease?.NotesTruncated == true);
            Assert.Equal("0.9.0", result.FromVersion);
        }
    }

    [Theory]
    [InlineData("Customer.Viewer")]
    [InlineData("Customer.DeviceOperator")]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("partner.admin")]
    public async Task Only_exact_partner_admin_can_access_any_update_endpoint(string role)
    {
        using var client = role.StartsWith("Customer") ? (await host.AddCustomerAsync(role)).Client : await host.AddPartnerAsync(role);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(PathBase, Token)).StatusCode);
        foreach (var action in new[] { "check", "prepare", "install", "cancel", "source", "schedule" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{PathBase}/{action}", Selection, Token)).StatusCode);
    }

    [Fact]
    public async Task Requires_prepared_version_and_identity_and_rejects_competing_requests()
    {
        using var client = await Admin();
        Status("available");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{PathBase}/install", Selection, Token)).StatusCode);
        Status("prepared");
        foreach (var stale in new[] { new { version = "1.2.4", releaseId = 123 }, new { version = "1.2.3", releaseId = 9 } })
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{PathBase}/install", stale, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{PathBase}/install", new { }, Token)).StatusCode);
        Assert.False(File.Exists(RequestFile));
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync($"{PathBase}/install", Selection, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{PathBase}/cancel", Selection, Token)).StatusCode);
        using var file = JsonDocument.Parse(File.ReadAllText(RequestFile));
        Assert.Equal("install", file.RootElement.GetProperty("action").GetString());
        Assert.Equal(123, file.RootElement.GetProperty("releaseId").GetInt64());
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(RequestFile));
    }

    [Theory]
    [InlineData("check", "current")]
    [InlineData("prepare", "available")]
    [InlineData("cancel", "prepared")]
    public async Task Audit_request_before_publication_and_reconcile_outcome_once(string action, string state)
    {
        using var client = await Admin();
        Status(state);
        var response = await client.PostAsJsonAsync($"{PathBase}/{action}", action == "check" ? new { } : Selection, Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("requestId").GetString();
        var guid = Guid.ParseExact(id!, "N");
        Assert.Contains(id!, File.ReadAllText(RequestFile));
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.TargetId == guid, Token)));
        File.Delete(RequestFile);
        Status("failed", new { id, action, state = "failed", cause = "digest", at = DateTimeOffset.UtcNow, rolledBack = false });
        var reads = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.GetAsync(PathBase, Token)));
        foreach (var get in reads)
        {
            Assert.Equal("no-store", get.Headers.CacheControl?.ToString());
            var body = await get.Content.ReadAsStringAsync(Token);
            Assert.Contains("SHA-256", body);
            Assert.DoesNotContain("never return this", body);
        }
        Assert.Equal(1, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(e => e.TargetId == guid
            && e.Action == "platform.update.outcome" && e.Result == "failure", Token)));
    }

    [Fact]
    public async Task Source_token_goes_to_the_host_only_and_is_checked_first()
    {
        const string secret = "github_pat_fixture";
        using var client = await Admin();
        Status("unconfigured");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync($"{PathBase}/check", new { }, Token)).StatusCode);
        foreach (var bad in new object[]
        {
            new { }, new { token = (string?)null }, new { token = "a'b" }, new { token = secret + "\n" },
            new { token = secret, repository = "owner/repo" }, new { token = secret, version = (string?)null }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{PathBase}/source", bad, Token)).StatusCode);
        using (new FileStream(MaintenanceLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{PathBase}/source", new { token = secret }, Token)).StatusCode);
        Status("current", retryAt: DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync($"{PathBase}/source", new { token = secret }, Token)).StatusCode);
        Assert.False(File.Exists(RequestFile));
        Status("unconfigured");
        var response = await client.PostAsJsonAsync($"{PathBase}/source", new { token = secret }, Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.DoesNotContain(secret, await response.Content.ReadAsStringAsync(Token));
        using (var file = JsonDocument.Parse(File.ReadAllText(RequestFile)))
        {
            Assert.Equal(["id", "action", "token"], file.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(secret, file.RootElement.GetProperty("token").GetString());
        }
        var id = Guid.ParseExact((await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("requestId").GetString()!, "N");
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.TargetId == id, Token));
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(audit));
        Assert.DoesNotContain(host.Logs, line => line.Contains(secret));
        File.Delete(RequestFile);
        Status("prepared");
        Assert.Equal(HttpStatusCode.Conflict,
            (await client.PostAsJsonAsync($"{PathBase}/source", new { token = secret }, Token)).StatusCode);
        Assert.False(File.Exists(RequestFile));
    }

    [Fact]
    public async Task A_request_left_unpublished_by_a_crash_is_removed_at_the_next_start()
    {
        var inbox = _root.CreateSubdirectory("inbox").FullName;
        var left = Path.Combine(inbox, Guid.NewGuid().ToString("N") + ".tmp");
        foreach (var file in new[] { left, RequestFile, Path.Combine(inbox, "certificate.tmp") }) File.WriteAllText(file, "{}");
        await new UpdateExchange(_root.FullName, "1.0.0").DiscardUnpublishedAsync(Token);
        Assert.False(File.Exists(left));
        Assert.Equal(2, Directory.GetFiles(inbox).Length);
        await new UpdateExchange(Path.Combine(_root.FullName, "missing"), null).DiscardUnpublishedAsync(Token);
    }

    [Theory]
    [InlineData("available", "Partner.Admin", "1.2.3")]
    [InlineData("current", "Partner.Admin", null)]
    [InlineData("available", "Partner.DeviceOperator", null)]
    public async Task Only_partner_admins_are_alerted_and_only_about_a_release_to_review(string state, string role, string? expected)
    {
        using var client = await Admin();
        Status(state);
        if (role != "Partner.Admin")
            client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync(role)).DefaultRequestHeaders.Authorization;
        var alerts = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token);
        Assert.Equal(expected, alerts.GetProperty("updateVersion").GetString());
    }

    [Theory]
    [InlineData("moves/1", true)]
    // Uploads from before the operation journal stay "importing" forever and must not block every update.
    [InlineData("uploads/1/autopilot/1/devices.csv", false)]
    public async Task Unfinished_device_work_blocks_installation(string storagePath, bool blocked)
    {
        using var client = await Admin();
        Status("prepared");
        var customer = await host.AddCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.CustomerId == customer.Customer.Id, Token);
            db.AutopilotBatches.Add(new AutopilotBatch
            {
                Id = Guid.NewGuid(), CustomerId = customer.Customer.Id, UploadedBy = user.Id, Status = "importing", StoragePath = storagePath,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            return await db.SaveChangesAsync(Token);
        });
        try
        {
            var result = await client.PostAsJsonAsync($"{PathBase}/install", Selection, Token);
            Assert.Equal(blocked ? HttpStatusCode.Conflict : HttpStatusCode.Accepted, result.StatusCode);
            Assert.Equal(blocked, (await result.Content.ReadAsStringAsync(Token)).Contains("UPDATE_DEVICE_WORK"));
            Assert.Equal(!blocked, File.Exists(RequestFile));
        }
        finally
        {
            await host.UseDatabaseAsync(db => db.AutopilotBatches.Where(b => b.CustomerId == customer.Customer.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, "completed"), Token));
        }
    }

    [Fact]
    public async Task Exclusive_host_lock_blocks_new_writes()
    {
        using var client = await Admin();
        Status("prepared");
        using var held = File.Open(Path.Combine(_root.FullName, "work.lock"), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsJsonAsync($"{PathBase}/install", Selection, Token)).StatusCode);
        Assert.False(File.Exists(RequestFile));
    }

    [Fact]
    public async Task Daily_checks_never_submit_an_install_and_can_be_paused_with_a_prepared_release()
    {
        using var client = await Admin();
        File.WriteAllText(Path.Combine(_root.FullName, "checks.json"), """{"enabled":true}""");
        Status("prepared");
        var path = PathBase + "/schedule";
        foreach (var body in new object[] { new { }, new { enabled = 1 }, new { enabled = true, version = "1.2.3" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, body, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync(path, new { enabled = false }, Token)).StatusCode);
        var payload = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(RequestFile));
        Assert.Equal(["id", "action", "enabled"], payload.EnumerateObject().Select(p => p.Name));
        Assert.False(payload.GetProperty("enabled").GetBoolean());
        Assert.Equal("schedule", payload.GetProperty("action").GetString());
        var status = new UpdateStatus("current", "1.2.3", AutomaticChecks: true, Connected: true, TokenStored: false);
        Assert.Contains("Private forks", (status with { Cause = "repository" }).Message);
        Assert.True(status.NextCheck > DateTimeOffset.UtcNow);
        Assert.Equal(3, status.NextCheck!.Value.Hour);
        Assert.Null((status with { AutomaticChecks = false }).NextCheck);
        Assert.Null((status with { State = "prepared" }).NextCheck);
        Assert.Null((status with { Connected = false }).NextCheck);
        Assert.True((status with { RetryAt = DateTimeOffset.UtcNow.AddDays(3) }).NextCheck > DateTimeOffset.UtcNow.AddDays(3));
    }
}

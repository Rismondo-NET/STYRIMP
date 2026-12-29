using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.API.Services.Certificates;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class GeneralSettingsTests(DatabaseFactory factory) : IClassFixture<DatabaseFactory>, IDisposable
{
    private const string Backups = "/api/v1/admin/backups";
    private const string Route = "/api/v1/admin/general";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("general-settings-");
    private readonly Guid _revision = Guid.NewGuid();
    private string FileName(string name) => Path.Combine(_root.FullName, name);
    private void Save(string name, object value) => File.WriteAllText(FileName(name), JsonSerializer.Serialize(value));
    public void Dispose() => _root.Delete(true);

    private object Change(string host = "access.example.test", bool confirm = true) => new
    {
        revision = _revision, values = new { externalHostname = host, deviceChanges = true, backgroundJobs = true },
        confirmDeviceChanges = confirm
    };

    private async Task<HttpClient> Admin()
    {
        _root.CreateSubdirectory("inbox");
        foreach (var name in new[] { "work.lock", "maintenance.lock", "queue.lock" }) Save(name, "");
        Save("settings-result.json", new { revision = _revision, externalHostname = "", privateField = "never return" });
        using var admin = await factory.AddPartnerAsync();
        var client = factory.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddSingleton(new UpdateExchange(_root.FullName, "1.0.0"));
            s.AddSingleton(new CertificateExchange(_root.FullName, "1.0.0"));
            s.AddSingleton(new GeneralSettingsExchange(_root.FullName));
        })).CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        return client;
    }

    [Theory]
    [InlineData("Partner.DeviceOperator")]
    [InlineData("partner.admin")]
    [InlineData("Customer.Admin")]
    public async Task Only_exact_partner_administrators_can_read_or_change_settings(string role)
    {
        using var other = role.StartsWith("Customer") ? (await factory.AddCustomerAsync(role)).Client : await factory.AddPartnerAsync(role);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Backups, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(Backups, Change(), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Route, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync(Route, Change(), Token)).StatusCode);
    }

    [Fact]
    public async Task Requires_exact_fields_dns_and_explicit_device_confirmation()
    {
        using var client = await Admin();
        foreach (var name in new[] { "example", "a..b", "127.0.0.1", "https://x.test", "-host.test", "x.test:443",
            "x.test\nOTHER=true", new string('a', 64) + ".test" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route, Change(name), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route, Change(confirm: false), Token)).StatusCode);
        var json = JsonSerializer.Serialize(Change());
        foreach (var invalid in new[] { json.Replace("\"values\":{", "\"values\":{\"LICENSES_PROVIDER_WRITES_ENABLED\":true,"),
            json.Replace("\"confirmDeviceChanges\":true", "\"confirmDeviceChanges\":true,\"confirmDeviceChanges\":true"),
            json.Replace("\"deviceChanges\":true,", ""), json.Replace("true", "1"), "{\"key\":\"ignored\"}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(Route, new StringContent(invalid, Encoding.UTF8, "application/json"), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsJsonAsync(Route, new string('a', 4097), Token)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.PostAsync(Route, new StringContent("test"), Token)).StatusCode);
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
    }

    [Fact]
    public async Task Customer_name_is_distinct_and_published_with_the_revision()
    {
        using var client = await Admin();
        foreach (var customer in new[] { "https://portal.test", "access.example.test", "portal.example.test" })
        {
            var response = await client.PostAsJsonAsync(Route, new
            {
                revision = _revision, confirmDeviceChanges = false,
                values = new { externalHostname = "access.example.test", customerHostname = customer,
                    deviceChanges = false, backgroundJobs = false }
            }, Token);
            Assert.Equal(customer == "portal.example.test" ? HttpStatusCode.Accepted : HttpStatusCode.BadRequest, response.StatusCode);
        }
        var request = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(FileName("inbox/settings.json")));
        Assert.Equal("portal.example.test", request.GetProperty("values").GetProperty("customerHostname").GetString());
        Assert.Equal("", request.GetProperty("expected").GetProperty("customerHostname").GetString());
    }

    [Fact]
    public async Task Refuses_during_maintenance_or_unfinished_device_work()
    {
        using var client = await Admin();
        async Task Busy() => Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Route, Change(), Token)).StatusCode);
        using (File.Open(FileName("maintenance.lock"), FileMode.Open, FileAccess.Read, FileShare.None)) await Busy();
        foreach (var path in new[] { "inbox/request.json", "inbox/certificate.json", "certificate-busy", "inbox/settings.json", "backup-busy", "inbox/backup.json" })
        {
            Save(path, "");
            await Busy();
            File.Delete(FileName(path));
        }
        Save("status.json", new { state = "installing" });
        await Busy();
        File.Delete(FileName("status.json"));
        var customer = await factory.AddCustomerAsync();
        var batch = Guid.NewGuid();
        await factory.UseDatabaseAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.CustomerId == customer.Customer.Id, Token);
            db.AutopilotBatches.Add(new AutopilotBatch
            {
                Id = batch, CustomerId = customer.Customer.Id, UploadedBy = user.Id, Status = "importing", StoragePath = "moves/test",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            return await db.SaveChangesAsync(Token);
        });
        try { await Busy(); }
        finally { await factory.UseDatabaseAsync(db => db.AutopilotBatches.Where(b => b.Id == batch).ExecuteDeleteAsync(Token)); }
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
    }

    [Fact]
    public async Task Publishes_only_allowed_changes_and_reads_effective_settings_and_outcome_once()
    {
        using var client = await Admin();
        var first = await client.GetAsync(Route, Token);
        Assert.Equal("no-store", first.Headers.CacheControl?.ToString());
        var body = await first.Content.ReadAsStringAsync(Token);
        Assert.DoesNotContain("never return", body);
        Assert.DoesNotContain("license", body, StringComparison.OrdinalIgnoreCase);
        var current = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("values");
        Assert.False(current.GetProperty("backgroundJobs").GetBoolean());
        Assert.False(current.GetProperty("deviceChanges").GetBoolean());
        var response = await client.PostAsJsonAsync(Route, Change(), Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("requestId").GetGuid();
        var request = Assert.Single(Directory.GetFiles(FileName("inbox")));
        Assert.Equal("settings.json", Path.GetFileName(request));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(request));
        var payload = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(request));
        Assert.Equal(id, payload.GetProperty("requestId").GetGuid());
        Assert.Equal(_revision, payload.GetProperty("revision").GetGuid());
        Assert.True(payload.GetProperty("confirmDeviceChanges").GetBoolean());
        Assert.Equal(current.ToString(), payload.GetProperty("expected").ToString());
        Assert.Equal(4, payload.GetProperty("values").EnumerateObject().Count());
        File.Delete(request);
        Save("settings-result.json", new { revision = Guid.NewGuid(), externalHostname = "", lastResult = new { requestId = id, state = "restored" } });
        var reads = await Task.WhenAll(client.GetStringAsync(Route, Token), client.GetStringAsync(Route, Token));
        Assert.All(reads, data => Assert.Contains("restored", data));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Route, Change(), Token)).StatusCode);
        var events = await factory.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == id).ToListAsync(Token));
        var actor = Assert.Single(events, e => e.Action == "settings.requested").UserId;
        Assert.NotNull(actor);
        Assert.Equal(actor, Assert.Single(events, e => e.Action == "settings.outcome" && e.Result == "failure").UserId);
    }

    private void BackupStatus(bool low = false, object? last = null, object[]? scheduled = null) =>
        Save("backup-result.json", new
        {
            revision = _revision, values = new { enabled = false, time = "03:00", keep = 14 }, lowSpace = low,
            freeBytes = 20000000L, lastResult = last, lastRun = last, scheduled = scheduled ?? [],
            backups = new[] { new { at = DateTimeOffset.UtcNow, sizeBytes = 1234L, verified = true, path = "private" } },
            total = 1, hostname = "private"
        });

    [Fact]
    public async Task Backup_requires_explicit_values_or_null_and_refuses_low_space_and_busy_platform()
    {
        using var client = await Admin();
        var run = new { revision = _revision, values = (object?)null };
        BackupStatus(low: true);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Backups, run, Token)).StatusCode);
        BackupStatus();
        foreach (var values in new object[] { new { }, new { enabled = false, time = "24:00", keep = 1 },
            new { enabled = false, time = "02:30", keep = 91 }, new { enabled = true, time = "01:00", keep = 0 },
            new { enabled = true, time = "02:30", keep = 14, path = "other" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Backups, new { revision = _revision, values }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Backups, new { revision = _revision }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Backups, new { revision = Guid.NewGuid(), run.values }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsJsonAsync(Backups, new string('x', 4097), Token)).StatusCode);
        foreach (var name in new[] { "inbox/settings.json", "inbox/request.json", "inbox/certificate.json", "certificate-busy", "backup-busy" })
        {
            Save(name, "");
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Backups, run, Token)).StatusCode);
            File.Delete(FileName(name));
        }
        using (File.Open(FileName("maintenance.lock"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Backups, run, Token)).StatusCode);
        Assert.Empty(Directory.GetFiles(FileName("inbox")));
        BackupStatus(last: new { requestId = Guid.NewGuid(), state = "private", at = DateTimeOffset.UtcNow });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Backups, Token)).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Backup_serializes_requests_and_audits_each_result_once_without_host_details(bool run)
    {
        using var client = await Admin();
        BackupStatus();
        var values = run ? null : new { enabled = true, time = "02:30", keep = 5 };
        var body = new { revision = _revision, values };
        var submissions = await Task.WhenAll(client.PostAsJsonAsync(Backups, body, Token), client.PostAsJsonAsync(Backups, body, Token));
        var request = Assert.Single(submissions, r => r.StatusCode == HttpStatusCode.Accepted);
        Assert.Single(submissions, r => r.StatusCode == HttpStatusCode.Conflict);
        var id = (await request.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("requestId").GetGuid();
        var path = FileName("inbox/backup.json");
        var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
        Assert.Equal(id, data.GetProperty("requestId").GetGuid());
        Assert.Equal(run, data.GetProperty("values").ValueKind == JsonValueKind.Null);
        Assert.Equal(3, data.EnumerateObject().Count());
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        File.Delete(path);
        var automatic = Guid.NewGuid();
        var earlier = Guid.NewGuid();
        BackupStatus(last: new { requestId = id, state = run ? "verified" : "saved", at = DateTimeOffset.UtcNow },
            scheduled: [new { requestId = earlier, state = "verified", at = DateTimeOffset.UtcNow.AddDays(-1) },
                new { requestId = automatic, state = "failed", at = DateTimeOffset.UtcNow }]);
        var reads = await Task.WhenAll(client.GetAsync(Backups, Token), client.GetAsync(Backups, Token));
        foreach (var read in reads)
        {
            read.EnsureSuccessStatusCode();
            Assert.Equal("no-store", read.Headers.CacheControl?.ToString());
            Assert.DoesNotContain("private", await read.Content.ReadAsStringAsync(Token));
        }
        var events = await factory.UseDatabaseAsync(db => db.AuditEvents
            .Where(e => e.TargetId == id || e.TargetId == automatic || e.TargetId == earlier).ToListAsync(Token));
        var actor = Assert.Single(events, e => e.Action == "backup.requested").UserId;
        Assert.NotNull(actor);
        Assert.Equal(actor, Assert.Single(events, e => e.Action == "backup.outcome" && e.Result == "success").UserId);
        Assert.Null(Assert.Single(events, e => e.Action == "backup.scheduled" && e.Result == "failure").UserId);
        Assert.Null(Assert.Single(events, e => e.Action == "backup.scheduled" && e.Result == "success").UserId);
    }
}

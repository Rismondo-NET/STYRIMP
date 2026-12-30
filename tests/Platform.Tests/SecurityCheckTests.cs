using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Services;
using static Platform.Core.Services.SecurityChecks;

namespace Platform.Tests;

public sealed class SecurityCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Every_rule_distinguishes_action_pass_missing_and_stale()
    {
        var date = Now.AddDays(31);
        var count = new Counts(1, 1, 0);
        var pass = new Snapshot(Now, date, date, date, new(true, "starttls"), new(Now.AddHours(-48), "verified"),
            false, count, count, count, new(1, 0, 0, 0));
        var affected = count with { Affected = 1 };
        var action = new Snapshot(Now, Now, Now.AddDays(30), Now.AddDays(-1), new(true, "none"), new(Now, "failed"),
            true, affected, affected, affected, new(1, 1, 1, 0));
        void Check(Snapshot data, string result)
        {
            var rows = Evaluate(data, Now);
            Assert.Equal(11, rows.Select(x => x.Id).Distinct().Count());
            Assert.All(rows, row =>
            {
                Assert.Equal(result, row.Result);
                Assert.Equal(data.ReadAt, row.ReadAt);
                Assert.All(new[] { row.Evidence, row.Scope, row.NextStep, row.Destination }, Assert.NotEmpty);
            });
        }
        Check(pass, "Passed");
        Check(action, "Action needed");
        Check(new(Now), "Not known");
        Check(pass with { ReadAt = Now.AddMinutes(-6) }, "Not known");
        Check(pass with { ReadAt = Now.AddMinutes(1) }, "Not known");
    }

    [Fact]
    public void Incomplete_dates_and_old_runs_do_not_pass()
    {
        var data = new Snapshot(Now, Staff: Now.AddDays(60), Paused: true, Backup: new(Now.AddHours(-49), "verified"),
            MailSettings: new(true, "unexpected"), Approved: new(1, 1, 0, 1), Requests: new(1, 1, 0, 1),
            Credentials: new(1, 0, 0, 1));
        var rows = Evaluate(data, Now);
        Assert.Equal("recovery", rows.First().Id);
        Assert.Equal("Action needed", rows.First().Result);
        Assert.All(rows.Skip(1).Take(8), row => Assert.Equal("Not known", row.Result));
        Assert.All(rows.TakeLast(2), row => Assert.Equal("Passed", row.Result));

        SecurityCheck Backup(string? state, int hours, bool? scheduled) => Evaluate(new(Now,
            Backup: state == null ? null : new(Now.AddHours(-hours), state), BackupsScheduled: scheduled), Now).Single(r => r.Id == "backup");
        Assert.Equal("Action needed", Backup("failed", 500, true).Result);
        Assert.Equal("Action needed", Backup("interrupted", 500, null).Result);
        Assert.Equal("Action needed", Backup("verified", 49, true).Result);
        Assert.Equal("Passed", Backup("verified", 47, true).Result);
        Assert.Equal("Not known", Backup("saved", 1, true).Result);
        Assert.Equal("Not known", Backup(null, 0, true).Result);
        foreach (var state in new[] { "verified", null })
        {
            var off = Backup(state, 1, false);
            Assert.Equal(("Action needed", "Turn on scheduled backups."), (off.Result, off.NextStep));
            Assert.StartsWith("Scheduled backups are off. ", off.Evidence);
        }

        // A known finding stays visible when another date is missing.
        var found = Evaluate(data with { Requests = new(1, 2, 1, 1), Credentials = new(2, 1, 0, 1), CustomerAppUnused = true }, Now)
            .ToDictionary(r => r.Id);
        Assert.Equal("Action needed", found["requests"].Result);
        Assert.Equal("Action needed", found["idle"].Result);
        Assert.Equal(("Passed", "Customer sign-in is not set up."), (found["customer"].Result, found["customer"].Evidence));
    }
}

public sealed class SecurityCheckRouteTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Route = "/api/v1/admin/security-checks";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class MailFault : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("Security checks mail")) throw new IOException("/private/provider-sensitive");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Admin_only_aggregate_results_survive_a_failed_source()
    {
        using var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c => c.PortalSignInEnabled = true);
        foreach (var other in new[] { customer.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
            Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(Route, Token)).StatusCode);

        using var anonymous = host.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route, Token)).StatusCode);
        // This test adds its own people below.
        await host.UseDatabaseAsync(db => db.CustomerIdentities.ExecuteDeleteAsync(Token));
        var empty = await Read(admin);
        foreach (var key in new[] { "mail", "hooks", "requests", "signins", "idle", "unlimited" })
            Assert.True(empty[key] == "Passed", key + " returned " + empty[key]);
        var suspended = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var now = DateTimeOffset.UtcNow;
        await host.UseDatabaseAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.CustomerId == customer.Customer.Id, Token);
            foreach (var approved in new[] { true, false })
                db.CustomerIdentities.Add(new CustomerIdentity
                {
                    CustomerId = customer.Customer.Id, TenantId = Guid.Parse(customer.Customer.TenantId), ObjectId = Guid.NewGuid(),
                    Email = "person-sensitive@example.invalid", Status = approved ? IdentityState.Approved : IdentityState.Pending,
                    UserId = approved ? user.Id : null, Role = approved ? "Customer.Viewer" : null,
                    LastSignInAt = now.AddDays(-91), RequestedAt = now.AddDays(-91), CreatedAt = now.AddDays(-91), UpdatedAt = now
                });
            db.Webhooks.Add(new Webhook { CustomerId = suspended.Customer.Id, Enabled = true, Areas = ["devices"],
                Host = "host-sensitive", UrlEncrypted = "url-sensitive", SecretEncrypted = "secret-sensitive", CreatedAt = now, UpdatedAt = now });
            db.CertificateCredentials.Add(new CertificateCredential { Id = Guid.NewGuid(), Name = "token-sensitive",
                TokenHash = new byte[32], CanRead = true, CreatedAt = now.AddDays(-91), ExpiresAt = DateTimeOffset.MaxValue });
            var mail = await db.NotificationSettings.SingleAsync(Token);
            mail.CustomerEnabled = true;
            mail.Security = "none";
            mail.PasswordEncrypted = "password-sensitive";
            return await db.SaveChangesAsync(Token);
        });

        async Task<Dictionary<string, string>> Read(HttpClient client)
        {
            using var response = await client.GetAsync(Route, Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadAsStringAsync(Token);
            Assert.DoesNotContain("sensitive", json);
            Assert.DoesNotContain(customer.Customer.TenantId, json);
            Assert.DoesNotContain(host.AccessDirectory, json);
            Assert.DoesNotContain("tokenHash", json);
            var rows = JsonSerializer.Deserialize<SecurityCheck[]>(json, JsonSerializerOptions.Web)!;
            Assert.Equal(11, rows.Length);
            return rows.ToDictionary(r => r.Id, r => r.Result);
        }
        // Somebody moved from a guest to their own account counts. Somebody who went back to the guest does not.
        await Guest(IdentityState.Approved, blocked: true);
        Assert.Equal(("Action needed", "Action needed"), await People());
        await host.UseDatabaseAsync(db => db.CustomerIdentities.Where(i => i.UserId == null).ExecuteDeleteAsync(Token));
        await Guest(IdentityState.Pending, blocked: true);
        Assert.Equal(("Action needed", "Passed"), await People());
        await Guest(IdentityState.Pending, blocked: false);
        Assert.Equal(("Passed", "Passed"), await People());
        await Guest(IdentityState.Pending, blocked: true);
        foreach (var (status, enabled) in new[] { ("suspended", true), ("active", false) })
        {
            await Customer(status, enabled);
            Assert.Equal(("Passed", "Passed"), await People());
        }
        await Customer("active", true);
        await Guest(IdentityState.Approved, blocked: true);

        Task<int> Guest(IdentityState state, bool blocked) => host.UseDatabaseAsync(async db =>
        {
            var i = await db.CustomerIdentities.SingleAsync(i => i.UserId != null && i.CustomerId == customer.Customer.Id, Token);
            (i.GuestKey, i.GuestHomeTenant, i.GuestBlocked) = (i.ObjectId.ToString(), i.TenantId.ToString(), blocked);
            (i.Status, i.Role) = (state, state == IdentityState.Approved ? "Customer.Viewer" : null);
            return await db.SaveChangesAsync(Token);
        });
        Task<int> Customer(string status, bool enabled) => host.UseDatabaseAsync(db => db.Customers
            .Where(c => c.Id == customer.Customer.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, status)
                .SetProperty(c => c.PortalSignInEnabled, enabled), Token));
        async Task<(string, string)> People()
        {
            var rows = await Read(admin);
            return (rows["requests"], rows["signins"]);
        }

        var normal = await Read(admin);
        foreach (var key in new[] { "mail", "hooks", "signins", "idle", "unlimited" })
            Assert.True(normal[key] == "Action needed", key + " returned " + normal[key]);
        using var factory = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<PlatformDbContext>(options => options.AddInterceptors(new MailFault()))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var partial = await Read(client);
        Assert.Equal("Not known", partial["mail"]);
        Assert.Equal("Action needed", partial["signins"]);
        Assert.Equal("Action needed", partial["hooks"]);
    }

    [Fact]
    public async Task Secret_and_backup_files_are_read_without_guessing()
    {
        using var admin = await host.AddPartnerAsync();
        using var fixture = new RotationFixture();
        using var factory = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(fixture.Store).AddSingleton(new GeneralSettingsExchange(host.AccessDirectory))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        async Task<SecurityCheck> Read(string id) => (await client.GetFromJsonAsync<SecurityCheck[]>(Route, Token))!.Single(r => r.Id == id);

        Assert.Equal("Not known", (await Read("staff")).Result);
        Assert.Equal("Passed", (await Read("customer")).Result);
        var app = Guid.NewGuid();
        await fixture.Service.ReplaceAsync(ClientSecretKeys.AzureAd, "synthetic-staff", DateTimeOffset.UtcNow.AddDays(29),
            fixture.Revision(), null, "console", null, Token);
        await fixture.Service.ReplaceAsync(ClientSecretKeys.Customer, "synthetic-customer", DateTimeOffset.UtcNow.AddDays(60),
            fixture.Revision(true), null, "console", null, Token, app);
        Assert.Equal("Action needed", (await Read("staff")).Result);
        Assert.Equal("Passed", (await Read("customer")).Result);

        // After an app replacement the active app counts, not the original one.
        await AppReplacementTests.SwitchCustomerAsync(host, fixture, Guid.NewGuid());
        Assert.Equal("Action needed", (await Read("customer")).Result);
        var active = Path.Combine(fixture.Root, EncryptedClientSecretStore.AppFile);
        var original = Path.Combine(fixture.Root, EncryptedClientSecretStore.CustomerFile);
        var saved = File.ReadAllBytes(original);
        File.WriteAllText(original, "damaged");
        Assert.Equal("Action needed", (await Read("customer")).Result);
        File.WriteAllBytes(original, saved);
        File.WriteAllText(active, "damaged");
        Assert.Equal("Not known", (await Read("customer")).Result);
        Assert.Equal("Not known", (await Read("integration")).Result);
        Assert.Equal("Action needed", (await Read("staff")).Result);
        File.Delete(active);
        Assert.Equal("Passed", (await Read("customer")).Result);

        // A change that was not completed is reported and left as it is.
        fixture.Audit.FailPhase = "success";
        await Assert.ThrowsAsync<ClientSecretException>(() => fixture.Service.ReplaceAsync(ClientSecretKeys.Customer,
            "synthetic-next", DateTimeOffset.UtcNow.AddDays(90), fixture.Revision(true), null, "console", null, Token, app));
        Assert.Equal("Not known", (await Read("customer")).Result);
        Assert.NotNull(fixture.Store.ReadPending(true));
        fixture.Audit.FailPhase = null;
        await fixture.Service.GetMetadataAsync(Token);
        Assert.Equal("Passed", (await Read("customer")).Result);
        File.WriteAllText(Path.Combine(fixture.Root, EncryptedClientSecretStore.CustomerFile), "damaged");
        Assert.Equal("Not known", (await Read("customer")).Result);
        Assert.Equal("Action needed", (await Read("staff")).Result);

        var now = DateTimeOffset.UtcNow;
        var path = Path.Combine(host.AccessDirectory, "backup-result.json");
        object Run(string state, int hours) => new { requestId = Guid.NewGuid(), state, at = now.AddHours(-hours) };
        void Save(bool enabled, object? last, params object[] scheduled) => File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            revision = Guid.NewGuid(), values = new { enabled, time = "03:00", keep = 5 }, lastResult = (object?)null,
            lastRun = last, scheduled, freeBytes = 100, lowSpace = false, backups = Array.Empty<object>(), total = 0
        }));
        try
        {
            Save(true, Run("busy", 1), Run("verified", 5));
            Assert.Equal("Passed", (await Read("backup")).Result);
            Save(true, Run("failed", 1), Run("verified", 5));
            Assert.Equal("Action needed", (await Read("backup")).Result);
            Save(true, Run("busy", 1));
            Assert.Equal("Action needed", (await Read("backup")).Result);
            Save(false, Run("verified", 1));
            Assert.Equal("Turn on scheduled backups.", (await Read("backup")).NextStep);
            File.WriteAllText(path, "damaged");
            Assert.Equal("Not known", (await Read("backup")).Result);
        }
        finally { File.Delete(path); }
    }
}

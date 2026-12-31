using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class ConnectionStatusTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Route = "/api/v1/admin/connection-status";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class MailFault : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("Connection status mail")) throw new IOException("Mail settings unavailable.");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public void Worker_health_requires_an_observed_heartbeat_within_the_server_timeout()
    {
        var now = DateTimeOffset.UtcNow;
        var edge = now - new Hangfire.BackgroundJobServerOptions().ServerTimeout;
        Assert.Equal("Not verified", ConnectionStatus.Heartbeat(null, now).State);
        Assert.Equal("Not verified", ConnectionStatus.Heartbeat(now.AddMinutes(1), now).State);
        Assert.Equal("Working", ConnectionStatus.Heartbeat(edge, now).State);
        Assert.Equal("Needs attention", ConnectionStatus.Heartbeat(edge.AddSeconds(-1), now).State);
    }

    [Fact]
    public async Task Only_exact_administrators_can_read_saved_results()
    {
        var customer = await host.AddCustomerAsync(configure: c => c.Status = "suspended");
        var other = await host.AddCustomerAsync(configure: c => c.AllowedModules = []);
        foreach (var client in new[] { customer.Client, other.Client, await host.AddPartnerAsync("Partner.DeviceOperator"),
            await host.AddPartnerAsync("partner.admin"), host.Factory.CreateClient() })
        {
            using var response = await client.GetAsync(Route, Token);
            Assert.Equal(client.DefaultRequestHeaders.Authorization == null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden,
                response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.DoesNotContain("Partner Center devices", await response.Content.ReadAsStringAsync(Token));
        }
    }

    [Fact]
    public async Task Read_is_bounded_private_and_independent_of_other_sources()
    {
        using var admin = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync(configure: c => c.Name = "Example North")).Customer;
        var now = DateTimeOffset.UtcNow;
        using var factory = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new GeneralSettingsExchange(host.AccessDirectory))
                .AddSingleton(new NotificationMail(NotificationTests.NewStore(), "https://console.example.test", false))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;

        async Task<Dictionary<string, ConnectionStatus.Reading>> Read(HttpClient caller)
        {
            using var response = await caller.GetAsync(Route, Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadAsStringAsync(Token);
            foreach (var hidden in new[] { "sensitive", "provider_error_raw", customer.Id.ToString(), customer.TenantId,
                "EUR", "USD", "12345.67", "98765.43" }) Assert.DoesNotContain(hidden, json);
            using var document = JsonDocument.Parse(json);
            var rows = document.RootElement.GetProperty("rows").Deserialize<ConnectionStatus.Row[]>(JsonSerializerOptions.Web)!;
            Assert.Equal(14, rows.Length);
            Assert.All(rows, r => Assert.False(string.IsNullOrWhiteSpace(r.Status.NextStep)));
            Assert.Equal(rows.Count(r => r.Status.State == "Needs attention"), rows.TakeWhile(r => r.Status.State == "Needs attention").Count());
            Assert.Empty(host.PartnerCenter.Calls);
            return rows.ToDictionary(r => r.Name, r => r.Status);
        }

        var empty = await Read(client);
        Assert.DoesNotContain(empty.Values, r => r.State == "Working" || r.Reason.Contains("could not be read"));
        Assert.Equal("Not verified", empty["Partner Center devices"].State);
        Assert.Null(empty["Partner Center licenses"].LastSuccessAt);
        Assert.Equal("Off", empty["Background jobs"].State);
        Assert.Equal("Off", empty["Accounting"].State);
        Assert.Equal("Off", empty["Request mail (SMTP)"].State);

        await host.UseDatabaseAsync(async db =>
        {
            var c = await db.Customers.SingleAsync(c => c.Id == customer.Id, Token);
            c.LicensesLastSyncStatus = "success";
            c.LicensesLastSyncSuccessAt = now.AddHours(-7);
            c.LicensesLastSyncError = "sensitive-provider-error";
            db.AuditEvents.Add(new AuditEvent { CustomerId = c.Id, Action = "autopilot.partner_center_sync.completed",
                Result = "success", CreatedAt = now.AddHours(-2), Detail = """{"provider_error_raw":"sensitive"}""" });
            db.AuditEvents.Add(new AuditEvent { Action = "client_secret.success", TargetType = "client_secret",
                Result = "success", CreatedAt = now, Detail = JsonSerializer.Serialize(new
                { credential = ClientSecretKeys.PartnerCenter, expiresAt = now.AddDays(25), reason = "sensitive" }) });
            var batch = new AutopilotBatch { Id = Guid.NewGuid(), CustomerId = c.Id, CreatedAt = now, UpdatedAt = now };
            db.AutopilotBatches.Add(batch);
            db.AutopilotDevices.Add(new AutopilotDevice { BatchId = batch.Id, ProviderErrorRaw = "sensitive-provider-raw",
                UserErrorReason = "sensitive-reason", ImportStatus = "failed", CreatedAt = now, UpdatedAt = now });
            var usage = await db.Set<AzureCostSync>().SingleAsync(Token);
            usage.Enabled = true;
            usage.LastSuccessAt = now.AddHours(-49);
            usage.UserErrorReason = "sensitive-usage";
            var invoices = await db.Set<PartnerInvoiceSync>().SingleAsync(Token);
            invoices.Enabled = true;
            invoices.PollAt = now.AddHours(1);
            invoices.Currency = "EUR";
            invoices.ExpectedTotal = 12345.67m;
            invoices.InvoiceNumber = "sensitive-number";
            db.Set<PartnerInvoice>().Add(new PartnerInvoice { InvoiceNumber = "sensitive-other", Currency = "USD",
                InvoiceDate = new(2026, 10, 1), Total = 98765.43m, ImportedAt = now });
            var accounting = await db.Set<AccountingConnection>().SingleAsync(Token);
            accounting.Enabled = true;
            accounting.Address = "https://sensitive@example.invalid";
            var mail = await db.NotificationSettings.SingleAsync(Token);
            mail.Enabled = true;
            mail.Recipients = ["sensitive@example.invalid"];
            mail.From = mail.Recipients[0];
            mail.Host = "sensitive.invalid";
            mail.Username = "sensitive";
            mail.PasswordEncrypted = "sensitive-password";
            var recipient = NotificationDelivery.CreateBatch(mail.Recipients, Guid.NewGuid(), now.AddMinutes(-30)).Single();
            recipient.Status = "sent";
            db.NotificationOutbox.Add(recipient);
            var latest = NotificationDelivery.CreateBatch(["a@example.invalid", "b@example.invalid"], Guid.NewGuid(), now).ToArray();
            latest[0].Status = "sent";
            latest[1].Status = "failed";
            latest[1].Attempts = 1;
            latest[1].UserErrorReason = "sensitive-mail";
            db.NotificationOutbox.AddRange(latest);
            // A paused license reminder waits for license data, not for the mail server.
            var paused = NotificationDelivery.CreateBatch(mail.Recipients, Guid.NewGuid(), now.AddMinutes(1), kind: LicenseNoticeJob.Kind).Single();
            paused.Status = "typed_waiting";
            paused.DueAt = null;
            db.NotificationOutbox.Add(paused);
            db.FlytimpLinks.Add(new FlytimpLink { CustomerId = c.Id, SummaryAt = now.AddDays(-2),
                Summary = """{"payload":"sensitive"}""", BaseUrl = "https://sensitive.invalid", CredentialEncrypted = "sensitive" });
            db.Webhooks.Add(new Webhook { Enabled = true, CustomerId = c.Id, Areas = ["devices"], UrlEncrypted = "sensitive",
                SecretEncrypted = "sensitive", ExpiresAt = now.AddDays(-1), CreatedAt = now.AddDays(-2), UpdatedAt = now });
            db.CertificateDeployments.Add(new CertificateDeployment { State = "restored", Fingerprint = "sensitive",
                PreviousFingerprint = "sensitive", ExpectedFingerprint = "sensitive", UpdatedAt = now, CreatedAt = now });
            return await db.SaveChangesAsync(Token);
        });
        var backup = Path.Combine(host.AccessDirectory, "backup-result.json");
        void SaveBackup(int hours) => File.WriteAllText(backup, JsonSerializer.Serialize(new
        {
            revision = Guid.NewGuid(), values = new { enabled = true, time = "03:00", keep = 5 }, lastResult = (object?)null,
            lastRun = (object?)null, scheduled = new[] { new { requestId = Guid.NewGuid(), state = "verified", at = now.AddHours(-hours) } },
            freeBytes = 100, lowSpace = false, backups = Array.Empty<object>(), total = 0
        }));
        SaveBackup(49);
        var before = await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(Token));
        host.Logs.Clear();
        var saved = await Read(client);
        Assert.DoesNotContain(saved.Values, r => r.Reason.Contains("could not be read"));
        Assert.Equal("Working", saved["Partner Center devices"].State);
        Assert.Equal("Needs attention", saved["Backups"].State);
        Assert.NotNull(saved["Backups"].LastSuccessAt);
        Assert.Equal("Waiting", saved["Microsoft invoices"].State);
        Assert.Equal("Not verified", saved["Accounting"].State);
        foreach (var name in new[] { "Partner Center licenses", "Azure usage", "Webhooks", "Request mail (SMTP)" })
            Assert.Equal("Needs attention", saved[name].State);
        Assert.Equal("Not verified", saved["Console certificate"].State);
        Assert.Equal("Not verified", saved["FLYTIMP"].State);
        Assert.Contains("No report read in the last day", saved["FLYTIMP"].Reason);
        Assert.Null(saved["Partner Center secret expiry"].ExpiresAt); // Audit history is not the active credential.
        Assert.Contains("background jobs", saved["Partner Center licenses"].NextStep);
        Assert.Equal("Example North", Assert.Single(saved["Partner Center licenses"].Affected!).Name);
        Assert.True(saved["Request mail (SMTP)"].LastSuccessAt < now.AddMinutes(-29));
        Assert.DoesNotContain(host.Logs, line => line.Contains("sensitive"));
        Assert.Equal(before, await host.UseDatabaseAsync(db => db.AuditEvents.CountAsync(Token)));

        await host.UseDatabaseAsync(async db =>
        {
            for (var i = 0; i < 10; i++)
                db.Customers.Add(new Customer { Id = Guid.NewGuid(), TenantId = Guid.NewGuid().ToString(),
                    Name = $"Example {i}", AllowedModules = ["licenses"], LicensesLastSyncStatus = "failed",
                    LicensesLastSyncAttemptAt = now.AddHours(-1), PartnerCenterId = Guid.NewGuid().ToString() });
            db.AuditEvents.Add(new AuditEvent { CustomerId = customer.Id, Action = "autopilot.partner_center_sync.failed",
                Result = "failure", CreatedAt = now.AddMinutes(-1) });
            return await db.SaveChangesAsync(Token);
        });
        SaveBackup(2);
        using var broken = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<PlatformDbContext>(options => options.AddInterceptors(new MailFault()))));
        using var partialClient = broken.CreateClient();
        partialClient.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var partial = await Read(partialClient);
        Assert.Equal("Not verified", partial["Request mail (SMTP)"].State);
        Assert.Contains("could not be read", partial["Request mail (SMTP)"].Reason);
        Assert.Equal("Could not read connection status for Request mail (SMTP) (IOException)",
            Assert.Single(host.Logs, line => line.StartsWith("Could not read connection status for Request mail")).Trim());
        Assert.Equal("Waiting", partial["Partner Center devices"].State);
        Assert.Equal(11, partial["Partner Center licenses"].AffectedCount);
        Assert.Equal(8, partial["Partner Center licenses"].Affected!.Length);
        Assert.Equal("Needs attention", partial["Azure usage"].State);
        Assert.Equal("Working", partial["Backups"].State);
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "backup.scheduled", Token)));

        File.WriteAllText(backup, "invalid");
        var unreadable = await Read(client);
        Assert.Equal("Not verified", unreadable["Backups"].State);
        Assert.Contains("could not be read", unreadable["Backups"].Reason);
        Assert.Equal("Needs attention", unreadable["Request mail (SMTP)"].State);
    }
}

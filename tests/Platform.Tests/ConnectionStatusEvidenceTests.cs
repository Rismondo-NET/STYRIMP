using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Platform.API.Routes;
using Platform.API.Services;
using Platform.API.Services.Certificates;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class ConnectionStatusEvidenceTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<ConnectionStatus.Row> Read(HttpClient client, string name)
    {
        var report = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/connection-status", Ct);
        Assert.DoesNotContain("sensitive", report.GetRawText());
        var row = report.GetProperty("rows").Deserialize<ConnectionStatus.Row[]>(JsonSerializerOptions.Web)!.Single(r => r.Name == name);
        Assert.DoesNotContain("saved status could not be read", row.Status.Reason);
        return row;
    }

    private Task<int> Change(Func<PlatformDbContext, Task> edit) => host.UseDatabaseAsync(async db =>
    {
        await edit(db);
        return await db.SaveChangesAsync(Ct);
    });

    [Fact]
    public async Task Active_snapshot_wins_over_history_and_distinguishes_unused_pending_and_unreadable()
    {
        using var fixture = new RotationFixture();
        using var app = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(fixture.Store)));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        const string customer = "Customer sign-in secret expiry", partner = "Partner Center secret expiry";
        Assert.Equal("Off", (await Read(client, customer)).Status.State);
        Assert.Equal("Not verified", (await Read(client, partner)).Status.State);
        await fixture.ReplaceAsync(ClientSecretKeys.PartnerCenter, "sensitive-value");
        Assert.Equal("Working", (await Read(client, partner)).Status.State);
        await fixture.Service.ReplaceAsync(ClientSecretKeys.Customer, "sensitive-current", DateTimeOffset.UtcNow.AddDays(10),
            fixture.Revision(true), null, "console", null, Ct, Guid.NewGuid());
        Assert.Equal("Needs attention", (await Read(client, customer)).Status.State);
        fixture.Audit.FailPhase = "success";
        await Assert.ThrowsAsync<ClientSecretException>(() => fixture.ReplaceAsync(ClientSecretKeys.PartnerCenter, "sensitive-next"));
        Assert.Equal("Waiting", (await Read(client, partner)).Status.State);
        Assert.NotNull(fixture.Store.ReadPending(false));
        File.WriteAllText(Path.Combine(fixture.Root, EncryptedClientSecretStore.CustomerFile), "damaged");
        var unreadable = (await Read(client, customer)).Status;
        Assert.Equal("Needs attention", unreadable.State);
        Assert.Null(unreadable.ExpiresAt);
    }

    [Fact]
    public async Task An_unfinished_app_change_is_waiting_and_a_damaged_one_is_not()
    {
        using var fixture = new RotationFixture();
        using var app = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(fixture.Store)));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        const string partner = "Partner Center secret expiry";
        await fixture.ReplaceAsync(ClientSecretKeys.PartnerCenter, "sensitive-value");
        fixture.Configuration["PartnerCenter:ClientId"] = Guid.NewGuid().ToString();
        var service = new ClientSecretRotationService(fixture.Store, fixture.Validator, fixture.Audit, new MspChecks());
        var revision = (await service.GetMetadataAsync(Ct)).Credentials
            .Single(c => c.Key == ClientSecretKeys.PartnerCenter).Revision!.Value;
        fixture.Audit.FailPhase = "success";
        await Assert.ThrowsAsync<ClientSecretException>(() => service.ChangeAppAsync(ClientSecretKeys.PartnerCenter,
            "prepare", revision, Guid.NewGuid(), Ct, Guid.NewGuid(), "sensitive-next", DateTimeOffset.UtcNow.AddDays(90)));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "app-replacements.pending.json")));
        Assert.Equal("Waiting", (await Read(client, partner)).Status.State);
        File.WriteAllText(Path.Combine(fixture.Root, "app-replacements.pending.json"), "damaged");
        Assert.Equal("Needs attention", (await Read(client, partner)).Status.State);
    }

    private sealed class Listener(string path) : CertificateExchange(path, null)
    {
        internal ServedCertificate? Answer;
        internal override Task<ServedCertificate> ServedAsync(CertificateHost host, CancellationToken token) =>
            Task.FromResult(Answer ?? throw new CertificateRefusal(503, "UNAVAILABLE", "sensitive listener text"));
    }

    [Fact]
    public async Task Local_listener_checks_validity_name_fingerprint_and_automatic_renewal()
    {
        var root = Directory.CreateDirectory(Path.Combine(host.AccessDirectory, "fake-listener")).FullName;
        var listener = new Listener(root);
        using var app = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<CertificateExchange>(listener)));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        var now = DateTimeOffset.UtcNow;
        var material = CertificateTests.Material();
        var (chain, _) = CertificateMaterial.Open(material, CertificateTests.Host);
        var valid = new ServedCertificate(material.Fingerprint, now.AddDays(-1), now.AddDays(40), [], chain, "sensitive");
        async Task<string> Status(ServedCertificate? answer, CertificateHost hostSettings)
        {
            listener.Answer = answer;
            File.WriteAllText(Path.Combine(root, "certificate-host.json"), JsonSerializer.Serialize(hostSettings));
            return (await Read(client, "Console certificate")).Status.State;
        }
        var installed = CertificateTests.Host with { SavedFingerprint = valid.Fingerprint };
        Assert.Equal("Working", await Status(valid, installed));
        Assert.Equal("Needs attention", await Status(valid with { NotAfter = now.AddDays(30) }, installed));
        Assert.Equal("Needs attention", await Status(valid with { NotAfter = now.AddSeconds(-1) }, installed));
        Assert.Equal("Needs attention", await Status(valid with { NotBefore = now.AddHours(1) }, installed));
        Assert.Equal("Needs attention", await Status(valid, installed with { Hostname = "wrong.example.test" }));
        Assert.Equal("Needs attention", await Status(valid with { Fingerprint = "sensitive" }, installed));
        Assert.Equal("Working", await Status(valid with { NotAfter = now.AddHours(8) }, CertificateTests.Host));
        Assert.Equal("Not verified", await Status(null, installed));
        Assert.Contains(host.Logs, line => line.Trim() == "Could not read connection status for Console certificate (CertificateRefusal)");
        Assert.DoesNotContain(host.Logs, line => line.Contains("sensitive listener text"));
        Assert.Equal("Off", (await Read(client, "Background jobs")).Status.State);
    }

    [Fact]
    public async Task Heartbeat_uses_the_installed_Hangfire_storage_query()
    {
        using var app = host.Factory.WithWebHostBuilder(_ => { });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        await EnableJobs(app.Services);
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync("""
            INSERT INTO hangfire.server (id, data, lastheartbeat) VALUES ('sensitive', jsonb_build_object(), now() - interval '1 minute')
            """, Ct));
        Assert.Equal("Working", (await Read(client, "Background jobs")).Status.State);
    }

    // Hangfire keeps one log provider per process. Load the installer before any test host can set it and be disposed.
    [ModuleInitializer]
    internal static void LoadInstaller() => RuntimeHelpers.RunClassConstructor(typeof(PostgreSqlObjectsInstaller).TypeHandle);

    private async Task EnableJobs(IServiceProvider services)
    {
        // Install the packaged tables in the disposable test database only. Never start a worker.
        await host.UseDatabaseAsync(async db =>
        {
            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(Ct);
            PostgreSqlObjectsInstaller.Install(connection, new PostgreSqlStorageOptions().SchemaName);
            return true;
        });
        services.GetRequiredService<IConfiguration>()["Hangfire:ServerEnabled"] = "true";
    }

    [Fact]
    public async Task Flytimp_distinguishes_transient_errors_from_credential_and_scope_refusals()
    {
        using var client = await host.AddPartnerAsync();
        var customer = (await host.AddCustomerAsync(configure: c => c.AllowedModules = [])).Customer;
        var now = DateTimeOffset.UtcNow;
        await Change(async db =>
        {
            await db.FlytimpLinks.AddAsync(new FlytimpLink { CustomerId = customer.Id, Summary = "{}", SummaryAt = now }, Ct);
        });
        async Task<string> Status(string? error, int age, bool expired = false)
        {
            await Change(async db =>
            {
                var link = await db.FlytimpLinks.SingleAsync(Ct);
                link.SummaryAt = now.AddHours(-age);
                link.UserErrorReason = error;
                link.CredentialExpiresAt = expired ? SubscriptionDates.LocalDate(now).AddDays(-1) : null;
            });
            return (await Read(client, "FLYTIMP")).Status.State;
        }
        Assert.Equal("Working", await Status(null, 1));
        Assert.Equal("Not verified", await Status("sensitive-temporary", 1));
        Assert.Equal("Not verified", await Status(null, 25));
        Assert.Equal("Needs attention", await Status(null, 25, true));
        foreach (var error in new[] { FlytimpHealth.Rejected, FlytimpHealth.Encryption, FlytimpHealth.Mismatch })
            Assert.Equal("Needs attention", await Status(error, 25));
    }
    [Fact]
    public async Task Webhooks_distinguish_manual_and_receiver_shutdown_and_only_use_current_tests()
    {
        using var app = host.Factory.WithWebHostBuilder(_ => { });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        await EnableJobs(app.Services);
        var suspended = (await host.AddCustomerAsync(configure: c => c.Status = "suspended")).Customer;
        var now = DateTimeOffset.UtcNow;
        Webhook Hook(bool enabled, int revision = 1) => new()
        {
            Areas = ["devices"], Enabled = enabled, Revision = revision, CreatedAt = now.AddDays(-1), UpdatedAt = now.AddHours(-2)
        };
        var gone = Hook(false);
        var manual = Hook(false, 2);
        var ignored = Hook(true);
        ignored.CustomerId = suspended.Id;
        var active = Hook(true);
        AuditEvent Test(DateTimeOffset at, string? detail) => new()
        {
            Action = "webhook.test", TargetType = "webhook", TargetId = active.Id, CreatedAt = at, Detail = detail, Result = "success"
        };
        await Change(db =>
        {
            db.Webhooks.AddRange(gone, manual, ignored, active);
            foreach (var hook in new[] { gone, manual })
            {
                var audit = new AuditEvent { Id = Guid.NewGuid(), Action = "device.changed", CreatedAt = now.AddHours(-4) };
                db.AuditEvents.Add(audit);
                db.WebhookDeliveries.Add(new WebhookDelivery { WebhookId = hook.Id, AuditEventId = audit.Id,
                    CreatedAt = audit.CreatedAt, FailedAt = now.AddHours(-3), LastError = "sensitive", Revision = 1 });
            }
            db.AuditEvents.AddRange(Test(now.AddHours(-3), null), Test(now.AddHours(-1), """{"revision":2}"""));
            return Task.CompletedTask;
        });
        async Task<ConnectionStatus.Reading> Status() => (await Read(client, "Webhooks")).Status;
        var status = await Status();
        Assert.Equal(2, status.Total);
        Assert.Equal("Needs attention", status.State);
        Assert.Contains("disabled", status.Affected![0].Reason);
        Assert.Null(status.LastSuccessAt);
        await Change(async db => (await db.Webhooks.SingleAsync(h => h.Id == gone.Id, Ct)).Revision++);
        Assert.Equal("Not verified", (await Status()).State);
        await Change(db => db.AuditEvents.AddAsync(Test(now.AddMinutes(-5), """{"turnedOff":false}"""), Ct).AsTask());
        Assert.Equal("Working", (await Status()).State);
        await Change(async db => (await db.Webhooks.SingleAsync(h => h.Id == active.Id, Ct)).UpdatedAt = now);
        Assert.Equal("Not verified", (await Status()).State);
        await Change(db => db.AuditEvents.AddAsync(Test(now.AddMinutes(-3), """{"revision":1}"""), Ct).AsTask());
        Assert.Equal("Working", (await Status()).State);
        var failure = Test(now.AddMinutes(-2), """{"turnedOff":false,"revision":1}""");
        failure.Result = "failure";
        await Change(db => db.AuditEvents.AddAsync(failure, Ct).AsTask());
        Assert.Contains("latest test failed", (await Status()).Affected![0].Reason);
        await Change(db => db.AuditEvents.AddAsync(Test(now.AddMinutes(-1), """{"turnedOff":false,"revision":1}"""), Ct).AsTask());
        Assert.Equal("Working", (await Status()).State);
        await Change(async db =>
        {
            (await db.Webhooks.SingleAsync(h => h.Id == active.Id, Ct)).Enabled = false;
            var refused = Test(now, """{"turnedOff":true}""");
            refused.Result = "failure";
            db.AuditEvents.Add(refused);
        });
        Assert.Equal("Needs attention", (await Status()).State);
    }

    [Fact]
    public async Task Accounting_uses_recent_downloads_or_checks_since_the_last_change_newest_first()
    {
        using var client = await host.AddPartnerAsync();
        var now = DateTimeOffset.UtcNow;
        async Task<string> Status() => (await Read(client, "Accounting")).Status.State;
        Task Record(int days, string action, string result) => Change(db => db.AuditEvents.AddAsync(
            new AuditEvent { Action = action, CreatedAt = now.AddDays(-days), Result = result }, Ct).AsTask());
        await Change(async db => (await db.Set<AccountingConnection>().SingleAsync(Ct)).Enabled = true);
        await Record(31, "accounting.download", "success");
        Assert.Equal("Not verified", await Status());
        await Record(6, "accounting.download", "success");
        Assert.Equal("Working", await Status());
        await Record(5, "accounting.check", "failure");
        Assert.Equal("Needs attention", await Status());
        await Record(4, "accounting.download", "failure");
        Assert.Equal("Needs attention", await Status());
        await Record(3, "accounting.download", "success");
        Assert.Equal("Working", await Status());
        await Change(async db => (await db.Set<AccountingConnection>().SingleAsync(Ct)).UpdatedAt = now.AddDays(-2));
        Assert.Equal("Not verified", await Status());
        await Record(1, "accounting.check", "success");
        Assert.Equal("Working", await Status());
    }

    [Fact]
    public async Task Mail_includes_customer_decisions_and_distinguishes_policy_branding_and_delivery_changes()
    {
        const string name = "Request mail (SMTP)", url = "https://console.example.test";
        using var app = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton(new NotificationMail(NotificationTests.NewStore(), url, true))));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        await EnableJobs(app.Services);
        var customer = (await host.AddCustomerAsync(configure: c => c.AllowedModules = [])).Customer;
        var now = DateTimeOffset.UtcNow;
        async Task<ConnectionStatus.Reading> Status() => (await Read(client, name)).Status;
        Task Configure(Action<NotificationSettings> edit) => Change(async db => edit(await db.NotificationSettings.SingleAsync(Ct)));
        Task Deliver(int hours, string result, int attempts) => Change(db =>
        {
            var at = now.AddHours(-hours);
            var request = new LicenseCommerceAction { Id = Guid.NewGuid(), CustomerId = customer.Id, CreatedAt = at, UpdatedAt = at };
            db.LicenseCommerceActions.Add(request);
            db.NotificationOutbox.Add(new NotificationDelivery { BatchId = Guid.NewGuid(), RequestId = request.Id,
                Decision = "approved", Status = result, Attempts = attempts, CreatedAt = at, UpdatedAt = at, Recipient = "sensitive@example.test" });
            return Task.CompletedTask;
        });
        Task Edit(string field) => Change(db => db.AuditEvents.AddAsync(new AuditEvent { Action = "notifications.changed",
            Result = "success", CreatedAt = now.AddHours(-2), Detail = JsonSerializer.Serialize(new { fields = new[] { field } }) }, Ct).AsTask());

        await Configure(s => s.CustomerEnabled = true);
        Assert.Contains("server", (await Status()).Reason);
        await Configure(s => s.Host = "smtp.example.test");
        Assert.Contains("sender", (await Status()).NextStep);
        await Configure(s => { s.From = "mail@example.test"; s.Username = "sensitive"; });
        Assert.Contains("login", (await Status()).Reason);
        await Configure(s => s.PasswordEncrypted = "sensitive-not-decrypted");
        foreach (var mail in new[] { new NotificationMail(new SmtpPasswordStore(null), url, true),
            new NotificationMail(NotificationTests.NewStore(), null, true) })
        {
            using var invalid = app.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(mail)));
            using var other = invalid.CreateClient();
            other.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            Assert.Contains(mail.PublicUrl == null ? "public console" : "password storage", (await Read(other, name)).Status.Reason);
        }
        Assert.Equal("Not verified", (await Status()).State);
        await Deliver(31 * 24, "sent", 1);
        Assert.Equal("Not verified", (await Status()).State);
        await Deliver(6, "sent", 1);
        await Deliver(5, "failed", 0);
        await Edit("brandName");
        Assert.Equal("Working", (await Status()).State);
        await Deliver(4, "failed", 1);
        Assert.Equal("Needs attention", (await Status()).State);
        await Edit("host");
        Assert.Equal("Not verified", (await Status()).State);
        await Configure(s => { s.CustomerEnabled = false; s.Enabled = true; });
        Assert.Contains("recipients", (await Status()).Reason);
        await Configure(s => s.Recipients = ["staff@example.test"]);
        await Change(db =>
        {
            var test = NotificationDelivery.CreateBatch(["staff@example.test"], Guid.NewGuid(), now).Single();
            test.Status = "sent";
            test.Attempts = 1;
            db.NotificationOutbox.Add(test);
            return Task.CompletedTask;
        });
        Assert.Equal("Working", (await Status()).State);

        // One address the server refuses says nothing bad about the connection. The report never names it.
        Task Batch(int order, params string?[] failures) => Change(db =>
        {
            var at = now.AddMilliseconds(order);
            var rows = NotificationDelivery.CreateBatch([.. failures.Select((_, i) => $"sensitive{i}@example.test")],
                Guid.NewGuid(), at).ToArray();
            for (var i = 0; i < rows.Length; i++)
            {
                rows[i].Status = failures[i] == null ? "sent" : "failed";
                rows[i].UserErrorReason = failures[i];
                rows[i].Attempts = 1;
            }
            db.NotificationOutbox.AddRange(rows);
            return Task.CompletedTask;
        });
        const string refused = NotificationMail.RecipientRefused;
        foreach (var (order, failures) in new[] { (1, new[] { null, refused }), (2, new[] { refused }) })
        {
            await Batch(order, failures);
            var working = await Status();
            Assert.Equal("Working", working.State);
            Assert.Contains("refused a recipient address", working.Reason);
            Assert.NotNull(working.LastSuccessAt);
        }
        await Batch(3, refused, "The mail server was unavailable after three attempts. Check the server settings.");
        var broken = await Status();
        Assert.Equal("Needs attention", broken.State);
        Assert.Equal("The latest delivery failed.", broken.Reason);

        // Since the last settings change nothing was accepted, so a refused address proves no working delivery.
        await Change(db => db.AuditEvents.AddAsync(new AuditEvent { Action = "notifications.changed", Result = "success",
            CreatedAt = now.AddMilliseconds(4), Detail = """{"fields":["host"]}""" }, Ct).AsTask());
        await Batch(5, refused);
        var unconfirmed = await Status();
        Assert.Equal("Needs attention", unconfirmed.State);
        Assert.Contains("no delivery is confirmed", unconfirmed.Reason);
        Assert.Null(unconfirmed.LastSuccessAt);
    }

    [Fact]
    public async Task Overdue_syncs_take_priority_over_pending_work_and_pauses_keep_old_failures_visible()
    {
        using var app = host.Factory.WithWebHostBuilder(_ => { });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        var now = DateTimeOffset.UtcNow;
        var customer = (await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["licenses", "autopilot"];
            c.LicensesLastSyncSuccessAt = now.AddHours(-7);
            c.LicensesLastSyncStatus = "failed";
            c.LicensesLastSyncAttemptAt = now.AddMinutes(-1);
        })).Customer;
        await Change(async db =>
        {
            db.AuditEvents.Add(new AuditEvent { CustomerId = customer.Id, Action = "autopilot.partner_center_sync.completed",
                Result = "success", CreatedAt = now.AddHours(-49) });
            var usage = await db.Set<AzureCostSync>().SingleAsync(Ct);
            usage.Enabled = true;
            usage.LastSuccessAt = now.AddHours(-49);
            usage.Problem = "temporary";
            var current = await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == "current", Ct);
            current.Completed = false;
            current.OperationId = "sensitive";
            current.Problem = "temporary";
            current.StartedAt = now.AddHours(-1);
            current.PollAt = now.AddMinutes(2);
            var invoices = await db.Set<PartnerInvoiceSync>().SingleAsync(Ct);
            invoices.Enabled = true;
            invoices.LastSuccessAt = now.AddHours(-49);
            invoices.RequestedAt = now;
        });
        var subscription = Guid.NewGuid();
        host.PartnerCenter.SubscriptionDetailsById[(customer.PartnerCenterId, subscription)] = () =>
            throw new PartnerCenterApiException("sensitive", null, System.Net.HttpStatusCode.TooManyRequests, "60");
        using var scope = app.Services.CreateScope();
        var refresh = app.Services.GetRequiredService<InventoryRefresh>();
        await Assert.ThrowsAsync<PartnerCenterApiException>(() => refresh.ReadForVerificationAsync(customer.Id,
            scope.ServiceProvider.GetRequiredService<IPartnerCenterAdapter>(), customer.PartnerCenterId, subscription, Ct));
        foreach (var source in new[] { "Partner Center devices", "Partner Center licenses", "Azure usage", "Microsoft invoices" })
        {
            var row = await Read(client, source);
            Assert.Equal("Needs attention", row.Status.State);
            Assert.Contains("pending", row.Status.Reason);
            if (source.StartsWith("Partner Center")) Assert.Equal("general", row.Destination);
        }
        await EnableJobs(app.Services);
        await Change(async db =>
        {
            var c = await db.Customers.SingleAsync(c => c.Id == customer.Id, Ct);
            c.LicensesLastSyncSuccessAt = now.AddHours(-2);
            c.LicensesLastSyncAttemptAt = now.AddHours(-1);
            (await db.Set<AzureCostSync>().SingleAsync(Ct)).LastSuccessAt = now.AddHours(-2);
        });
        Assert.Contains("failed", (await Read(client, "Partner Center licenses")).Status.Reason);
        Assert.Equal("Waiting", (await Read(client, "Azure usage")).Status.State);
        await Change(async db => (await db.Set<AzureCostOperation>().SingleAsync(x => x.Period == "current", Ct)).RetryAt = now.AddHours(1));
        Assert.Equal("Needs attention", (await Read(client, "Azure usage")).Status.State);
        foreach (var problem in new[] { "incomplete", "incomplete:sensitive" })
        {
            await Change(async db => (await db.Set<PartnerInvoiceSync>().SingleAsync(Ct)).Problem = problem);
            var row = await Read(client, "Microsoft invoices");
            Assert.Equal("Needs attention", row.Status.State);
            Assert.Contains("documents", row.Status.Reason);
            Assert.Contains("pending", row.Status.Reason);
        }
    }
}

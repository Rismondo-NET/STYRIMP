using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.API.Services.Certificates;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class NotificationTests
{
    internal static SmtpPasswordStore NewStore() =>
        new(Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
    private static readonly NotificationMail Mail = new(NewStore(), "https://console.example.test", true);

    [Theory]
    [InlineData("orders@example.test", true)]
    [InlineData("first+orders@example.test", true)]
    [InlineData("orders", false)]
    [InlineData("Two <orders@example.test>", false)]
    [InlineData("orders@example.test,other@example.test", false)]
    [InlineData("orders@example.test\r\nBcc: other@example.test", false)]
    [InlineData("a..b@example.test", false)]
    [InlineData("a@b", false)]
    [InlineData("a@-example.test", false)]
    public void Accepts_only_one_plain_address(string value, bool valid) =>
        Assert.Equal(valid, NotificationMail.ValidAddress(value));

    [Fact]
    public void Missing_or_unsafe_configuration_never_builds_an_authenticated_plaintext_client()
    {
        var settings = new NotificationSettings();
        Assert.Contains("host", Mail.SetupMessage(settings));
        settings.Host = "smtp.example.test";
        settings.From = "mail@example.test";
        using var defaults = Mail.CreateClient(settings);
        Assert.True(defaults.EnableSsl);
        Assert.Equal(587, defaults.Port);
        Assert.Null(defaults.Credentials);
        Assert.NotNull(new NotificationMail(NewStore(), null, true).SetupMessage(settings));
        settings.Username = "notifications";
        Assert.Contains("Set a password", Mail.SetupMessage(settings));
        Assert.Throws<InvalidOperationException>(() => Mail.CreateClient(settings));
        var configured = new NotificationMail(NewStore(), "https://console.example.test", true);
        settings.PasswordEncrypted = configured.Passwords.Encrypt(settings, "fixture");
        using var authenticated = configured.CreateClient(settings);
        Assert.True(authenticated.EnableSsl);
        Assert.NotNull(authenticated.Credentials);
        settings.Security = "none";
        Assert.Contains("STARTTLS", configured.SetupMessage(settings));
        Assert.Throws<InvalidOperationException>(() => configured.CreateClient(settings));
        settings.Username = "";
        settings.PasswordEncrypted = null;
        using var relay = configured.CreateClient(settings);
        Assert.Null(relay.Credentials);
        Assert.False(relay.EnableSsl);
        var withoutKey = new NotificationMail(new SmtpPasswordStore(null), "https://console.example.test", true);
        Assert.Null(withoutKey.SetupMessage(settings));
        settings.Security = "starttls";
        settings.Username = "notifications";
        Assert.Equal(NotificationMail.MissingKey, withoutKey.SetupMessage(settings));
    }

    [Fact]
    public async Task Mail_ciphertext_survives_restart_but_is_bound_to_the_row_and_server_and_separate_from_client_secrets()
    {
        using var fixture = new RotationFixture();
        await fixture.ReplaceAsync(ClientSecretKeys.AzureAd, "sign-in-fixture");
        var key = fixture.Configuration["CLIENT_SECRETS_ENCRYPTION_KEY"];
        var store = new SmtpPasswordStore(key);
        var settings = new NotificationSettings { Host = "smtp.example.test", From = "mail@example.test", Username = "staff" };
        settings.PasswordEncrypted = store.Encrypt(settings, "mail-fixture");
        Assert.DoesNotContain("mail-fixture", settings.PasswordEncrypted);
        Assert.Equal("mail-fixture", new SmtpPasswordStore(key).Read(settings));
        Assert.Null(NewStore().Read(settings));
        Assert.Null(new SmtpPasswordStore(null).Read(settings));
        Assert.Null(new SmtpPasswordStore("invalid").Read(settings));
        settings.Id = 2;
        Assert.Null(store.Read(settings));
        settings.Id = 1;
        settings.Host = "other.example.test";
        Assert.Null(store.Read(settings));
        settings.Host = "smtp.example.test";
        settings.PasswordEncrypted = File.ReadAllText(System.IO.Path.Combine(fixture.Root, EncryptedClientSecretStore.FileName));
        Assert.Null(store.Read(settings));
        Assert.Contains("could not be read", new NotificationMail(store, "https://console.example.test", true).SetupMessage(settings));
        Assert.Equal("sign-in-fixture", fixture.Store.GetCurrent(ClientSecretKeys.AzureAd).Value);
    }

    [Fact]
    public async Task Loopback_smtp_receives_one_message_with_a_text_and_a_designed_part_and_no_injected_header()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = new NotificationSettings
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Security = "none", From = "mail@example.test"
        };
        var content = new NotificationContent("License request", "New licenses", "A request waits.",
            [("Customer", "Example <b>&</b> Söhne")], "Review request", new Uri("https://console.example.test/admin/licenses?a=1&b=2"), "Sent by STYRIMP.");
        var received = ReceiveAsync(listener, token);
        var result = await new SmtpNotificationSender(Mail).SendAsync(server, "orders@example.test",
            new NotificationMessage("License request from Example\r\nBcc: other@example.test", content), token);
        Assert.Equal(MailResult.Accepted, result);
        var data = await received;
        Assert.Contains("To: orders@example.test", data);
        Assert.Contains("Content-Type: text/plain", data);
        Assert.DoesNotContain("\nBcc:", data, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Content-Type: multipart/alternative", data);
        Assert.True(data.IndexOf("Content-Type: text/plain") < data.IndexOf("Content-Type: text/html"));
        Assert.Contains("Content-ID: <styrimp-logo>", data);
        var flat = data.Replace("\r", "").Replace("\n", "");
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(content.ToText())), flat);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(NotificationHtml.Render(content))), flat);
        Assert.Contains(Convert.ToBase64String(NotificationHtml.Logo), flat);
    }

    [Theory]
    [InlineData("RCPT", 550, "RecipientRefused")]
    [InlineData("RCPT", 553, "RecipientRefused")]
    [InlineData("RCPT", 556, "RecipientRefused")]
    [InlineData("RCPT", 554, "RecipientRefused", "5.1.1 Unknown address")]
    [InlineData("RCPT", 554, "RecipientRefused", "5.1.10 No mail for this domain")]
    [InlineData("RCPT", 554, "Rejected")]
    [InlineData("RCPT", 554, "Rejected", "5.7.1 Relay denied")]
    [InlineData("RCPT", 554, "Rejected", "5.7.1 Relay denied, upstream server response was: 5.1.1 Unknown address")]
    [InlineData("RCPT", 450, "TemporaryFailure")]
    [InlineData("MAIL", 550, "Rejected")]
    [InlineData("MAIL", 554, "Rejected", "5.1.8 Bad sender")]
    public async Task Only_a_permanently_refused_recipient_counts_as_an_address_problem(string refused, int code, string expected, string answer = "Refused")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = new NotificationSettings
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Security = "none", From = "mail@example.test"
        };
        var refusing = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 smtp.example.test ready");
            while (await reader.ReadLineAsync(token) is string command)
            {
                if (command == "QUIT") { await writer.WriteLineAsync("221 Bye"); break; }
                await writer.WriteLineAsync(command.StartsWith(refused) ? $"{code} {answer}" : "250 OK");
            }
        }, token);
        var result = await new SmtpNotificationSender(Mail).SendAsync(server, "orders@example.test",
            NotificationJob.TestMessage(new Uri("https://console.example.test")), token);
        Assert.Equal(expected, result.ToString());
        listener.Stop();
        // The client may drop the connection without saying goodbye.
        try { await refusing; }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    [Fact]
    public void Designed_mail_encodes_customer_text_and_loads_nothing_from_the_network()
    {
        var content = new NotificationContent("License request", "New licenses", "<script>alert(1)</script>",
            [("Note", "\"><img src=x onerror=alert(1)>")], "Review request",
            new Uri("https://console.example.test/admin/licenses?a=1&b=2"), "Sent by STYRIMP.");
        var html = NotificationHtml.Render(content);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("href=\"https://console.example.test/admin/licenses?a=1&amp;b=2\"", html);
        Assert.Equal("cid:styrimp-logo", Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "src=\"([^\"]+)\"")).Groups[1].Value);
        Assert.DoesNotContain("url(", html);
        Assert.Contains("Note: \"><img src=x onerror=alert(1)>", content.ToText());
    }

    private static async Task<string> ReceiveAsync(TcpListener listener, CancellationToken token)
    {
        using var socket = await listener.AcceptTcpClientAsync(token);
        await using var stream = socket.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream, Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
        await writer.WriteLineAsync("220 smtp.example.test ready");
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(token) is string command)
        {
            if (command == "QUIT") { await writer.WriteLineAsync("221 Bye"); break; }
            if (command == "DATA")
            {
                await writer.WriteLineAsync("354 Start mail");
                while (await reader.ReadLineAsync(token) is string line && line != ".") data.AppendLine(line);
            }
            else Assert.True(command.StartsWith("EHLO ") || command == "MAIL FROM:<mail@example.test>"
                || command == "RCPT TO:<orders@example.test>");
            await writer.WriteLineAsync("250 OK");
        }
        return data.ToString();
    }
}

public sealed class NotificationDatabaseTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Path = "/api/v1/admin/notifications";
    private const string Address = "orders@example.test";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly NotificationMail Mail = new(NotificationTests.NewStore(), "https://console.example.test:8443", true);
    private static readonly object Buy = new { actionType = "buy", targetOfferId = "OFFER", requestedQuantity = 4, confirmationNote = "For the lab" };

    private static object Settings(bool enabled, string[] recipients, string username = "", string security = "starttls",
        string from = "mail@example.test", string server = "smtp.example.test", int port = 587,
        string? password = null, bool removePassword = false) =>
        new { enabled, recipients, host = server, port, security, from, username, password, removePassword };

    private static async Task<JsonElement> SaveAsync(HttpClient client, object settings)
    {
        var response = await client.PostAsJsonAsync(Path, settings, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static string Actions(SignedInCustomer customer) => $"/api/v1/customers/{customer.Customer.Id}/licenses/actions";

    private static async Task<Guid> RequestAsync(SignedInCustomer customer, object request)
    {
        var response = await customer.Client.PostAsJsonAsync(Actions(customer), request, Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
    }

    private sealed class Sender(MailResult result = MailResult.Accepted, Func<Task>? duringSend = null) : INotificationSender
    {
        public ConcurrentQueue<(string Address, NotificationMessage Message)> Messages { get; } = [];
        public async Task<MailResult> SendAsync(NotificationSettings server, string recipient, NotificationMessage content, CancellationToken token)
        {
            Messages.Enqueue((recipient, content));
            if (duringSend != null) await duringSend();
            return result;
        }
    }

    private Task RunAsync(Sender sender, string? external = null) => host.UseDatabaseAsync(async db =>
    {
        var config = new ConfigurationManager { ["STYRIMP_EXTERNAL_HOSTNAME"] = external };
        await new NotificationJob(db, new AuditService(db), Mail, sender,
            host.Factory.Services.GetRequiredService<GeneralSettingsExchange>(),
            host.Factory.Services.GetRequiredService<CertificateExchange>(), config).RunAsync(Token);
        return true;
    });

    [Fact]
    public async Task A_refused_recipient_is_saved_as_an_address_problem_and_not_tried_again()
    {
        var batch = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            await db.NotificationOutbox.ExecuteDeleteAsync(Token);
            db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(["gone@example.test"], batch, DateTimeOffset.UtcNow));
            return await db.SaveChangesAsync(Token);
        });
        await host.UseDatabaseAsync(async db =>
        {
            var settings = await db.NotificationSettings.SingleAsync(Token);
            (settings.Host, settings.From) = ("smtp.example.test", "mail@example.test");
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync(new Sender(MailResult.RecipientRefused));
        var row = await host.UseDatabaseAsync(db => db.NotificationOutbox.SingleAsync(x => x.BatchId == batch, Token));
        Assert.Equal("failed", row.Status);
        Assert.Null(row.DueAt);
        Assert.Equal(NotificationMail.RecipientRefused, row.UserErrorReason);
        Assert.DoesNotContain("@", row.UserErrorReason);
    }

    [Fact]
    public async Task Deleting_a_request_during_delivery_cascades_and_the_worker_finishes_normally()
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync();
        await SaveAsync(admin, Settings(true, [Address]));
        var id = await RequestAsync(customer, Buy);
        var sending = false;
        HttpStatusCode? deletion = null;
        var sender = new Sender(duringSend: async () =>
        {
            sending = await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(x => x.RequestId == id && x.Status == "sending", Token));
            deletion = (await admin.DeleteAsync($"/api/v1/admin/customers/{customer.Customer.Id}/licenses/actions/{id}", Token)).StatusCode;
        });
        await RunAsync(sender);
        Assert.True(sending);
        Assert.Equal(HttpStatusCode.OK, deletion);
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(x => x.RequestId == id, Token)));
    }

    [Fact]
    public async Task Only_exact_partner_admin_can_read_change_or_test()
    {
        foreach (var client in new[] { (await host.AddCustomerAsync()).Client, await host.AddPartnerAsync("Partner.DeviceOperator"),
            await host.AddPartnerAsync("partner.admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path, Settings(true, [Address]), Token)).StatusCode);
            foreach (var path in new[] { "/test", "/preview", "/branding" })
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Path + path, new { }, Token)).StatusCode);
        }
    }

    [Fact]
    public async Task Invalid_settings_are_refused_and_missing_password_blocks_test_delivery()
    {
        var admin = await host.AddPartnerAsync();
        foreach (var change in new[]
        {
            Settings(true, [Address, " ORDERS@example.test "]), Settings(true, ["invalid"]),
            Settings(true, Enumerable.Range(1, 21).Select(i => $"recipient{i}@example.test").ToArray()),
            Settings(true, [Address], "login", "none"), Settings(true, [Address], security: "ssl"),
            Settings(true, [Address], from: "from@example.test\nBcc: bad@example.test"),
            Settings(true, [Address], server: "https://smtp.example.test"), Settings(true, [Address], port: 65536),
            new { enabled = true, recipients = new[] { Address }, password = "ignored" }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Path, change, Token)).StatusCode);
        await using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s => s.AddSingleton(Mail)));
        using var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var missing = await SaveAsync(api, Settings(true, [Address], "login"));
        Assert.False(missing.GetProperty("passwordPresent").GetBoolean());
        Assert.False(missing.GetProperty("configured").GetBoolean());
        Assert.Contains("Set a password", missing.GetProperty("setupMessage").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsJsonAsync(Path + "/test", new { }, Token)).StatusCode);
        var customer = await host.AddCustomerAsync();
        var id = await RequestAsync(customer, Buy);
        var sender = new Sender();
        await RunAsync(sender);
        Assert.Empty(sender.Messages);
        Assert.Equal("failed", (await host.UseDatabaseAsync(db => db.NotificationOutbox.SingleAsync(x => x.RequestId == id, Token))).Status);
    }

    [Fact]
    public async Task Only_customer_requests_queue_and_audit_failure_rolls_back_the_outbox()
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync("Customer.LicenseManager");
        var before = await host.UseDatabaseAsync(db => db.NotificationOutbox.CountAsync(Token));
        await SaveAsync(admin, Settings(false, [Address]));
        await RequestAsync(customer, Buy);
        await SaveAsync(admin, Settings(true, []));
        await RequestAsync(customer, Buy);
        await SaveAsync(admin, Settings(true, [Address]));
        var partnerPath = $"/api/v1/admin/customers/{customer.Customer.Id}/licenses/actions";
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(partnerPath, Buy, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(Actions(customer), Buy, Token)).StatusCode);
        await host.RejectAuditEventsAsync(customer.Customer.Id);
        Assert.Equal(HttpStatusCode.InternalServerError, (await customer.Client.PostAsJsonAsync(Actions(customer), Buy, Token)).StatusCode);
        Assert.Equal(before, await host.UseDatabaseAsync(db => db.NotificationOutbox.CountAsync(Token)));
        Assert.Equal(4, await host.UseDatabaseAsync(db => db.LicenseCommerceActions.CountAsync(x => x.CustomerId == customer.Customer.Id, Token)));
    }

    [Fact]
    public async Task Concurrent_and_repeated_runs_send_once_per_original_recipient_for_license_and_Azure_requests()
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c => { c.Name = "Example\r\nBcc: injected@example.test"; c.AllowedModules = ["licenses", "azure"]; });
        await SaveAsync(admin, Settings(true, [Address, "other@example.test"]));
        var id = await RequestAsync(customer, Buy);
        var azureId = await RequestAsync(customer, new { actionType = "azure_subscription_create", targetAzureSubscriptionName = "Training <Lab>" });
        await SaveAsync(admin, Settings(false, ["new@example.test"]));
        var sender = new Sender();
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.NotificationOutbox.CountAsync(x => x.RequestId == id && x.Status == "waiting", Token)));
        await Task.WhenAll(RunAsync(sender), RunAsync(sender));
        await RunAsync(sender);
        Assert.Equal(4, sender.Messages.Count);
        foreach (var recipient in new[] { Address, "other@example.test" })
        {
            var messages = sender.Messages.Where(x => x.Address == recipient).Select(x => x.Message).ToList();
            var license = Assert.Single(messages, m => m.Body.Contains("OFFER"));
            Assert.Contains("Requested by: Test user", license.Body);
            Assert.Contains("Quantity: 4", license.Body);
            Assert.Contains("For the lab", license.Body);
            Assert.Contains("Europe/Vienna", license.Body);
            Assert.DoesNotContain(customer.Customer.TenantId, license.Body);
            Assert.Contains($"https://console.example.test:8443/msp/orders?customerId={customer.Customer.Id}&requestId={id}", license.Body);
            Assert.StartsWith("License request from Example", license.Subject);
            Assert.DoesNotContain("\r", license.Subject);
            Assert.DoesNotContain("\n", license.Subject);
            var azure = Assert.Single(messages, m => m.Body.Contains("Create Azure subscription"));
            Assert.Contains("Azure subscription: Training <Lab>", azure.Body);
            Assert.StartsWith("Azure request", azure.Subject);
            Assert.StartsWith("Azure request", azure.Body);
            Assert.Contains($"&requestId={azureId}", azure.Body);
        }
        Assert.DoesNotContain(host.Logs, line => line.Contains(Address));
    }

    [Fact]
    public async Task Azure_change_mail_uses_the_verified_name_and_external_request_link()
    {
        await SaveAsync(await host.AddPartnerAsync(), Settings(true, [Address]));
        var customer = await host.AddCustomerAsync(configure: c =>
        {
            c.AllowedModules = ["azure"];
            c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow;
        });
        var plan = Guid.NewGuid();
        var child = Guid.NewGuid();
        await host.UseDatabaseAsync(db =>
        {
            db.LicenseSubscriptions.Add(new LicenseSubscription
            {
                CustomerId = customer.Customer.Id, PartnerCenterSubscriptionId = plan.ToString(), IsAzurePlan = true,
                Status = "active", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow
            });
            return db.SaveChangesAsync(Token);
        });
        host.PartnerCenter.AzureEntitlements[(customer.Customer.PartnerCenterId, plan)] = () => [new(child, "Lab <West>", "suspended")];
        var result = await customer.Client.PostAsJsonAsync($"/api/v1/customers/{customer.Customer.Id}/azure/actions",
            new { actionType = "reactivate", partnerCenterSubscriptionId = child, targetAzureSubscriptionName = "Wrong" }, Token);
        var id = (await result.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var sender = new Sender();
        await RunAsync(sender, "outside.example.test");
        var message = Assert.Single(sender.Messages).Message;
        Assert.StartsWith("Azure request", message.Subject);
        Assert.Contains("Lab <West>", message.Subject);
        Assert.Contains("Azure subscription: Lab <West>", message.Body);
        Assert.DoesNotContain("Wrong", message.Body);
        Assert.Contains($"https://outside.example.test/msp/orders?customerId={customer.Customer.Id}&requestId={id}", message.Body);
    }

    [Fact]
    public async Task Subscription_title_is_scoped_to_the_request_customer_and_seat_delta_is_signed()
    {
        await SaveAsync(await host.AddPartnerAsync(), Settings(true, [Address]));
        var customer = await host.AddCustomerAsync();
        var other = await host.AddCustomerAsync();
        await host.UseDatabaseAsync(db =>
        {
            foreach (var owner in new[] { other, customer })
                db.LicenseSubscriptions.Add(new LicenseSubscription
                {
                    Id = Guid.NewGuid(), CustomerId = owner.Customer.Id, PartnerCenterSubscriptionId = "shared-id",
                    FriendlyName = owner == customer ? "Training seats" : "Unrelated seats", Quantity = 10,
                    Status = "active", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                    LastSeenAt = DateTimeOffset.UtcNow
                });
            return db.SaveChangesAsync(Token);
        });
        await RequestAsync(customer, new { actionType = "change_quantity", partnerCenterSubscriptionId = "shared-id", requestedSeatDelta = -2 });
        var sender = new Sender();
        await RunAsync(sender);
        var body = Assert.Single(sender.Messages).Message.Body;
        Assert.Contains("Product: Training seats", body);
        Assert.Contains("Seat change: -2", body);
        Assert.DoesNotContain("Unrelated seats", body);
    }

    [Fact]
    public async Task Only_definite_temporary_failures_retry_with_backoff_and_stop_at_three()
    {
        var admin = await host.AddPartnerAsync();
        await SaveAsync(admin, Settings(true, [Address]));
        var id = await RequestAsync(await host.AddCustomerAsync(), Buy);
        var sender = new Sender(MailResult.TemporaryFailure);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await RunAsync(sender);
            await RunAsync(sender);
            var row = await host.UseDatabaseAsync(db => db.NotificationOutbox.SingleAsync(x => x.RequestId == id, Token));
            Assert.Equal(attempt, row.Attempts);
            Assert.Equal(attempt, sender.Messages.Count);
            if (attempt < 3)
            {
                Assert.Equal("waiting", row.Status);
                Assert.Equal(TimeSpan.FromMinutes(attempt == 1 ? 1 : 5), row.DueAt - row.UpdatedAt);
                await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(x => x.RequestId == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.DueAt, DateTimeOffset.UtcNow.AddSeconds(-1)), Token));
            }
            else
            {
                Assert.Equal("failed", row.Status);
                Assert.Null(row.DueAt);
                Assert.Contains("three attempts", row.UserErrorReason);
            }
        }
    }

    [Fact]
    public async Task Unconfirmed_and_interrupted_sends_are_never_replayed_or_reported_as_sent()
    {
        var admin = await host.AddPartnerAsync();
        await SaveAsync(admin, Settings(true, [Address, "other@example.test"]));
        var id = await RequestAsync(await host.AddCustomerAsync(), Buy);
        var recipient = Address; // Parameterize the test query so EF never logs an address as a SQL literal.
        await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(x => x.RequestId == id && x.Recipient == recipient)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "sending"), Token));
        var sender = new Sender(MailResult.Unconfirmed);
        await RunAsync(sender);
        await RunAsync(sender);
        Assert.Single(sender.Messages);
        var status = (await admin.GetFromJsonAsync<JsonElement>(Path, Token)).GetProperty("lastDelivery");
        Assert.Equal("failed", status.GetProperty("status").GetString());
        Assert.Contains("did not confirm", status.GetProperty("reason").GetString());
        Assert.Equal(0, status.GetProperty("sent").GetInt32());
    }

    [Fact]
    public async Task A_save_with_an_old_revision_stores_nothing_and_one_without_stays_allowed()
    {
        await using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s => s.AddSingleton(Mail)));
        using var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        object With(string? revision, string server, string? password = null) => new
        {
            enabled = true, recipients = new[] { Address }, host = server, port = 587, security = "starttls",
            from = "mail@example.test", username = "staff", password, revision
        };
        static string Revision(JsonElement settings) => settings.GetProperty("revision").GetString()!;
        var first = Revision(await SaveAsync(api, With(null, "smtp.example.test", "first-fixture")));
        Assert.Equal(first, Revision(await api.GetFromJsonAsync<JsonElement>(Path, Token)));
        // Branding has its own save and leaves the revision.
        var branded = await api.PostAsJsonAsync(Path + "/branding",
            new { customerEnabled = true, brandName = "Contoso", brandColor = "", brandFooter = "" }, Token);
        Assert.Equal(HttpStatusCode.OK, branded.StatusCode);
        Assert.Equal(first, Revision(await branded.Content.ReadFromJsonAsync<JsonElement>(Token)));

        var second = Revision(await SaveAsync(api, With(first, "other.example.test", "second-fixture")));
        Assert.NotEqual(first, second);
        var stale = await api.PostAsJsonAsync(Path, With(first, "stale.example.test", "stale-fixture"), Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("SETTINGS_CHANGED", (await stale.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("code").GetString());
        var stored = await host.UseDatabaseAsync(db => db.NotificationSettings.SingleAsync(Token));
        Assert.Equal("other.example.test", stored.Host);
        Assert.Equal("second-fixture", Mail.Passwords.Read(stored));
        // A new password alone is a change too.
        var third = Revision(await SaveAsync(api, With(second, "other.example.test", "third-fixture")));
        Assert.NotEqual(second, third);

        // The tests share these settings.
        await SaveAsync(api, Settings(true, [Address], removePassword: true));
        await api.PostAsJsonAsync(Path + "/branding",
            new { customerEnabled = false, brandName = "", brandColor = "", brandFooter = "" }, Token);
    }

    [Fact]
    public async Task Password_is_write_only_and_cannot_follow_a_server_change_without_reentry()
    {
        await using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s => s.AddSingleton(Mail)));
        using var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        var saved = await SaveAsync(api, Settings(true, [Address], "staff", password: "first-fixture"));
        Assert.True(saved.GetProperty("configured").GetBoolean());
        Assert.True(saved.GetProperty("passwordPresent").GetBoolean());
        Assert.NotEqual(default, saved.GetProperty("passwordChangedAt").GetDateTimeOffset());
        Assert.DoesNotContain("first-fixture", saved.GetRawText());
        Assert.False(saved.TryGetProperty("passwordEncrypted", out _));
        foreach (var change in new[]
        {
            Settings(true, [Address], "staff", server: "other.example.test"), Settings(true, [Address], "staff", port: 2525),
            Settings(true, [Address], "staff", security: "none"), Settings(true, [Address], "other")
        })
            Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsJsonAsync(Path, change, Token)).StatusCode);

        var stored = await host.UseDatabaseAsync(db => db.NotificationSettings.SingleAsync(Token));
        Assert.Equal("smtp.example.test", stored.Host);
        Assert.DoesNotContain("first-fixture", stored.PasswordEncrypted);
        Assert.Equal("first-fixture", Mail.Passwords.Read(stored));
        await SaveAsync(api, Settings(true, [Address], "staff", server: "other.example.test", password: "second-fixture"));
        stored = await host.UseDatabaseAsync(db => db.NotificationSettings.SingleAsync(Token));
        Assert.Equal("second-fixture", Mail.Passwords.Read(stored));
        Assert.DoesNotContain("second-fixture", await api.GetStringAsync(Path, Token));
        Assert.DoesNotContain(host.Logs, line => line.Contains("first-fixture") || line.Contains("second-fixture"));

        // An unreadable envelope cannot silently fall back to unauthenticated delivery.
        await host.UseDatabaseAsync(db => db.NotificationSettings.ExecuteUpdateAsync(
            set => set.SetProperty(x => x.PasswordEncrypted, "invalid"), Token));
        var error = await api.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.False(error.GetProperty("configured").GetBoolean());
        Assert.Contains("could not be read", error.GetProperty("setupMessage").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsJsonAsync(Path + "/test", new { }, Token)).StatusCode);
        var removed = await SaveAsync(api, Settings(true, [Address], "staff", server: "other.example.test", removePassword: true));
        Assert.False(removed.GetProperty("passwordPresent").GetBoolean());
        Assert.Null((await host.UseDatabaseAsync(db => db.NotificationSettings.SingleAsync(Token))).PasswordEncrypted);

        // One save can drop the password and move to a relay without a login.
        await SaveAsync(api, Settings(true, [Address], "staff", server: "other.example.test", password: "fourth-fixture"));
        var relay = await SaveAsync(api, Settings(true, [Address], server: "relay.example.test", removePassword: true));
        Assert.False(relay.GetProperty("passwordPresent").GetBoolean());
        Assert.True(relay.GetProperty("configured").GetBoolean());

        var noKey = new NotificationMail(new SmtpPasswordStore(null), "https://console.example.test", true);
        await using var withoutKey = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s => s.AddSingleton(noKey)));
        using var other = withoutKey.CreateClient();
        other.DefaultRequestHeaders.Authorization = api.DefaultRequestHeaders.Authorization;
        var rejected = await other.PostAsJsonAsync(Path, Settings(true, [Address], "staff", password: "third-fixture"), Token);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("CLIENT_SECRETS_ENCRYPTION_KEY", await rejected.Content.ReadAsStringAsync(Token));
        Assert.DoesNotContain("third-fixture", await rejected.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task Tests_use_saved_recipients_even_when_disabled_and_share_one_audited_limit()
    {
        await using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s => s.AddSingleton(Mail)));
        using var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        await SaveAsync(api, Settings(true, [Address]));
        await RequestAsync(await host.AddCustomerAsync(), Buy);
        await RunAsync(new Sender(MailResult.Rejected));
        await SaveAsync(api, Settings(false, [], "staff"));
        var saved = await SaveAsync(api, Settings(false, [Address], "staff", port: 2525, password: "test-only-value"));
        Assert.True(saved.GetProperty("passwordPresent").GetBoolean());
        Assert.DoesNotContain("test-only-value", saved.ToString());
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => api.PostAsJsonAsync(Path + "/test", new { }, Token)));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Accepted);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        var sender = new Sender();
        await RunAsync(sender);
        await SaveAsync(api, Settings(false, [Address], "staff", port: 2525, removePassword: true));
        var test = Assert.Single(sender.Messages);
        Assert.Equal(Address, test.Address);
        Assert.Contains("test", test.Message.Subject);
        var history = await api.GetFromJsonAsync<JsonElement>(Path, Token);
        var last = history.GetProperty("lastDelivery");
        Assert.Equal("sent", history.GetProperty("lastTest").GetProperty("status").GetString());
        var requests = history.GetProperty("requestDeliveries");
        Assert.InRange(requests.GetArrayLength(), 1, 5);
        Assert.Equal("failed", requests[0].GetProperty("status").GetString());
        Assert.All(requests.EnumerateArray(), item => Assert.False(item.GetProperty("test").GetBoolean()));
        Assert.Equal("sent", last.GetProperty("status").GetString());
        Assert.True(last.GetProperty("test").GetBoolean());
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.Action.StartsWith("notifications.")).ToListAsync(Token));
        Assert.Single(events, e => e.Action == "notifications.test");
        Assert.Contains(events, e => e.Action == "notifications.changed" && e.Detail!.Contains("\"port\"") && e.Detail.Contains("\"recipients\""));
        Assert.All(events, e =>
        {
            Assert.DoesNotContain("example.test", e.Detail);
            Assert.DoesNotContain("test-only-value", e.Detail);
            Assert.DoesNotContain("staff", e.Detail);
        });
    }
}

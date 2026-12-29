using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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

public sealed class CustomerMailTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private const string Path = "/api/v1/admin/notifications";
    private const string Inbox = "contact@example.test";
    private const string Staff = "staff@example.test";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly NotificationMail Mail = new(NotificationTests.NewStore(), "https://console.example.test", true);

    private static object Settings(bool enabled) => new
    {
        enabled, recipients = new[] { Staff }, host = "smtp.example.test", port = 587,
        security = "starttls", from = "mail@example.test", username = ""
    };

    private static object Branding(bool enabled, string name = "", string color = "", string footer = "",
        byte[]? logo = null, bool removeLogo = false) => new
    {
        customerEnabled = enabled, brandName = name, brandColor = color, brandFooter = footer, brandLogo = logo, removeLogo
    };

    private static async Task<JsonElement> Post(HttpClient client, string path, object change)
    {
        var response = await client.PostAsJsonAsync(path, change, Token);
        return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static string Actions(SignedInCustomer customer, bool partner, bool azure = false) =>
        $"/api/v1/{(partner ? "admin/" : "")}customers/{customer.Customer.Id}/{(azure ? "azure" : "licenses")}/actions";

    private static async Task<Guid> Request(SignedInCustomer customer, bool azure = false, HttpClient? partner = null)
    {
        object item = azure ? new { actionType = "azure_subscription_create", targetAzureSubscriptionName = "Training <Lab>" }
            : new { actionType = "buy", targetOfferId = "OFFER", requestedQuantity = 4, productTitle = "Example suite" };
        return (await Post(partner ?? customer.Client, Actions(customer, partner != null, azure), item)).GetProperty("id").GetGuid();
    }

    private async Task<(HttpClient Admin, SignedInCustomer Customer)> Configure(bool customers = true, bool staff = false)
    {
        var admin = await host.AddPartnerAsync();
        var customer = await host.AddCustomerAsync(configure: c => c.AllowedModules = ["licenses", "azure"]);
        await Post(admin, Path, Settings(staff));
        await Post(admin, Path + "/branding", Branding(customers));
        await host.UseDatabaseAsync(db => db.Users.ExecuteUpdateAsync(set => set
            .SetProperty(x => x.ContactEmail, Inbox).SetProperty(x => x.DisplayName, "Private person"), Token));
        return (admin, customer);
    }

    private sealed class Sender(MailResult result = MailResult.Accepted) : INotificationSender
    {
        public ConcurrentQueue<(string Address, NotificationMessage Message)> Messages { get; } = [];
        public Task<MailResult> SendAsync(NotificationSettings server, string recipient, NotificationMessage content, CancellationToken token)
        {
            Messages.Enqueue((recipient, content));
            return Task.FromResult(result);
        }
    }

    private Task Run(Sender sender, GeneralSettingsExchange? settings = null) => host.UseDatabaseAsync(async db =>
    {
        await new NotificationJob(db, new AuditService(db), Mail, sender,
            settings ?? host.Factory.Services.GetRequiredService<GeneralSettingsExchange>(),
            host.Factory.Services.GetRequiredService<CertificateExchange>(),
            new ConfigurationManager { ["STYRIMP_EXTERNAL_HOSTNAME"] = "outside.example.test" }).RunAsync(Token);
        return true;
    });

    [Fact]
    public async Task Separate_host_keeps_partner_and_customer_links_on_their_own_addresses()
    {
        var (admin, customer) = await Configure(staff: true);
        var id = await Request(customer);
        await Post(admin, $"{Actions(customer, true)}/{id}/decision", new { decision = "approve", note = "Approved" });
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(System.IO.Path.Combine(root.FullName, "settings-result.json"),
                JsonSerializer.Serialize(new { revision = Guid.NewGuid(), externalHostname = "admin.example.test",
                    customerHostname = "customers.example.test" }), Token);
            var sender = new Sender();
            await Run(sender, new GeneralSettingsExchange(root.FullName));
            Assert.Contains($"https://customers.example.test/orders?requestId={id}",
                Assert.Single(sender.Messages, m => m.Address == Inbox).Message.Body);
            Assert.Contains("https://admin.example.test/msp/orders?",
                Assert.Single(sender.Messages, m => m.Address == Staff).Message.Body);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task A_restore_pauses_only_customer_mail_until_opening()
    {
        var (admin, customer) = await Configure(staff: true);
        var request = await Request(customer);
        await Post(admin, $"{Actions(customer, true)}/{request}/decision", new { decision = "approve", note = "Approved" });
        Assert.True(await host.UseDatabaseAsync(db => db.Access.RunAsync("pause", token: Token)));
        var sender = new Sender();
        await Run(sender);
        Assert.Equal(Staff, Assert.Single(sender.Messages).Address);
        Assert.True(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(x =>
            x.Recipient == Inbox && x.Status == "waiting" && x.Attempts == 0, Token)));
        Assert.True(await host.UseDatabaseAsync(db => db.Access.RunAsync("open", token: Token)));
        await Run(sender);
        Assert.Single(sender.Messages, m => m.Address == Inbox);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Decisions_queue_once_and_preserve_the_original_note_without_staff_identity(bool azure)
    {
        var (admin, customer) = await Configure(staff: true);
        await Post(admin, Path + "/branding", Branding(true, "Support <brand>", "#ffffff", "<script>footer</script>", NotificationHtml.Logo));
        if (azure)
        {
            var plan = Guid.NewGuid();
            host.PartnerCenter.AzureEntitlements[(customer.Customer.PartnerCenterId, plan)] = () => [];
            await host.UseDatabaseAsync(async db =>
            {
                var now = DateTimeOffset.UtcNow;
                (await db.Customers.SingleAsync(Token)).LicensesLastSyncSuccessAt = now;
                db.LicenseSubscriptions.Add(new LicenseSubscription
                {
                    CustomerId = customer.Customer.Id, PartnerCenterSubscriptionId = plan.ToString(), IsAzurePlan = true,
                    Status = "active", CreatedAt = now, UpdatedAt = now, LastSeenAt = now
                });
                return await db.SaveChangesAsync(Token);
            });
        }
        var accepted = await Request(customer, azure);
        var rejected = await Request(customer, azure);
        var actions = Actions(customer, true, azure);
        await Post(admin, $"{actions}/{accepted}/decision", new { decision = "approve", note = "<b>First note</b>" });
        await Post(admin, $"{actions}/{accepted}/decision", new { decision = "complete", note = "Second note" });
        await Post(admin, $"{actions}/{rejected}/decision", new { decision = "reject", note = "Reason" });
        Assert.Equal(HttpStatusCode.Conflict,
            (await admin.PostAsJsonAsync($"{actions}/{accepted}/decision", new { decision = "complete" }, Token)).StatusCode);
        var rows = await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(x => x.Decision != null).ToListAsync(Token));
        Assert.Equal(3, rows.Select(x => x.BatchId).Distinct().Count());
        Assert.All(rows, x => { Assert.NotEqual(x.RequestId, x.BatchId); Assert.Equal(Inbox, x.Recipient); });
        // Neither the recipient nor a later decision should be looked up afresh.
        await host.UseDatabaseAsync(db => db.Users.ExecuteUpdateAsync(set => set.SetProperty(x => x.ContactEmail, "new@example.test"), Token));
        var sender = new Sender();
        await Task.WhenAll(Run(sender), Run(sender));
        await Run(sender);
        Assert.Equal(2, sender.Messages.Count(m => m.Address == Staff));
        var mail = sender.Messages.Where(m => m.Address == Inbox).Select(x => x.Message).ToList();
        Assert.Equal(3, mail.Count);
        var approved = Assert.Single(mail, m => m.Subject.Contains("approved"));
        Assert.Contains("First note", approved.Body);
        Assert.DoesNotContain("Second note", approved.Body);
        Assert.Contains("&lt;b&gt;First note&lt;/b&gt;", approved.Html);
        Assert.Contains("does not place an order", approved.Body);
        Assert.Contains("Second note", Assert.Single(mail, m => m.Subject.Contains("completed")).Body);
        Assert.Contains("Reason", Assert.Single(mail, m => m.Subject.Contains("rejected")).Body);
        var partnerId = (await admin.GetFromJsonAsync<JsonElement>("/api/me", Token)).GetProperty("userId").GetGuid();
        foreach (var message in mail)
        {
            Assert.StartsWith(azure ? "Your Azure request was " : "Your license request was ", message.Subject);
            Assert.Contains(azure ? "Training <Lab>" : "Example suite", message.Body);
            if (!azure) Assert.Contains("Quantity: 4", message.Body);
            Assert.Contains("Requested at:", message.Body);
            Assert.Contains("Decided at:", message.Body);
            var id = message.Subject.Contains("rejected") ? rejected : accepted;
            Assert.Contains($"https://outside.example.test/orders?requestId={id}", message.Body);
            foreach (var field in new[] { "Private person", "user@example.test", partnerId.ToString(), "/admin/", "/msp/" })
                Assert.DoesNotContain(field, message.Body + message.Subject + message.Html);
        }
        foreach (var (_, message) in sender.Messages)
        {
            Assert.Contains("Support <brand>", message.Subject);
            Assert.Contains("alt=\"Support &lt;brand&gt;\"", message.Html);
            Assert.Contains("&lt;script&gt;footer&lt;/script&gt;", message.Html);
            Assert.DoesNotContain("<script>", message.Html);
            Assert.Contains("color:#000000", message.Html);
            Assert.Contains("cid:styrimp-logo", message.Html);
            Assert.Contains("width=\"178\" height=\"40\"", message.Html);
        }
        var audit = await host.UseDatabaseAsync(db => db.AuditEvents.SingleAsync(e => e.TargetId == accepted &&
            e.Action == "licenses.commerce_action.approved", Token));
        Assert.True(JsonDocument.Parse(audit.Detail!).RootElement.GetProperty("customerMailQueued").GetBoolean());
        Assert.DoesNotContain(Inbox, audit.Detail);
        var history = await admin.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.Equal(2, history.GetProperty("requestDeliveries").GetArrayLength());
        Assert.Equal(3, history.GetProperty("customerDeliveries").GetArrayLength());
        Assert.DoesNotContain(Inbox, history.GetRawText());
        Assert.DoesNotContain(host.Logs, line => line.Contains(Inbox));
    }

    [Fact]
    public async Task Disabled_invalid_missing_cross_customer_partner_withdraw_and_delete_never_queue()
    {
        var (admin, customer) = await Configure(false);
        var actions = Actions(customer, true);
        await Post(admin, $"{actions}/{await Request(customer)}/decision", new { decision = "approve" });
        await Post(admin, Path + "/branding", Branding(true));
        foreach (var address in new[] { null, "not a mailbox", "a@example.test,b@example.test" })
        {
            await host.UseDatabaseAsync(db => db.Users.Where(x => x.CustomerId == customer.Customer.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ContactEmail, address), Token));
            await Post(admin, $"{actions}/{await Request(customer)}/decision", new { decision = "approve" });
        }
        await host.UseDatabaseAsync(db => db.Users.ExecuteUpdateAsync(set => set.SetProperty(x => x.ContactEmail, Inbox), Token));
        await Post(admin, $"{actions}/{await Request(customer, partner: admin)}/decision", new { decision = "approve" });
        var linked = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.CustomerId == customer.Customer.Id, Token));
        using var linkedPartner = host.CreateClient(linked.EntraOid, linked.HomeTenantId, "Partner.Admin");
        await Post(admin, $"{actions}/{await Request(customer, partner: linkedPartner)}/decision", new { decision = "approve" });
        await Post(customer.Client, $"{Actions(customer, false)}/{await Request(customer)}/cancel", new { });
        (await admin.DeleteAsync($"{actions}/{await Request(customer)}", Token)).EnsureSuccessStatusCode();
        var other = await host.AddCustomerAsync();
        var request = await Request(customer);
        await host.UseDatabaseAsync(db => db.Users.Where(x => x.CustomerId == customer.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.CustomerId, other.Customer.Id), Token));
        await Post(admin, $"{actions}/{request}/decision", new { decision = "approve" });
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(Token)));
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseCommerceActions.AnyAsync(x => x.ProviderWriteAttempted, Token)));
    }

    [Fact]
    public async Task Decision_and_outbox_roll_back_together_on_failed_audit()
    {
        var (admin, customer) = await Configure();
        var id = await Request(customer);
        await host.RejectAuditEventsAsync(customer.Customer.Id);
        var response = await admin.PostAsJsonAsync($"{Actions(customer, true)}/{id}/decision", new { decision = "approve" }, Token);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Empty(await host.UseDatabaseAsync(db => db.NotificationOutbox.ToListAsync(Token)));
        Assert.Equal("pending_approval", (await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(Token))).Status);
    }

    [Fact]
    public async Task Only_confirmed_temporary_failures_retry_and_customer_only_mail_never_changes_staff_history()
    {
        var (admin, customer) = await Configure();
        var id = await Request(customer);
        await Post(admin, $"{Actions(customer, true)}/{id}/decision", new { decision = "approve" });
        var retry = new Sender(MailResult.TemporaryFailure);
        await Run(retry);
        await Run(retry);
        Assert.Single(retry.Messages);
        await host.UseDatabaseAsync(db => db.NotificationOutbox.ExecuteUpdateAsync(set => set.SetProperty(x => x.DueAt, DateTimeOffset.UtcNow), Token));
        var lost = new Sender(MailResult.Unconfirmed);
        await Run(lost);
        await Run(lost);
        Assert.Single(lost.Messages);
        var history = await admin.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.Equal(JsonValueKind.Null, history.GetProperty("lastDelivery").ValueKind);
        Assert.Empty(history.GetProperty("requestDeliveries").EnumerateArray());
        Assert.Equal("failed", history.GetProperty("customerDeliveries")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Unsaved_preview_never_writes_and_original_settings_contract_preserves_brand_and_logo()
    {
        await using var app = host.Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s => s.AddSingleton(Mail)));
        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        var draft = Branding(true, "Desk \"<img>", "#abcdef", "Footer & more", NotificationHtml.Logo);
        var preview = await Post(admin, Path + "/preview", draft);
        var html = preview.GetProperty("html").GetString();
        Assert.Contains("data:image/png;base64,", html);
        Assert.Contains("Desk &quot;&lt;img&gt;", html);
        Assert.Contains("Footer &amp; more", html);
        Assert.DoesNotContain("cid:", html);
        Assert.Contains("default-src 'none'", html);
        Assert.DoesNotContain("https://", html);
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(Token)));
        Assert.False((await admin.GetFromJsonAsync<JsonElement>(Path, Token)).GetProperty("customerEnabled").GetBoolean());
        await Post(admin, Path + "/branding", draft);
        var saved = await Post(admin, Path, Settings(false));
        Assert.True(saved.GetProperty("customerEnabled").GetBoolean());
        Assert.True(saved.GetProperty("logoPresent").GetBoolean());
        Assert.False(saved.TryGetProperty("brandLogo", out _));
        Assert.Equal("#abcdef", saved.GetProperty("brandColor").GetString());
        var keep = await Post(admin, Path + "/branding", new { customerEnabled = true, brandName = "Desk", brandFooter = "", brandColor = "" });
        Assert.True(keep.GetProperty("logoPresent").GetBoolean());
        await Post(admin, Path + "/test", new { });
        var sender = new Sender();
        await Run(sender);
        var test = Assert.Single(sender.Messages).Message;
        Assert.Equal("Desk notification test", test.Subject);
        Assert.Contains("Sent by Desk", test.Body);
        Assert.Contains("alt=\"Desk\"", test.Html);
        var removed = await Post(admin, Path + "/branding", Branding(false, removeLogo: true));
        Assert.False(removed.GetProperty("logoPresent").GetBoolean());
        Assert.Empty(removed.GetProperty("brandName").GetString()!);
        foreach (var invalid in new[] { Branding(true, new string('a', 61)), Branding(true, "name\n"),
            Branding(true, footer: new string('a', 301)), Branding(true, color: "#12345g"),
            Branding(true, logo: [1, 2, 3]), Branding(true, logo: NotificationHtml.Logo, removeLogo: true) })
            foreach (var route in new[] { "/preview", "/branding" })
                Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Path + route, invalid, Token)).StatusCode);
    }
}

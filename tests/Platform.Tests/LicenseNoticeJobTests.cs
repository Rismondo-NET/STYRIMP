using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Services;
using Platform.API.Services.Certificates;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class LicenseNoticeJobTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();

    private const string Path = "/api/v1/admin/notifications";
    private const string Staff = "staff@example.test";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly NotificationMail Mail = new(NotificationTests.NewStore(), "https://console.example.test", true);

    private sealed class Sender(MailResult result, Func<Task>? duringSend = null) : INotificationSender
    {
        public List<NotificationMessage> Messages { get; } = [];
        public List<string> Addresses { get; } = [];
        public async Task<MailResult> SendAsync(NotificationSettings server, string recipient, NotificationMessage message, CancellationToken token)
        {
            Addresses.Add(recipient);
            Messages.Add(message);
            if (duringSend != null) await duringSend();
            return result;
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private Task Plan(DateTimeOffset? at = null) => host.UseDatabaseAsync(async db =>
    {
        await new LicenseNoticeJob(db, new AuditService(db), Mail, at == null ? null : new Clock(at.Value)).RunAsync(Token);
        return true;
    });

    private Task<List<NotificationMessage>> Deliver(MailResult result = MailResult.Accepted, Sender? capture = null) => host.UseDatabaseAsync(async db =>
    {
        var sender = capture ?? new Sender(result);
        await new NotificationJob(db, new AuditService(db), Mail, sender,
            host.Factory.Services.GetRequiredService<GeneralSettingsExchange>(),
            host.Factory.Services.GetRequiredService<CertificateExchange>(), new ConfigurationManager()).RunAsync(Token);
        return sender.Messages;
    });

    private async Task<(SignedInCustomer User, Guid Item)> Seed(int days = 7, bool window = false, string currency = "EUR")
    {
        var now = DateTimeOffset.UtcNow;
        var end = SubscriptionDates.LocalDate(now).AddDays(days);
        var user = await host.AddCustomerAsync(configure: c =>
        {
            c.Name = $"Example {currency}";
            c.LicensesLastSyncStatus = "success";
            c.LicensesLastSyncSuccessAt = now.AddMinutes(-1);
        });
        var id = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            var settings = await db.NotificationSettings.SingleAsync(Token);
            settings.Enabled = settings.RenewalReminders = settings.ReturnWindowReminders = true;
            settings.Recipients = [Staff];
            settings.Host = "smtp.example.test";
            settings.From = "mail@example.test";
            db.LicenseSubscriptions.Add(new()
            {
                Id = id, CustomerId = user.Customer.Id, PartnerCenterSubscriptionId = "shared-id", FriendlyName = "Office",
                Status = "active", LastSeenAt = user.Customer.LicensesLastSyncSuccessAt!.Value,
                CommitmentEndAt = new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RawPayload = JsonSerializer.Serialize(new { commitmentEndDate = end, partnerCost = "private-" + currency,
                    currency, cancellationAllowedUntilDate = window ? now.AddHours(35) : (DateTimeOffset?)null })
            });
            return await db.SaveChangesAsync(Token);
        });
        return (user, id);
    }

    private Task Settings(Action<NotificationSettings> update) => host.UseDatabaseAsync(async db =>
    {
        update(await db.NotificationSettings.SingleAsync(Token));
        return await db.SaveChangesAsync(Token);
    });

    [Fact]
    public async Task Concurrent_runs_queue_one_digest_per_recipient_and_history_keeps_tests_separate()
    {
        await Seed(window: true);
        await Seed(currency: "USD");
        await Settings(s => s.Recipients = [Staff, "second@example.test"]);
        await Task.WhenAll(Plan(), Plan());
        await host.UseDatabaseAsync(async db =>
        {
            var records = await db.LicenseNotices.ToListAsync(Token);
            Assert.Equal(3, records.Count);
            var batch = Assert.Single(records.Select(n => n.BatchId).Distinct());
            var rows = await db.NotificationOutbox.ToListAsync(Token);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, n =>
            {
                Assert.Equal(batch, n.BatchId);
                Assert.Equal("license_notice", n.Kind);
                Assert.Equal("typed_waiting", n.Status);
                Assert.Null(n.RequestId);
            });
            Assert.Single(await db.AuditEvents.Where(e => e.Action == "notifications.license_notice" && e.TargetId == batch).ToListAsync(Token));
            // The 0.4.21 claim predicate must not pick up a digest as a test or a request.
            Assert.Empty(await db.NotificationOutbox.FromSqlRaw("""
                SELECT * FROM notification_outbox WHERE due_at <= now()
                AND status IN ('waiting','sending','typed_waiting','typed_sending')
                AND (kind IS NULL OR kind IN ('renewal_request','renewal_decision','renewal_reminder'))
                """).ToListAsync(Token));
            return true;
        });
        var sent = await Deliver();
        Assert.Equal(2, sent.Count);
        Assert.All(sent, m =>
        {
            Assert.Equal("3 license deadlines", m.Subject);
            Assert.Contains("Example EUR", m.Body);
            Assert.Contains("Example USD", m.Body);
            Assert.Contains("action unknown", m.Body);
            Assert.DoesNotContain("private-", m.Body + m.Html);
        });
        var admin = await host.AddPartnerAsync();
        var history = await admin.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.Equal(JsonValueKind.Null, history.GetProperty("lastTest").ValueKind);
        var delivery = Assert.Single(history.GetProperty("requestDeliveries").EnumerateArray());
        Assert.False(delivery.GetProperty("test").GetBoolean());
        Assert.Equal(2, delivery.GetProperty("sent").GetInt32());
    }

    [Fact]
    public async Task Outbox_insert_failure_rolls_back_the_already_saved_notices_and_audit()
    {
        await Seed();
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE notification_outbox ADD CONSTRAINT refuse_digest CHECK (kind <> 'license_notice')", Token));
        await Assert.ThrowsAsync<DbUpdateException>(() => Plan());
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseNotices.AnyAsync(Token)));
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(Token)));
        Assert.False(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "notifications.license_notice", Token)));
    }

    [Fact]
    public async Task Switches_recipient_and_custom_lead_gate_planning_and_restart_catches_only_the_current_stage()
    {
        await Seed(55);
        await Plan();
        await Settings(s => { s.RenewalLeadDays = 60; s.Enabled = false; });
        await Plan();
        await Settings(s => { s.Enabled = true; s.RenewalReminders = false; });
        await Plan();
        await Settings(s => { s.RenewalReminders = true; s.Recipients = []; });
        await Plan();
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseNotices.AnyAsync(Token)));
        await Settings(s => s.Recipients = [Staff]);
        await Plan();
        var later = DateTimeOffset.UtcNow.AddDays(54);
        await host.UseDatabaseAsync(async db =>
        {
            (await db.Customers.SingleAsync(Token)).LicensesLastSyncSuccessAt = later;
            (await db.LicenseSubscriptions.SingleAsync(Token)).LastSeenAt = later;
            return await db.SaveChangesAsync(Token);
        });
        await Plan(later);
        await Plan(later);
        Assert.Equal(["30d", "1d"], await host.UseDatabaseAsync(db =>
            db.LicenseNotices.OrderBy(n => n.CreatedAt).Select(n => n.Stage).ToArrayAsync(Token)));
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("module")]
    [InlineData("recipients")]
    public async Task Obsolete_digest_ends_without_mail_or_false_delivery_result(string change)
    {
        await Seed();
        await Plan();
        await host.UseDatabaseAsync(async db =>
        {
            var settings = await db.NotificationSettings.SingleAsync(Token);
            var customer = await db.Customers.SingleAsync(Token);
            if (change == "suspended") customer.Status = "suspended";
            if (change == "module") customer.AllowedModules = ["autopilot"];
            if (change == "recipients") settings.Recipients = [];
            return await db.SaveChangesAsync(Token);
        });
        Assert.Empty(await Deliver());
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(Token)));
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "notifications.skipped", Token)));
    }

    [Fact]
    public async Task Temporary_failure_retries_with_current_term_and_without_newly_disabled_windows()
    {
        await Seed(window: true);
        await Plan();
        Assert.Equal("2 license deadlines", Assert.Single(await Deliver(MailResult.TemporaryFailure)).Subject);
        await host.UseDatabaseAsync(async db =>
        {
            var delivery = await db.NotificationOutbox.SingleAsync(Token);
            Assert.Equal("typed_waiting", delivery.Status);
            Assert.NotNull(delivery.DueAt);
            delivery.DueAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            (await db.NotificationSettings.SingleAsync(Token)).ReturnWindowReminders = false;
            var item = await db.LicenseSubscriptions.SingleAsync(Token);
            var now = DateTimeOffset.UtcNow;
            item.EndOfTerm = new EndOfTermReading("change", SubscriptionDates.LocalDate(item.CommitmentEndAt!.Value), 42, now).ToJson();
            item.EndOfTermReadAt = now;
            item.FriendlyName = "Updated";
            return await db.SaveChangesAsync(Token);
        });
        await Plan();
        var message = Assert.Single(await Deliver());
        Assert.Equal("1 license deadline", message.Subject);
        Assert.Contains("Updated", message.Body);
        Assert.Contains("Renews with 42 seats", message.Body);
        var row = await host.UseDatabaseAsync(db => db.NotificationOutbox.SingleAsync(n => n.Status == "typed_sent", Token));
        Assert.Equal(2, row.Attempts);
        var deferred = await host.UseDatabaseAsync(db => db.NotificationOutbox.SingleAsync(n => n.Status == "typed_waiting", Token));
        Assert.Null(deferred.DueAt);
        Assert.Equal(1, deferred.Attempts);
        await Settings(s => s.ReturnWindowReminders = true);
        await Plan();
        var resumed = Assert.Single(await Deliver());
        Assert.Contains("Return window", resumed.Body);
        Assert.DoesNotContain("Last day of term", resumed.Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_check_after_the_stored_instruction_makes_it_unknown_in_the_email(bool failed)
    {
        await Seed();
        await host.UseDatabaseAsync(async db =>
        {
            var item = await db.LicenseSubscriptions.SingleAsync(Token);
            var read = DateTimeOffset.UtcNow.AddHours(-2);
            item.EndOfTerm = new EndOfTermStored(
                new("change", SubscriptionDates.LocalDate(item.CommitmentEndAt!.Value), 42, read), failed ? read.AddHours(1) : null).ToJson();
            item.EndOfTermReadAt = read;
            return await db.SaveChangesAsync(Token);
        });
        await Plan();
        var body = Assert.Single(await Deliver()).Body;
        Assert.Equal(!failed, body.Contains("Renews with 42 seats"));
    }

    [Fact]
    public async Task Admin_dismisses_one_deadline_for_all_stages_and_can_restore_for_30_days()
    {
        var (user, item) = await Seed(8, true);
        var admin = await host.AddPartnerAsync();
        var other = await host.AddCustomerAsync();
        var path = $"{Path}/license-reminders/{user.Customer.Id}/{item}";
        await Plan();
        var list = await admin.GetFromJsonAsync<JsonElement[]>(path, Token);
        var id = Assert.Single(list!, n => !n.GetProperty("returnWindow").GetBoolean()).GetProperty("noticeId").GetGuid();
        var dismiss = new { noticeId = id, dismiss = true };
        var restore = new { noticeId = id, dismiss = false };
        foreach (var client in new[] { user.Client, await host.AddPartnerAsync("Partner.DeviceOperator"), await host.AddPartnerAsync("partner.admin") })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, dismiss, Token)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync(
            $"{Path}/license-reminders/{other.Customer.Id}/{item}", dismiss, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(path, dismiss, Token)).StatusCode);
        var remaining = Assert.Single(await Deliver());
        Assert.Contains("Return window", remaining.Body);
        Assert.DoesNotContain("Last day of term", remaining.Body);
        Assert.Equal("1 license deadline", remaining.Subject);
        var later = DateTimeOffset.UtcNow.AddDays(1);
        await Plan(later);
        Assert.False(await host.UseDatabaseAsync(db => db.LicenseNotices.AnyAsync(n => n.Stage == "7d", Token)));
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(path, restore, Token)).StatusCode);
        await Plan(later);
        Assert.True(await host.UseDatabaseAsync(db => db.LicenseNotices.AnyAsync(n => n.Stage == "7d", Token)));
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(path, dismiss, Token)).StatusCode);
        var expired = DateTimeOffset.UtcNow.AddDays(-31);
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.LicenseNotices.Where(n => n.DismissedAt != null)
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.DismissedAt, expired), Token)));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(path, restore, Token)).StatusCode);
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "notifications.restored" &&
            e.CustomerId == user.Customer.Id && e.UserId != null, Token)));
    }

    [Fact]
    public async Task Settings_are_opt_in_admin_only_validated_audited_and_preserved_by_older_clients()
    {
        var admin = await host.AddPartnerAsync();
        var initial = await admin.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.False(initial.GetProperty("renewalReminders").GetBoolean());
        Assert.False(initial.GetProperty("returnWindowReminders").GetBoolean());
        Assert.Equal(30, initial.GetProperty("renewalLeadDays").GetInt32());
        var settings = new { enabled = true, recipients = new[] { Staff }, host = "smtp.example.test", port = 587,
            security = "starttls", from = "mail@example.test", username = "" };
        var body = JsonSerializer.SerializeToNode(settings)!.AsObject();
        body["renewalReminders"] = true;
        body["returnWindowReminders"] = true;
        foreach (var days in new[] { 7, 61 })
        {
            body["renewalLeadDays"] = days;
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Path, body, Token)).StatusCode);
        }
        body["renewalLeadDays"] = 8;
        var wrong = await host.AddPartnerAsync("partner.admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await wrong.PostAsJsonAsync(Path, body, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(Path, body, Token)).StatusCode);
        var saved = await (await admin.PostAsJsonAsync(Path, settings, Token)).Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(8, saved.GetProperty("renewalLeadDays").GetInt32());
        Assert.True(saved.GetProperty("renewalReminders").GetBoolean());
        Assert.True(saved.GetProperty("returnWindowReminders").GetBoolean());
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.Action == "notifications.changed").ToListAsync(Token));
        Assert.Contains(events, e => e.Detail!.Contains("renewalLeadDays") && e.Detail.Contains("returnWindowReminders"));
        var sample = await admin.PostAsJsonAsync(Path + "/preview?sample=license",
            new { customerEnabled = false, brandName = "Example brand", brandColor = "", brandFooter = "" }, Token);
        var html = (await sample.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("html").GetString();
        Assert.Contains("Renews with 12 seats", html);
        Assert.Contains("Return window closes", html);
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(Token)));
    }

    private Task Sync(Guid id, string status) => host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id)
        .ExecuteUpdateAsync(set => set.SetProperty(c => c.LicensesLastSyncStatus, status), Token));

    [Theory]
    [InlineData("failed")]
    [InlineData("stale")]
    [InlineData("retry")]
    [InlineData("lead")]
    [InlineData("switch")]
    [InlineData("master")]
    public async Task Unsent_stage_recovers_on_a_later_plan(string change)
    {
        var (user, _) = await Seed(change == "lead" ? 25 : 0);
        await Plan();
        if (change == "retry")
        {
            Assert.Single(await Deliver(MailResult.TemporaryFailure));
            await host.UseDatabaseAsync(db => db.NotificationOutbox.ExecuteUpdateAsync(
                set => set.SetProperty(n => n.DueAt, DateTimeOffset.UtcNow.AddMinutes(-1)), Token));
        }
        if (change is "failed" or "retry") await Sync(user.Customer.Id, "failed");
        if (change == "stale")
            await host.UseDatabaseAsync(db => db.Customers.ExecuteUpdateAsync(
                set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, DateTimeOffset.UtcNow.AddDays(-3)), Token));
        if (change == "lead") await Settings(s => s.RenewalLeadDays = 10);
        if (change == "switch") await Settings(s => s.RenewalReminders = false);
        if (change == "master") await Settings(s => s.Enabled = false);
        Assert.Empty(await Deliver());
        var paused = await host.UseDatabaseAsync(db => db.NotificationOutbox.SingleAsync(Token));
        Assert.Equal("typed_waiting", paused.Status);
        Assert.Null(paused.DueAt);
        Assert.Null(paused.UserErrorReason);
        await Plan();
        Assert.Empty(await Deliver());
        await Sync(user.Customer.Id, "success");
        if (change == "stale")
            await host.UseDatabaseAsync(db => db.Customers.ExecuteUpdateAsync(
                set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, user.Customer.LicensesLastSyncSuccessAt), Token));
        await Settings(s => { s.RenewalLeadDays = 30; s.Enabled = s.RenewalReminders = true; });
        await Plan();
        Assert.Single(await Deliver());
        await Plan();
        Assert.Empty(await Deliver());
        var sent = await host.UseDatabaseAsync(db => db.NotificationOutbox.SingleAsync(n => n.Status == "typed_sent", Token));
        Assert.Equal(change == "retry" ? 2 : 1, sent.Attempts);
    }

    [Fact]
    public async Task Mixed_digest_defers_only_unverified_deadlines_for_recipients_still_waiting()
    {
        var (first, _) = await Seed(0);
        await Seed(0, currency: "USD");
        await Settings(s => s.Recipients = [Staff, "later@example.test", "also@example.test"]);
        await Plan();
        await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.Recipient != Staff)
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.DueAt, DateTimeOffset.UtcNow.AddHours(1)), Token));
        Assert.Equal("2 license deadlines", Assert.Single(await Deliver()).Subject);
        await Sync(first.Customer.Id, "failed");
        await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.Status == "typed_waiting")
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.DueAt, DateTimeOffset.UtcNow.AddMinutes(-1)), Token));
        var verified = await Deliver();
        Assert.Equal(2, verified.Count);
        Assert.All(verified, m => { Assert.Contains("Example USD", m.Body); Assert.DoesNotContain("Example EUR", m.Body); });
        await Sync(first.Customer.Id, "success");
        await Plan();
        var recovered = new Sender(MailResult.Accepted);
        await Deliver(capture: recovered);
        Assert.Equal(["also@example.test", "later@example.test"], recovered.Addresses.Order().ToArray());
        Assert.All(recovered.Messages, m => { Assert.Contains("Example EUR", m.Body); Assert.DoesNotContain("Example USD", m.Body); });
        Assert.True(await host.UseDatabaseAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "notifications.deferred", Token)));
    }

    private async Task<Guid> Defer(int days, string currency = "EUR", bool window = false)
    {
        var (user, _) = await Seed(days, window, currency);
        await Plan();
        await Sync(user.Customer.Id, "failed");
        Assert.Empty(await Deliver());
        return user.Customer.Id;
    }

    [Fact]
    public async Task Resume_releases_later_customer_before_planning_waits_on_the_first_and_survives_interruption()
    {
        await Seed();
        await Seed(currency: "USD");
        var ids = await host.UseDatabaseAsync(db => db.Customers.OrderBy(c => c.Id).Select(c => c.Id).ToArrayAsync(Token));
        await Sync(ids[0], "failed");
        await Plan();
        await Sync(ids[1], "failed");
        Assert.Empty(await Deliver());
        foreach (var id in ids) await Sync(id, "success");

        await host.UseDatabaseAsync(async recovery =>
        {
            await using var tx = await recovery.Database.BeginTransactionAsync(Token);
            await recovery.Database.ExecuteSqlAsync($"SELECT id FROM customers WHERE id = {ids[0]} FOR NO KEY UPDATE", Token);
            return await host.UseDatabaseAsync(async planner =>
            {
                await planner.Database.OpenConnectionAsync(Token);
                var pid = await planner.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(Token);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
                var job = new LicenseNoticeJob(planner, new AuditService(planner), Mail).RunAsync(stop.Token);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    while (!await recovery.Database.SqlQuery<bool>(
                        $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS \"Value\"").SingleAsync(timeout.Token))
                        await Task.Delay(20, timeout.Token);
                    // Access recovery must be able to take the next lock in customer order.
                    await recovery.Database.ExecuteSqlAsync($"SELECT id FROM customers WHERE id = {ids[1]} FOR NO KEY UPDATE NOWAIT", Token);
                    Assert.True(await recovery.NotificationOutbox.AnyAsync(n => n.DueAt != null, Token));
                    Assert.True(await recovery.AuditEvents.AnyAsync(e => e.Action == "notifications.resumed", Token));
                }
                finally
                {
                    await stop.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
                }
                return true;
            });
        });

        await Plan();
        var messages = await Deliver();
        Assert.Equal(2, messages.Count);
        Assert.Single(messages, m => m.Body.Contains("Example EUR"));
        Assert.Single(messages, m => m.Body.Contains("Example USD"));
        await Plan();
        Assert.Empty(await Deliver());
    }

    [Fact]
    public async Task Last_day_batch_resumes_before_an_older_25_day_batch()
    {
        var later = await Defer(25);
        var urgent = await Defer(0, "USD");
        await Sync(later, "success");
        await Sync(urgent, "success");
        await Plan();
        Assert.Contains("Example USD", Assert.Single(await Deliver()).Body);
        await Plan();
        Assert.Contains("Example EUR", Assert.Single(await Deliver()).Body);
    }

    [Fact]
    public async Task Unready_batch_waits_without_blocking_a_later_deadline()
    {
        var urgent = await Defer(0);
        var later = await Defer(7, "USD");
        await Sync(later, "success");
        await Plan();
        Assert.Contains("Example USD", Assert.Single(await Deliver()).Body);
        await Sync(urgent, "success");
        await Plan();
        Assert.Contains("Example EUR", Assert.Single(await Deliver()).Body);
    }

    [Fact]
    public async Task Expired_term_and_window_retire_even_if_inventory_stays_unavailable()
    {
        await Defer(0, window: true);
        Assert.Equal(2, await host.UseDatabaseAsync(db => db.LicenseNotices.CountAsync(Token)));
        await Plan(DateTimeOffset.UtcNow.AddDays(3));
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(Token)));
        Assert.Empty(await Deliver());
    }

    [Fact]
    public async Task History_explains_which_switch_stops_hourly_checks()
    {
        await Defer(0);
        var admin = await host.AddPartnerAsync();
        async Task<string?> Reason()
        {
            var history = await admin.GetFromJsonAsync<JsonElement>(Path, Token);
            var delivery = Assert.Single(history.GetProperty("requestDeliveries").EnumerateArray());
            Assert.Equal("waiting", delivery.GetProperty("status").GetString());
            return delivery.GetProperty("reason").GetString();
        }

        Assert.Contains("hourly", await Reason());
        await Settings(s => s.RenewalReminders = false);
        Assert.Equal("Waiting because license reminders are off for these deadlines.", await Reason());
        await Settings(s => s.ReturnWindowReminders = false);
        Assert.Equal("Waiting because license reminders are off for these deadlines.", await Reason());
        await Settings(s => s.Enabled = false);
        Assert.Equal("Waiting because staff notifications are off.", await Reason());
    }

    [Fact]
    public async Task Split_waits_for_an_unknown_smtp_outcome_so_a_retry_keeps_both_deadlines()
    {
        var (first, _) = await Seed(0);
        await Seed(0, currency: "USD");
        await Settings(s => s.Recipients = [Staff, "second@example.test"]);
        await Plan();
        List<NotificationMessage>? concurrent = null;
        var pending = new Sender(MailResult.TemporaryFailure, async () =>
        {
            await Sync(first.Customer.Id, "failed");
            concurrent = await Deliver();
            // Keep the second address out of the first worker's next iteration.
            await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.Status == "typed_waiting")
                .ExecuteUpdateAsync(set => set.SetProperty(n => n.DueAt, DateTimeOffset.UtcNow.AddHours(1)), Token));
        });
        Assert.Single(await Deliver(capture: pending));
        Assert.NotNull(concurrent);
        Assert.Empty(concurrent);
        await Sync(first.Customer.Id, "success");
        await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.Status == "typed_waiting")
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.DueAt, DateTimeOffset.UtcNow.AddMinutes(-1)), Token));
        await Plan();
        var retry = new Sender(MailResult.Accepted);
        await Deliver(capture: retry);
        Assert.Equal(["second@example.test", Staff], retry.Addresses.Order().ToArray());
        Assert.All(retry.Messages, m => Assert.Equal("2 license deadlines", m.Subject));
    }

    [Fact]
    public async Task Busy_customer_does_not_block_unrelated_mail()
    {
        var (user, _) = await Seed(0);
        await Plan();
        await host.UseDatabaseAsync(async db =>
        {
            db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch([Staff], Guid.NewGuid(), DateTimeOffset.UtcNow));
            return await db.SaveChangesAsync(Token);
        });
        await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM customers WHERE id = {user.Customer.Id} FOR NO KEY UPDATE", Token);
            var sending = Deliver();
            if (await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(4), Token)) != sending)
                await tx.RollbackAsync(Token);
            Assert.Equal("STYRIMP notification test", Assert.Single(await sending).Subject);
            return true;
        });
        Assert.Equal("1 license deadline", Assert.Single(await Deliver()).Subject);
    }

    [Fact]
    public async Task A_new_stage_supersedes_the_queued_stage_at_send_time()
    {
        await Seed(0);
        await Plan();
        // Simulate a 1-day digest still waiting at Vienna midnight, with the same occurrence.
        await host.UseDatabaseAsync(db => db.LicenseNotices.ExecuteUpdateAsync(set => set.SetProperty(n => n.Stage, "1d"), Token));
        Assert.Empty(await Deliver());
        await Plan();
        Assert.Single(await Deliver());
        Assert.True(await host.UseDatabaseAsync(db => db.LicenseNotices.AnyAsync(n => n.Stage == "0d", Token)));
    }

    [Fact]
    public async Task Overflow_stays_unrecorded_until_the_next_bounded_digest()
    {
        var (user, _) = await Seed(0);
        await host.UseDatabaseAsync(async db =>
        {
            for (var i = 0; i < LicenseNoticeDigest.Limit + 2; i++)
                db.LicenseSubscriptions.Add(new()
                {
                    Id = Guid.NewGuid(), CustomerId = user.Customer.Id, PartnerCenterSubscriptionId = $"item-{i:D2}",
                    FriendlyName = $"Line {i:D2}", Status = "active", LastSeenAt = user.Customer.LicensesLastSyncSuccessAt!.Value,
                    CommitmentEndAt = DateTimeOffset.UtcNow.AddDays(4)
                });
            return await db.SaveChangesAsync(Token);
        });
        await Plan();
        Assert.Equal(LicenseNoticeDigest.Limit, await host.UseDatabaseAsync(db => db.LicenseNotices.CountAsync(Token)));
        var first = Assert.Single(await Deliver());
        Assert.Contains("Office", first.Body);
        await Plan();
        var next = Assert.Single(await Deliver());
        Assert.Equal("3 license deadlines", next.Subject);
        for (var i = 0; i < LicenseNoticeDigest.Limit + 2; i++)
            Assert.NotEqual(first.Body.Contains($"Line {i:D2}"), next.Body.Contains($"Line {i:D2}"));
        await Plan();
        Assert.Empty(await Deliver());
    }
}

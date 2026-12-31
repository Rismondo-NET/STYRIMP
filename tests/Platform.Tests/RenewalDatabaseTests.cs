using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Platform.API.Services;
using Platform.API.Services.Certificates;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.Tests;

// Each test changes the schema, so each gets a database of its own. The order must not matter.
public sealed class RenewalMigrationTests : IAsyncLifetime
{
    private readonly DatabaseFactory host = new();
    public ValueTask InitializeAsync() => host.InitializeAsync();
    public ValueTask DisposeAsync() => host.DisposeAsync();
    private const string OldBaseline = "20260414214951_AddBaselineTables", Baseline = "20260416064336_AddBaselineTables";

    // Installations of April 2026 have both baselines in their history. 0.4.15 and 0.4.16 refused to update them.
    [Fact]
    public async Task Twice_recorded_baseline_updates_and_every_other_unknown_history_is_refused()
    {
        var token = TestContext.Current.CancellationToken;
        await using var isolated = new DatabaseFactory();
        await isolated.InitializeAsync();
        var customer = (await isolated.AddCustomerAsync()).Customer.Id;
        await isolated.UseDatabaseAsync(async db =>
        {
            var check = new DatabaseVersionCheck(db);
            async Task Is(bool expected, string sql)
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await db.Database.ExecuteSqlRawAsync(sql, token);
                Assert.Equal(expected, await check.CompatibleAsync());
                await tx.RollbackAsync(token);
            }
            string Add(string id) => $"""INSERT INTO "__EFMigrationsHistory" VALUES ('{id}','10');""";
            await db.GetService<IMigrator>().MigrateAsync("20261230050447_AddLicenseSeatObservations", token);
            await db.Database.ExecuteSqlRawAsync(Add(OldBaseline), token);
            for (var updated = false; ; updated = true)
            {
                Assert.True(await check.CompatibleAsync());
                await Is(false, Add("20991231235959_Future"));
                await Is(false, Add("20260414214951_addbaselinetables"));
                await Is(false, Add("20260414214952_AddBaselineTables"));
                await Is(false, $"""DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{Baseline}'""");
                if (updated) break;
                await db.Database.MigrateAsync(token);
                await db.Database.MigrateAsync(token);
            }
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(token));
            var history = (await db.Database.GetAppliedMigrationsAsync(token)).ToArray();
            Assert.Contains(OldBaseline, history);
            Assert.Equal(db.Database.GetMigrations().Count() + 1, history.Length);
            Assert.True(await db.Customers.AnyAsync(c => c.Id == customer, token));
            return 0;
        });
    }

    [Fact]
    public async Task Upgrade_keeps_old_rows_and_isolates_new_work_until_safe_downgrade()
    {
        var token = TestContext.Current.CancellationToken;
        var customer = (await host.AddCustomerAsync()).Customer.Id;
        await host.UseDatabaseAsync(async db =>
        {
            const string previous = "20261230050447_AddLicenseSeatObservations";
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous, token);
            var old = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO license_commerce_actions (id,customer_id,action_type,status,provider_write_attempted,created_at,updated_at)
                VALUES ({old},{customer},'buy','approved',false,now(),now());
                INSERT INTO notification_outbox (id,batch_id,request_id,recipient,status,attempts,created_at,updated_at,due_at)
                VALUES (gen_random_uuid(),{old},{old},'staff@example.test','waiting',0,now(),now(),now());
                """, token);
            await db.Database.MigrateAsync(token);
            var check = new DatabaseVersionCheck(db);
            Assert.True(await check.CompatibleAsync());
            await using (var tx = await db.Database.BeginTransactionAsync(token))
            {
                await db.Database.ExecuteSqlRawAsync("""INSERT INTO "__EFMigrationsHistory" VALUES ('future','10')""", token);
                Assert.False(await check.CompatibleAsync());
                await tx.RollbackAsync(token);
            }
            var id = Guid.NewGuid();
            db.LicenseCommerceActions.Add(new LicenseCommerceAction
            {
                Id = id, CustomerId = customer, PartnerCenterSubscriptionId = "Test", ActionType = "cancel",
                Status = "renewal_pending", RenewalDate = new(2031, 1, 1), RenewalSeats = 2,
                RenewalCommitmentStart = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(token);
            async Task Refused()
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(previous, token));
                Assert.Contains("Close open renewal requests", error.MessageText);
            }
            await Refused();
            var now = DateTimeOffset.UtcNow.AddMinutes(-1);
            db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(["staff@example.test"], Guid.NewGuid(), now, id,
                "renewal_reminder", "due"));
            db.NotificationOutbox.AddRange(NotificationDelivery.CreateBatch(["staff@example.test"], id, now, id, "renewal_request"));
            await db.SaveChangesAsync(token);
            foreach (var status in new[] { "renewal_pending", "renewal_approved" })
            {
                await db.Database.ExecuteSqlAsync($"UPDATE license_commerce_actions SET status={status} WHERE id={id}", token);
                var visible = await db.Database.SqlQuery<Guid>($"""
                    SELECT id AS "Value" FROM license_commerce_actions WHERE customer_id = {customer}
                    AND status IN ('pending_approval','blocked_provider_writes_disabled','pending_confirmation','draft','approved')
                    """).ToListAsync(token);
                Assert.Equal([old], visible);
                var due = await db.Database.SqlQuery<Guid>($"""
                    SELECT request_id AS "Value" FROM notification_outbox
                    WHERE due_at <= now() AND status IN ('waiting','sending')
                    AND (decision IS NULL OR (NOT false AND EXISTS (
                        SELECT FROM license_commerce_actions a JOIN customers c ON c.id = a.customer_id
                        WHERE a.id = notification_outbox.request_id AND NOT c.access_hold)))
                    ORDER BY due_at, id LIMIT 1 FOR UPDATE SKIP LOCKED
                    """).ToListAsync(token);
                Assert.Equal([old], due);
            }
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
                $"UPDATE license_commerce_actions SET status='approved' WHERE id={id}", token));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
                $"UPDATE notification_outbox SET status='waiting' WHERE request_id={id}", token));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO license_commerce_actions (id,customer_id,partner_center_subscription_id,action_type,status,
                    renewal_date,renewal_seats,renewal_commitment_start,provider_write_attempted,created_at,updated_at)
                VALUES (gen_random_uuid(),{customer},'TEST','cancel','renewal_pending',current_date,2,now(),false,now(),now())
                """, token));
            await db.Database.ExecuteSqlAsync($"""
                UPDATE license_commerce_actions SET status='executed' WHERE id={id};
                UPDATE notification_outbox SET status='typed_sent',due_at=NULL WHERE request_id={id} AND reminder IS NULL
                """, token);
            await Refused();
            await db.Database.ExecuteSqlAsync($"UPDATE notification_outbox SET status='typed_failed',due_at=NULL WHERE request_id={id} AND reminder IS NOT NULL", token);
            await migrator.MigrateAsync(previous, token);
            Assert.Equal(["sent","waiting"], await db.Database.SqlQuery<string>($"""
                SELECT status AS "Value" FROM notification_outbox WHERE request_id IN ({id},{old}) ORDER BY status
                """).ToArrayAsync(token));
            return true;
        });
    }
}

public sealed class RenewalDatabaseTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static DateOnly Today => SubscriptionDates.LocalDate(DateTimeOffset.UtcNow);
    private static string Path(Guid id) => $"/api/v1/customers/{id}/licenses/actions";
    private static object Request(DateOnly date) => new
    {
        actionType = "change_quantity", requestedQuantity = 4, partnerCenterSubscriptionId = "item",
        atRenewal = true, renewalDate = date
    };

    private async Task<SignedInCustomer> Seed(DateOnly date, string mode = "approval_required")
    {
        var user = await host.AddCustomerAsync(configure: c =>
        {
            c.LicensesCommerceMode = mode;
            c.LicensesLastSyncSuccessAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        });
        await host.UseDatabaseAsync(async db =>
        {
            var settings = await db.NotificationSettings.SingleAsync(Token);
            settings.Enabled = settings.CustomerEnabled = true;
            settings.Host = "smtp.example.test";
            settings.From = "mail@example.test";
            settings.Recipients = ["staff@example.test"];
            (await db.Users.SingleAsync(u => u.CustomerId == user.Customer.Id, Token)).ContactEmail = "customer@example.test";
            db.LicenseSubscriptions.Add(new LicenseSubscription
            {
                Id = Guid.NewGuid(), CustomerId = user.Customer.Id, PartnerCenterSubscriptionId = "item", Status = "active",
                Quantity = 10, AutoRenewEnabled = true, OfferId = "PRODUCT:0001:AVAILABILITY",
                TermDuration = "P1Y", BillingCycle = "Monthly", LastSeenAt = user.Customer.LicensesLastSyncSuccessAt!.Value,
                CommitmentEndAt = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RawPayload = JsonSerializer.Serialize(new { billingType = "license", commitmentStartDate = date.AddMonths(-12),
                    commitmentEndDate = date.AddDays(-1) })
            });
            return await db.SaveChangesAsync(Token);
        });
        return user;
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private Task RunAsync(TimeProvider? clock = null) => host.UseDatabaseAsync(async db =>
    {
        await new RenewalReminderJob(db, new AuditService(db), clock).RunAsync(Token);
        return true;
    });

    [Fact]
    public async Task Subscription_option_and_creation_agree_on_timing_and_immediate_conflicts()
    {
        var date = Today.AddDays(20);
        var user = await Seed(date);
        var id = user.Customer.Id;
        async Task<JsonElement> Option()
        {
            var rows = await user.Client.GetFromJsonAsync<JsonElement[]>($"/api/v1/customers/{id}/licenses/subscriptions", Token);
            return Assert.Single(rows!).GetProperty("renewalRequest");
        }
        var option = await Option();
        Assert.True(option.GetProperty("possible").GetBoolean());
        Assert.Equal(date.ToString("yyyy-MM-dd"), option.GetProperty("date").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsJsonAsync(Path(id), Request(date.AddDays(1)), Token)).StatusCode);
        Assert.True((await user.Client.PostAsJsonAsync(Path(id), new
        {
            actionType = "change_quantity", requestedSeatDelta = -1, partnerCenterSubscriptionId = "item"
        }, Token)).IsSuccessStatusCode);
        Assert.False((await Option()).GetProperty("possible").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsJsonAsync(Path(id), Request(date), Token)).StatusCode);
    }

    [Fact]
    public async Task Concurrent_creates_serialize_and_decisions_keep_typed_mail_and_order_counts()
    {
        var date = Today.AddDays(15);
        var user = await Seed(date);
        var id = user.Customer.Id;
        var partner = await host.AddPartnerAsync();
        var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => user.Client.PostAsJsonAsync(Path(id), Request(date), Token)));
        var created = Assert.Single(answers, r => r.IsSuccessStatusCode);
        Assert.Single(answers, r => r.StatusCode == HttpStatusCode.BadRequest);
        var json = await created.Content.ReadFromJsonAsync<JsonElement>(Token);
        var requestId = json.GetProperty("id").GetGuid();
        Assert.Equal("renewal_pending", json.GetProperty("status").GetString());
        Assert.Equal("waiting", json.GetProperty("renewal").GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsJsonAsync(Path(id),
            new { actionType = "cancel", partnerCenterSubscriptionId = "item" }, Token)).StatusCode);
        var url = $"/api/v1/admin/customers/{id}/licenses/actions/{requestId}/decision";
        var approval = await partner.PostAsJsonAsync(url, new { decision = "approve" }, Token);
        Assert.Equal("renewal_approved", (await approval.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("status").GetString());
        var page = await partner.GetFromJsonAsync<JsonElement>($"/api/v1/admin/requests/page?status=approved&requestId={requestId}", Token);
        Assert.Equal("approved", page.GetProperty("linked").GetProperty("renewal").GetProperty("state").GetString());
        Assert.Contains(date.ToString("yyyy-MM-dd"), await partner.GetStringAsync("/api/v1/admin/requests/export?columns=status", Token));
        Assert.True((await partner.PostAsJsonAsync(url, new { decision = "complete" }, Token)).IsSuccessStatusCode);
        var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == requestId, Token));
        Assert.Equal(new RenewalOffer("PRODUCT", "0001", "P1Y", "MONTHLY"), LicenseCommerceService.VerificationData(action, DateTimeOffset.UtcNow).Offer);
        var deliveries = await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.RequestId == requestId).ToArrayAsync(Token));
        Assert.Equal(3, deliveries.Length);
        Assert.All(deliveries, n => Assert.Equal("typed_waiting", n.Status));
        Assert.Equal(2, deliveries.Count(n => n.Kind == "renewal_decision"));
        var sender = await DeliverAsync();
        Assert.Equal(3, sender.Messages.Count(m => m.Body.Contains(requestId.ToString())));
        Assert.All(sender.Messages.Where(m => m.Body.Contains(requestId.ToString())), m =>
        {
            Assert.Contains(date.ToString("dd.MM.yyyy"), m.Body);
            Assert.Contains("Nothing changes at Microsoft", m.Body);
        });
    }

    [Fact]
    public async Task Stale_inventory_is_unconfirmed_but_actual_drift_survives_a_matching_read()
    {
        var date = Today.AddDays(21);
        var user = await Seed(date);
        var id = user.Customer.Id;
        var partner = await host.AddPartnerAsync();
        var created = await user.Client.PostAsJsonAsync(Path(id), Request(date), Token);
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var url = $"/api/v1/admin/customers/{id}/licenses/actions/{key}/decision";
        await host.UseDatabaseAsync(db => db.Customers.Where(c => c.Id == id).ExecuteUpdateAsync(
            set => set.SetProperty(c => c.LicensesLastSyncSuccessAt, DateTimeOffset.UtcNow.AddHours(-49)), Token));
        await RunAsync();
        var rows = await user.Client.GetFromJsonAsync<JsonElement[]>(Path(id), Token);
        Assert.Equal("unconfirmed", Assert.Single(rows!).GetProperty("renewal").GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await partner.PostAsJsonAsync(url, new { decision = "approve" }, Token)).StatusCode);
        var sub = await host.UseDatabaseAsync(db => db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == id, Token));
        foreach (var seats in new[] { 9, 10 })
        {
            host.PartnerCenter.Subscriptions[user.Customer.PartnerCenterId] = [new PartnerCenterSubscriptionResult
            {
                Id = "item", Quantity = seats, Status = "active", AutoRenewEnabled = true, OfferId = sub.OfferId, RawPayload = sub.RawPayload!
            }];
            Assert.True((await partner.PostAsync($"/api/v1/admin/customers/{id}/licenses/sync/run", null, Token)).IsSuccessStatusCode);
        }
        var action = await host.UseDatabaseAsync(db => db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token));
        Assert.Equal("seats", action.RenewalReviewReason);
        Assert.Equal(HttpStatusCode.BadRequest, (await partner.PostAsJsonAsync(url, new { decision = "approve" }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await partner.PostAsJsonAsync(url, new { decision = "complete" }, Token)).StatusCode);
        Assert.True((await partner.PostAsJsonAsync(url, new { decision = "complete", note = "Checked the scheduled total" }, Token)).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Turning_automatic_renewal_off_requires_review_only_for_seat_changes()
    {
        foreach (var type in new[] { "cancel", "change_quantity" })
        {
            var date = Today.AddDays(21);
            var user = await Seed(date, "self_service");
            var id = user.Customer.Id;
            var partner = await host.AddPartnerAsync();
            object request = type == "cancel"
                ? new { actionType = type, partnerCenterSubscriptionId = "item", atRenewal = true, renewalDate = date } : Request(date);
            var created = await user.Client.PostAsJsonAsync(Path(id), request, Token);
            Assert.True(created.IsSuccessStatusCode);
            var key = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
            var decision = $"/api/v1/admin/customers/{id}/licenses/actions/{key}/decision";
            // An unknown value confirms nothing.
            await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == id).ExecuteUpdateAsync(
                set => set.SetProperty(s => s.AutoRenewEnabled, (bool?)null), Token));
            Assert.Equal("unconfirmed", Assert.Single((await user.Client.GetFromJsonAsync<JsonElement[]>(Path(id), Token))!)
                .GetProperty("renewal").GetProperty("state").GetString());
            Assert.False((await partner.PostAsJsonAsync(decision, new { decision = "complete" }, Token)).IsSuccessStatusCode);
            await host.UseDatabaseAsync(db => db.LicenseSubscriptions.Where(s => s.CustomerId == id).ExecuteUpdateAsync(
                set => set.SetProperty(s => s.AutoRenewEnabled, false), Token));
            await RunAsync();
            var row = Assert.Single((await user.Client.GetFromJsonAsync<JsonElement[]>(Path(id), Token))!).GetProperty("renewal");
            Assert.Equal(type == "cancel" ? "approved" : "needs_review", row.GetProperty("state").GetString());
            Assert.Equal(type == "cancel" ? null : "disabled", await host.UseDatabaseAsync(db => db.LicenseCommerceActions.Where(a => a.Id == key)
                .Select(a => a.RenewalReviewReason).SingleAsync(Token)));
            var staff = (await partner.GetFromJsonAsync<JsonElement>($"/api/v1/admin/requests?requestId={key}", Token)).GetProperty("items")
                .EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == key);
            Assert.Equal(type != "cancel", staff.GetProperty("canDecide").GetBoolean());
            Assert.True(staff.GetProperty("canComplete").GetBoolean());
            var done = await partner.PostAsJsonAsync(decision, new { decision = "complete" }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, done.StatusCode);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_approval_sync_and_manual_confirmation_do_not_trigger_review(bool initialAutoRenew)
    {
        var date = Today.AddDays(21);
        var user = await Seed(date);
        var id = user.Customer.Id;
        var partner = await host.AddPartnerAsync();
        var providerId = Guid.NewGuid();
        var subscription = await host.UseDatabaseAsync(async db =>
        {
            var item = await db.LicenseSubscriptions.SingleAsync(s => s.CustomerId == id, Token);
            item.PartnerCenterSubscriptionId = providerId.ToString();
            item.AutoRenewEnabled = initialAutoRenew;
            await db.SaveChangesAsync(Token);
            return item;
        });
        if (!initialAutoRenew)
        {
            var rows = await user.Client.GetFromJsonAsync<JsonElement[]>($"/api/v1/customers/{id}/licenses/subscriptions", Token);
            var option = Assert.Single(rows!).GetProperty("renewalRequest");
            Assert.False(option.GetProperty("possible").GetBoolean());
            Assert.True(option.GetProperty("cancellationPossible").GetBoolean());
            var seats = new { actionType = "change_quantity", requestedQuantity = 4, partnerCenterSubscriptionId = providerId, atRenewal = true, renewalDate = date };
            Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsJsonAsync(Path(id), seats, Token)).StatusCode);
        }
        var cancel = new { actionType = "cancel", partnerCenterSubscriptionId = providerId, atRenewal = true, renewalDate = date };
        var created = await user.Client.PostAsJsonAsync(Path(id), cancel, Token);
        created.EnsureSuccessStatusCode();
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var decision = $"/api/v1/admin/customers/{id}/licenses/actions/{key}/decision";
        (await partner.PostAsJsonAsync(decision, new { decision = "approve" }, Token)).EnsureSuccessStatusCode();
        host.PartnerCenter.Subscriptions[user.Customer.PartnerCenterId] = [new PartnerCenterSubscriptionResult
        {
            Id = providerId.ToString(), Quantity = 10, Status = "active", AutoRenewEnabled = false,
            OfferId = subscription.OfferId, RawPayload = subscription.RawPayload!
        }];
        async Task Sync() => (await partner.PostAsync($"/api/v1/admin/customers/{id}/licenses/sync/run", null, Token)).EnsureSuccessStatusCode();
        await Sync();
        await RunAsync();
        var path = $"/api/v1/admin/requests/page?requestId={key}";
        var row = (await partner.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("linked");
        Assert.Equal("approved", row.GetProperty("renewal").GetProperty("state").GetString());
        Assert.True(row.GetProperty("renewal").GetProperty("confirmCancellation").GetBoolean());
        Assert.DoesNotContain("confirmCancellation", await user.Client.GetStringAsync(Path(id), Token));
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(n => n.RequestId == key && n.Reminder == "needs_review", Token)));
        Assert.Equal(HttpStatusCode.BadRequest, (await partner.PostAsJsonAsync(decision, new { decision = "complete" }, Token)).StatusCode);
        var done = await partner.PostAsJsonAsync(decision, new { decision = "complete", note = "Checked Cancel in Partner Center." }, Token);
        done.EnsureSuccessStatusCode();
        var completed = (await done.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("renewal");
        Assert.Equal("completed", completed.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, completed.GetProperty("reviewReason").ValueKind);
        Assert.False(completed.TryGetProperty("confirmCancellation", out _));
        await Sync();
        var end = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        host.PartnerCenter.SubscriptionDetailsById[(user.Customer.PartnerCenterId, providerId)] = () => new(null, new("cancel"), true, end);
        await host.UseDatabaseAsync(async db =>
        {
            await new LicenseVerificationJob(db, new AuditService(db), new(() => (IPartnerCenterAdapter)host.PartnerCenter),
                host.Factory.Services.GetRequiredService<InventoryRefresh>(), new Clock(DateTimeOffset.UtcNow.AddHours(27))).RunAsync(Token);
            return true;
        });
        var result = (await partner.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("linked");
        var check = result.GetProperty("verification");
        Assert.Equal("pending", check.GetProperty("state").GetString());
        Assert.True(check.GetProperty("matchesAtLastCheck").GetBoolean());
        Assert.True(check.GetProperty("readAt").GetDateTimeOffset() < end);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("renewal").GetProperty("reviewReason").ValueKind);
        var customer = (await user.Client.GetFromJsonAsync<JsonElement>(Path(id), Token))[0];
        Assert.False(customer.TryGetProperty("confirmedByMicrosoft", out _));
        Assert.False(customer.TryGetProperty("verification", out _));
    }

    [Theory]
    [InlineData("module")]
    [InlineData("sync")]
    [InlineData("suspension")]
    // A customer hides a service only in its own portal. The staff still have to handle the open renewal.
    [InlineData("hidden", true)]
    public async Task Only_eligible_customers_get_new_reminders(string skip, bool expected = false)
    {
        var date = Today.AddDays(9);
        var user = await Seed(date);
        var created = await user.Client.PostAsJsonAsync(Path(user.Customer.Id), Request(date), Token);
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        await host.UseDatabaseAsync(async db =>
        {
            var customer = await db.Customers.SingleAsync(c => c.Id == user.Customer.Id, Token);
            if (skip == "module") customer.AllowedModules = ["azure"];
            if (skip == "sync") customer.LicensesSyncEnabled = false;
            if (skip == "suspension") customer.Status = "suspended";
            if (skip == "hidden") customer.DisabledModules = ["licenses"];
            return await db.SaveChangesAsync(Token);
        });
        await RunAsync(new Clock(DateTimeOffset.UtcNow.AddDays(3)));
        var reminders = await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.RequestId == key && n.Reminder != null)
            .Select(n => new { n.Recipient, n.Reminder }).ToArrayAsync(Token));
        if (!expected) Assert.Empty(reminders);
        else
        {
            var reminder = Assert.Single(reminders);
            Assert.Equal("staff@example.test", reminder.Recipient);
            Assert.Equal("due_soon", reminder.Reminder);
        }
    }

    [Fact]
    public async Task A_request_in_use_does_not_hold_up_other_mail()
    {
        var keys = new List<Guid>();
        foreach (var _ in new[] { 1, 2 })
        {
            var user = await Seed(Today.AddDays(12));
            var created = await user.Client.PostAsJsonAsync(Path(user.Customer.Id), Request(Today.AddDays(12)), Token);
            keys.Add((await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid());
        }
        await host.UseDatabaseAsync(async db =>
        {
            await db.NotificationOutbox.Where(n => n.RequestId == keys[0]).ExecuteUpdateAsync(
                set => set.SetProperty(n => n.DueAt, DateTimeOffset.UtcNow.AddHours(-1)), Token);
            // More blocked mails than one run handles.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO notification_outbox(id,batch_id,request_id,recipient,status,attempts,created_at,updated_at,due_at,kind)
                SELECT gen_random_uuid(),{keys[0]},{keys[0]},'other' || n || '@example.test','typed_waiting',0,now(),now(),now()-interval '30 minutes','renewal_request'
                FROM generate_series(1,60) n
                """, Token);
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT FROM license_commerce_actions WHERE id = {keys[0]} FOR UPDATE", Token);
            var sender = await DeliverAsync();
            Assert.DoesNotContain(sender.Messages, m => m.Body.Contains(keys[0].ToString()));
            Assert.Contains(sender.Messages, m => m.Body.Contains(keys[1].ToString()));
            await tx.RollbackAsync(Token);
            return true;
        });
        Assert.Contains((await DeliverAsync()).Messages, m => m.Body.Contains(keys[0].ToString()));
    }

    [Fact]
    public async Task Could_not_complete_mail_keeps_the_renewal_date_without_instructions_to_schedule()
    {
        var date = Today.AddDays(12);
        var user = await Seed(date);
        var id = user.Customer.Id;
        var partner = await host.AddPartnerAsync();
        var created = await user.Client.PostAsJsonAsync(Path(id), Request(date), Token);
        var key = (await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var path = $"/api/v1/admin/customers/{id}/licenses/actions/{key}/decision";
        (await partner.PostAsJsonAsync(path, new { decision = "approve" }, Token)).EnsureSuccessStatusCode();
        (await partner.PostAsJsonAsync(path, new { decision = "reject", note = "Choose a different term." }, Token)).EnsureSuccessStatusCode();
        var sender = await DeliverAsync();
        var mail = Assert.Single(sender.Messages, m => m.Body.Contains(key.ToString()) && m.Subject.Contains("could not complete"));
        Assert.Contains(date.ToString("dd.MM.yyyy"), mail.Body);
        Assert.Contains("Choose a different term.", mail.Body);
        Assert.DoesNotContain("Nothing changes at Microsoft", mail.Body);
        Assert.DoesNotContain("rejected", mail.Body);
    }

    [Fact]
    public async Task Deleting_a_rejected_request_removes_its_mail()
    {
        var date = Today.AddDays(12);
        var user = await Seed(date);
        var id = user.Customer.Id;
        var partner = await host.AddPartnerAsync();
        var created = await user.Client.PostAsJsonAsync(Path(id), Request(date), Token);
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
        var path = $"/api/v1/admin/customers/{id}/licenses/actions/{key}";
        Assert.True((await partner.PostAsJsonAsync(path + "/decision", new { decision = "reject", note = "Duplicate" }, Token)).IsSuccessStatusCode);
        Assert.True(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(n => n.RequestId == key, Token)));
        Assert.True((await partner.DeleteAsync(path, Token)).IsSuccessStatusCode);
        Assert.False(await host.UseDatabaseAsync(db => db.NotificationOutbox.AnyAsync(n => n.RequestId == key, Token)));
    }

    private sealed class Sender(MailResult result) : INotificationSender
    {
        public List<NotificationMessage> Messages { get; } = [];
        public Task<MailResult> SendAsync(NotificationSettings settings, string recipient, NotificationMessage message, CancellationToken token)
        {
            Messages.Add(message);
            return Task.FromResult(result);
        }
    }

    private async Task<Sender> DeliverAsync(MailResult result = MailResult.Accepted)
    {
        var sender = new Sender(result);
        await host.UseDatabaseAsync(async db =>
        {
            var mail = new NotificationMail(NotificationTests.NewStore(), "https://console.example.test", true);
            await new NotificationJob(db, new AuditService(db), mail, sender,
                host.Factory.Services.GetRequiredService<GeneralSettingsExchange>(),
                host.Factory.Services.GetRequiredService<CertificateExchange>(), new ConfigurationManager()).RunAsync(Token);
            return true;
        });
        return sender;
    }

    [Fact]
    public async Task Hourly_runs_record_each_Vienna_stage_once_across_the_short_day()
    {
        var date = new DateOnly(2027, 3, 29);
        var user = await Seed(date);
        var id = user.Customer.Id;
        var key = Guid.NewGuid();
        await host.UseDatabaseAsync(async db =>
        {
            db.LicenseCommerceActions.Add(new LicenseCommerceAction
            {
                Id = key, CustomerId = id, PartnerCenterSubscriptionId = "item", ActionType = "cancel",
                Status = "renewal_pending", RenewalDate = date, RenewalSeats = 10,
                RenewalCommitmentStart = DateTimeOffset.Parse("2026-03-29T00:00:00Z")
            });
            return await db.SaveChangesAsync(Token);
        });
        foreach (var instant in new[] { "2027-03-21T23:00:00Z", "2027-03-27T23:00:00Z", "2027-03-28T22:00:00Z", "2027-03-29T22:00:00Z" })
        {
            var clock = new Clock(DateTimeOffset.Parse(instant));
            await RunAsync(clock);
            await RunAsync(clock);
        }
        var stages = await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.RequestId == key)
            .OrderBy(n => n.CreatedAt).Select(n => n.Reminder).ToArrayAsync(Token));
        Assert.Equal(["due_soon", "last_day", "due", "needs_review"], stages);
    }

    [Theory]
    [InlineData("module")]
    [InlineData("close")]
    [InlineData("disable")]
    [InlineData("late")]
    public async Task Reminder_retry_rechecks_current_stage_and_settings(string change)
    {
        var date = Today.AddDays(2);
        var user = await Seed(date, "self_service");
        var id = user.Customer.Id;
        var partner = await host.AddPartnerAsync();
        var created = await partner.PostAsJsonAsync($"/api/v1/admin/customers/{id}/licenses/actions", Request(date), Token);
        var json = await created.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("renewal_approved", json.GetProperty("status").GetString());
        var key = json.GetProperty("id").GetGuid();
        var attention = await partner.GetFromJsonAsync<JsonElement>("/api/v1/admin/attention", Token);
        var counts = attention.GetProperty("customers").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == id).GetProperty("licenses");
        Assert.Equal(1, counts.GetProperty("renewals").GetProperty("dueSoon").GetInt32());
        Assert.Equal(0, counts.GetProperty("renewals").GetProperty("needsReview").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, counts.GetProperty("renewals").GetProperty("nextDate").ValueKind);
        Assert.Equal(0, counts.GetProperty("toOrder").GetInt32());
        await Task.WhenAll(RunAsync(), RunAsync());
        var sender = await DeliverAsync(MailResult.TemporaryFailure);
        Assert.Single(sender.Messages, m => m.Body.Contains(key.ToString()));
        await host.UseDatabaseAsync(async db =>
        {
            var mail = await db.NotificationOutbox.SingleAsync(x => x.RequestId == key, Token);
            Assert.Equal("typed_waiting", mail.Status);
            Assert.Equal("due_soon", mail.Reminder);
            mail.DueAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            if (change == "module") (await db.Customers.SingleAsync(c => c.Id == id, Token)).AllowedModules = ["azure"];
            else if (change == "disable") (await db.NotificationSettings.SingleAsync(Token)).Enabled = false;
            else
            {
                var row = await db.LicenseCommerceActions.SingleAsync(a => a.Id == key, Token);
                if (change == "close") row.Status = "executed";
                else row.RenewalDate = Today.AddDays(1);
            }
            return await db.SaveChangesAsync(Token);
        });
        Assert.DoesNotContain((await DeliverAsync()).Messages, m => m.Body.Contains(key.ToString()));
        Assert.Equal("typed_failed", await host.UseDatabaseAsync(db => db.NotificationOutbox.Where(n => n.RequestId == key)
            .Select(n => n.Status).SingleAsync(Token)));
    }
}

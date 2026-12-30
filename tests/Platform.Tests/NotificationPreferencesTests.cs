using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;

namespace Platform.Tests;

public sealed class NotificationPreferencesTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Path = "/api/v1/attention/silenced";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_in_refreshes_only_the_email_claim_and_customer_details_expose_availability_only()
    {
        var customer = await host.AddCustomerAsync();
        var admin = await host.AddPartnerAsync();
        var oid = Guid.NewGuid().ToString();
        using var client = host.CreateClient(oid, DatabaseFactory.Partner, "Partner.Admin");
        client.DefaultRequestHeaders.Add("Test-Login", "staff-login@example.test");
        async Task<User> Sync(string? address, bool mapped = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/sync-login");
            if (address != null) request.Headers.Add(mapped ? "Test-Mapped-Email" : "Test-Email", address);
            (await client.SendAsync(request, Token)).EnsureSuccessStatusCode();
            var user = await host.UseDatabaseAsync(db => db.Users.SingleAsync(u => u.EntraOid == oid, Token));
            Assert.Equal("staff-login@example.test", user.Email);
            return user;
        }
        var created = await Sync(" first@example.test ");
        Assert.Equal("first@example.test", created.ContactEmail);
        Assert.Equal("new@example.test", (await Sync("new@example.test", true)).ContactEmail);
        await host.UseDatabaseAsync(db => db.Users.Where(u => u.CustomerId == customer.Customer.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.ContactEmail, "new@example.test"), Token));
        var details = await admin.GetFromJsonAsync<JsonElement>($"/api/admin/customers/{customer.Customer.Id}", Token);
        var person = Assert.Single(details.GetProperty("users").EnumerateArray());
        Assert.True(person.GetProperty("hasContactEmail").GetBoolean());
        Assert.DoesNotContain("new@example.test", details.GetRawText());
        Assert.Null((await Sync(null)).ContactEmail);
        Assert.Null((await Sync(new string('x', 255))).ContactEmail);
        Assert.Null((await Sync("name\t@example.test")).ContactEmail);
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == created.Id).ToListAsync(Token));
        Assert.Single(events, e => e.Action == "user.provisioned");
        Assert.Equal(2, events.Count(e => e.Action == "user.updated"));
        Assert.All(events, e => Assert.DoesNotContain("@", e.Detail));
    }

    [Fact]
    public async Task Same_customer_users_have_private_silences_shared_across_clients_and_audited_outside_customer_activity()
    {
        var customer = await host.AddCustomerAsync("Customer.Viewer");
        var first = customer.Client;
        using var second = await host.AddPortalUserAsync(customer.Customer, "Customer.Admin");
        using var otherDevice = host.Factory.CreateClient();
        otherDevice.DefaultRequestHeaders.Authorization = first.DefaultRequestHeaders.Authorization;
        const string alertId = "customer:requests:2:1234";
        var saved = await first.PutAsJsonAsync(Path, new { alertId, until = (DateTimeOffset?)null }, Token);
        saved.EnsureSuccessStatusCode();
        Assert.True(saved.Headers.CacheControl?.NoStore);
        Assert.Contains(alertId, await otherDevice.GetStringAsync(Path, Token));
        Assert.Equal("[]", await second.GetStringAsync(Path, Token));
        var until = DateTimeOffset.UtcNow.AddDays(1);
        (await second.PutAsJsonAsync(Path, new { alertId, until }, Token)).EnsureSuccessStatusCode();
        // Browser imports never overwrite a newer choice on the server.
        (await second.PutAsJsonAsync(Path, new[] { new { alertId, until = (DateTimeOffset?)null } }, Token)).EnsureSuccessStatusCode();
        var own = await second.GetFromJsonAsync<JsonElement>(Path, Token);
        Assert.Equal(until.ToUnixTimeMilliseconds(), Assert.Single(own.EnumerateArray()).GetProperty("until").GetDateTimeOffset().ToUnixTimeMilliseconds());
        using var delete = new HttpRequestMessage(HttpMethod.Delete, Path) { Content = JsonContent.Create(new { alertId }) };
        (await otherDevice.SendAsync(delete, Token)).EnsureSuccessStatusCode();
        Assert.Equal("[]", await first.GetStringAsync(Path, Token));
        Assert.Contains(alertId, await second.GetStringAsync(Path, Token));
        var activity = await first.GetStringAsync($"/api/v1/customers/{customer.Customer.Id}/activity", Token);
        Assert.DoesNotContain("personal alert", activity);
        Assert.DoesNotContain(alertId, activity);
        var events = await host.UseDatabaseAsync(db => db.AuditEvents.Where(x => x.CustomerId == customer.Customer.Id &&
            x.Action.StartsWith("attention.")).ToListAsync(Token));
        Assert.Contains(events, e => e.Action == "attention.silenced");
        Assert.Single(events, e => e.Action == "attention.restored");
        Assert.Equal(2, events.Select(e => e.UserId).Distinct().Count());
    }

    [Fact]
    public async Task All_alert_roles_can_write_but_unknown_roles_and_invalid_preferences_are_refused()
    {
        foreach (var role in Platform.Core.Models.CustomerRoles.All.Append("Partner.DeviceOperator").Append("Partner.Admin"))
        {
            var client = role.StartsWith("Partner.") ? await host.AddPartnerAsync(role) : (await host.AddCustomerAsync(role)).Client;
            (await client.PutAsJsonAsync(Path, new { alertId = "c:sync:old:2026-01-01T10:00:00+00:00", until = DateTimeOffset.UtcNow.AddDays(7).AddMinutes(5) }, Token)).EnsureSuccessStatusCode();
            Assert.Single((await client.GetFromJsonAsync<JsonElement>(Path, Token)).EnumerateArray());
        }
        var unknown = (await host.AddCustomerAsync("Customer.Unknown")).Client;
        Assert.Equal(HttpStatusCode.Forbidden, (await unknown.GetAsync(Path, Token)).StatusCode);
        var user = await host.AddPartnerAsync();
        foreach (var value in new object[] { new { alertId = "" }, new { alertId = "bad/id" }, new { alertId = "\nbad" },
            new { alertId = new string('a', 513) }, new { alertId = "id", userId = Guid.NewGuid() },
            new { alertId = "id", until = DateTimeOffset.UtcNow.AddDays(8) }, new { alertId = "id", until = DateTimeOffset.UtcNow.AddMinutes(-1) },
            Enumerable.Range(1, 201).Select(i => new { alertId = $"test:{i}" }) })
            Assert.Equal(HttpStatusCode.BadRequest, (await user.PutAsJsonAsync(Path, value, Token)).StatusCode);
        Assert.Equal("[]", await user.GetStringAsync(Path, Token));
    }

    [Fact]
    public async Task Writes_prune_expired_then_oldest_under_concurrency_and_roll_back_on_audit_failure()
    {
        var customer = await host.AddCustomerAsync();
        var client = customer.Client;
        var id = (await client.GetFromJsonAsync<JsonElement>("/api/me", Token)).GetProperty("userId").GetGuid();
        await host.UseDatabaseAsync(db =>
        {
            var now = DateTimeOffset.UtcNow;
            db.SilencedAlerts.AddRange(Enumerable.Range(1, 200).Select(i => new SilencedAlert
            {
                UserId = id, AlertId = $"old:{i}", CreatedAt = now.AddMinutes(i - 201),
                Until = i == 200 ? now.AddSeconds(-1) : null
            }));
            return db.SaveChangesAsync(Token);
        });
        Assert.Equal(199, (await client.GetFromJsonAsync<JsonElement>(Path, Token)).GetArrayLength());
        var results = await Task.WhenAll(new[] { "new:a", "new:b" }.Select(alertId => client.PutAsJsonAsync(Path, new { alertId }, Token)));
        Assert.All(results, r => r.EnsureSuccessStatusCode());
        var rows = await host.UseDatabaseAsync(db => db.SilencedAlerts.Where(x => x.UserId == id).Select(x => x.AlertId).ToListAsync(Token));
        Assert.Equal(200, rows.Count);
        Assert.DoesNotContain("old:1", rows);
        Assert.DoesNotContain("old:200", rows);
        Assert.Contains("new:a", rows);
        Assert.Contains("new:b", rows);
        await host.RejectAuditEventsAsync(customer.Customer.Id);
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.PutAsJsonAsync(Path, new { alertId = "rollback" }, Token)).StatusCode);
        Assert.DoesNotContain("rollback", await client.GetStringAsync(Path, Token));
    }
}

public sealed class NotificationLogoTests
{
    [Fact]
    public void A_logo_written_by_the_browser_canvas_is_accepted() => Assert.True(NotificationLogo.IsValid(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAABgAAAAICAYAAADjoT9jAAACSklEQVR4AWxRbUiTURR+7tVXpVBzRQuMRjrNij6wb1ZQhBSFLAixD2tprG9ZiGhRfyIC+xH+CArDKBB/BIaRuYxFkWXLoIwioxD7gNmWa8vQtrX2vp1zN/954X2fc5773Ofcc67UGl7/y2t8MZFf/yhcVO8OLKvr+Garaxsqc10b3OG6PLCntqnfWXuu13W88eGZYy73hcPOzuYj+2+1HNrZ1u7c3tp5cNMVT42t+Wn18otvHAvPf3JYzvr2zWn4uTfn5N8q7aiEEDAMAxAABQDnOsAIqACKRwokCY0UTxwgSKVDAgoJFHJOgeIhhEh6EMIABO2qomqbCTYFQMCHlICFSC4ppaKl0oP+nCc4oJg0BolPbyvI2rrEnFlozk4nSwghaCd1U0VQyjen4iAssZXlzy5emgeS6bqujHRVhnSEEmncEvEGSCOQm6WJNdZZ2ozpGeJEealpc2lhtsO+3rxh9eK8A1X2Akf17gXllRXWLZW7itfZK6ymufNy56/daFlRc2rVzJKVJr6KJDukFuecSnIHj2MsGjf6h4LxuG5Ap29aVoaUQohFRZacwI/RPyMj/vFgIDChZWamJ2KxhJFIJKSmpUV/Bcej4UBEkvFkB2zOOTXCNQDyQZN7ONrzLhB7+yUUv9o9ELrbNzh2406fv6W9++t9z3O/p+exz/vk2fff4VD05YN7n70dNz96r1969f5264fIqC+SNFW2ZDrFG4BmSa1AEtKIwUXVEMEEwEBPhd6urmGwgAkaLwO1DLae7IDPydQb/AcAAP//M9eFaAAAAAZJREFUAwDEgu+HB8YkcQAAAABJRU5ErkJggg==")));

    [Fact]
    public void Png_must_be_bounded_and_complete_with_valid_chunks_and_no_trailer()
    {
        var logo = NotificationHtml.Logo;
        Assert.True(NotificationLogo.IsValid(logo));
        Assert.False(NotificationLogo.IsValid([]));
        Assert.False(NotificationLogo.IsValid(new byte[256 * 1024 + 1]));
        Assert.False(NotificationLogo.IsValid(logo[..^1]));
        Assert.False(NotificationLogo.IsValid(logo[..^12]));
        Assert.False(NotificationLogo.IsValid([.. logo, 0]));
        Assert.False(NotificationLogo.IsValid("<svg/>"u8));
        foreach (var offset in new[] { 0, 12, 24, 33, logo.Length - 1 })
        {
            var invalid = logo.ToArray();
            invalid[offset] ^= 1;
            Assert.False(NotificationLogo.IsValid(invalid));
        }
        foreach (var (offset, number) in new[] { (8, 12), (16, 0), (16, 1201), (20, 401), (33, int.MaxValue) })
        {
            var invalid = logo.ToArray();
            BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(offset), number);
            Assert.False(NotificationLogo.IsValid(invalid));
        }
    }

    [Theory]
    [InlineData("#ffffff", "#000000")]
    [InlineData("#000000", "#ffffff")]
    [InlineData("#767676", "#ffffff")]
    [InlineData("#777777", "#000000")]
    public void Text_meets_contrast_at_the_cutoff(string background, string foreground) =>
        Assert.Equal(foreground, NotificationBrand.From(new() { BrandColor = background }).Foreground);
}

public sealed class NotificationMigrationTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    [Fact]
    public async Task Existing_request_and_test_batches_survive_the_upgrade_without_a_backfill()
    {
        var token = TestContext.Current.CancellationToken;
        var customer = await host.AddCustomerAsync();
        await host.UseDatabaseAsync(async db =>
        {
            var action = new LicenseCommerceAction
            {
                Id = Guid.NewGuid(), CustomerId = customer.Customer.Id, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            };
            db.LicenseCommerceActions.Add(action);
            await db.SaveChangesAsync(token);
            await db.Database.MigrateAsync("20261228021338_AddApiCredentialScope", token);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE notification_settings SET enabled = true, recipients = ARRAY['staff@example.test'];
                INSERT INTO notification_outbox (id, batch_id, request_id, recipient, status, attempts, created_at, updated_at)
                VALUES ({Guid.NewGuid()}, {action.Id}, {action.Id}, 'staff@example.test', 'waiting', 0, now(), now()),
                       ({Guid.NewGuid()}, {Guid.NewGuid()}, NULL, 'staff@example.test', 'sent', 1, now(), now())
                """, token);
            await db.Database.MigrateAsync(token);
            var rows = await db.NotificationOutbox.ToListAsync(token);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Assert.Null(row.Decision));
            Assert.Contains(rows, row => row.Status == "waiting" && row.RequestId == action.Id && row.BatchId == action.Id);
            Assert.Contains(rows, row => row.Status == "sent" && row.RequestId == null);
            var settings = await db.NotificationSettings.SingleAsync(token);
            Assert.True(settings.Enabled);
            Assert.Equal("staff@example.test", Assert.Single(settings.Recipients));
            Assert.False(settings.CustomerEnabled);
            Assert.Empty(settings.BrandName);
            Assert.Null(settings.BrandLogo);
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(
                "UPDATE notification_outbox SET decision = 'approved'", token));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(
                "UPDATE notification_settings SET brand_color = 'red'", token));
            return true;
        });
    }
}

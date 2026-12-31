using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Routes;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class WebhookTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Path = "/api/v1/admin/webhooks";
    private const string Address = "https://desk.example.test/private-path?key=private-value";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly WebhookStore store = new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    private readonly Fake receiver = new();

    private sealed record Post(string Id, string Time, string Signature, string Body, Uri To);

    private sealed class Fake : HttpMessageHandler, IHttpClientFactory
    {
        public ConcurrentQueue<Post> Posts { get; } = new();
        public HttpStatusCode Status = HttpStatusCode.Accepted;
        public TimeSpan? RetryAfter;
        public string? Fails;
        public Task Answer = Task.Delay(20);
        public Exception? Throws;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string Header(string key) => request.Headers.GetValues(key).Single();
            Posts.Enqueue(new(Header("webhook-id"), Header("webhook-timestamp"), Header("webhook-signature"),
                await request.Content!.ReadAsStringAsync(token), request.RequestUri!));
            await Answer.WaitAsync(token);
            if (Throws != null) throw Throws;
            var failed = Fails != null && Posts.Any(p => p.Id == Header("webhook-id") && p.Body.Contains(Fails));
            var response = new HttpResponseMessage(failed ? HttpStatusCode.InternalServerError : Status) { Content = new StringContent("private-response") };
            if (RetryAfter is { } delay) response.Headers.RetryAfter = new(delay);
            return response;
        }
    }

    private WebhookJob Job => new(host.Factory.Services.GetRequiredService<IServiceScopeFactory>(), new(receiver, store));

    private WebApplicationFactory<Program> App() => host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
    {
        s.AddSingleton(store);
        s.AddHttpClient("Webhooks").ConfigurePrimaryHttpMessageHandler(() => receiver);
    }));

    private async Task<HttpClient> Admin(WebApplicationFactory<Program> app)
    {
        var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        return api;
    }

    /// <summary>Sends a change with the version the administrator sees.</summary>
    private async Task<HttpResponseMessage> Change(HttpClient api, Guid id, string operation, object? settings = null)
    {
        var body = JsonSerializer.SerializeToNode(settings ?? new { }, JsonSerializerOptions.Web)!.AsObject();
        body["updatedAt"] = await host.UseDatabaseAsync(db => db.Webhooks.Where(h => h.Id == id).Select(h => h.UpdatedAt).SingleAsync(Token));
        return await api.PostAsJsonAsync($"{Path}/{id}/{operation}", body, Token);
    }

    private async Task<Webhook> Add(string address = Address)
    {
        var customer = await host.AddCustomerAsync();
        var hook = new Webhook { CustomerId = customer.Customer.Id, Areas = ["devices"], Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        store.SetAddress(hook, new Uri(address));
        store.Rotate(hook);
        await host.UseDatabaseAsync(db => { db.Add(hook); return db.SaveChangesAsync(Token); });
        return hook;
    }

    private Task Emit(Guid? customer, string action = "autopilot.batch.created") => host.UseDatabaseAsync(async db =>
    {
        await new AuditService(db).WriteAsync(customer, null, action, "batch", Guid.NewGuid(), "success",
            new { detail = "private-detail" }, Token);
        return true;
    });

    [Fact]
    public void Destination_and_retry_limits()
    {
        foreach (var url in new[] { "https://127.0.0.1", "https://[::1]", "https://169.254.4.2", "https://0.0.0.0",
            "https://user@desk.example.test", Address + "#fragment", "http://desk.example.test", Address + new string('a', 2048) })
            Assert.Null(WebhookSender.Address(url));
        Assert.NotNull(WebhookSender.Address("https://10." + "1.1.1/test?key=one"));
        using var handler = FlytimpClient.Handler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Equal([1, 5, 15, 60, 180, 360, 360], Enumerable.Range(1, 7).Select(i => (int)WebhookJob.Delay(i, null).TotalMinutes));
        Assert.Equal(TimeSpan.FromMinutes(9), WebhookJob.Delay(1, TimeSpan.FromMinutes(9)));
        Assert.Equal(TimeSpan.FromHours(6), WebhookJob.Delay(1, TimeSpan.FromDays(2)));
    }

    [Fact]
    public async Task Outbox_rolls_back_with_audit_and_filters_customer_and_audience()
    {
        var hook = await Add();
        await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await new AuditService(db).WriteAsync(hook.CustomerId, null, "autopilot.batch.created", "batch", null, "success", new { }, Token);
            Assert.True(await db.WebhookDeliveries.AnyAsync(d => d.WebhookId == hook.Id, Token));
            await tx.RollbackAsync(Token);
            return true;
        });
        await Emit((await host.AddCustomerAsync()).Customer.Id);
        await Emit(hook.CustomerId, "user.updated");
        await Emit(hook.CustomerId, "notifications.changed");
        await Emit(hook.CustomerId, "unknown");
        Assert.False(await host.UseDatabaseAsync(db => db.WebhookDeliveries.AnyAsync(d => d.WebhookId == hook.Id, Token)));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("suspended")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("scope")]
    public async Task Pending_work_loses_access_permanently(string reason)
    {
        var hook = await Add();
        await Emit(hook.CustomerId);
        await host.UseDatabaseAsync(async db =>
        {
            db.Attach(hook);
            switch (reason)
            {
                case "expired": hook.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1); break;
                case "suspended": (await db.Customers.SingleAsync(c => c.Id == hook.CustomerId, Token)).Status = "suspended"; break;
                case "disabled": hook.Enabled = false; break;
                case "deleted": db.Remove(hook); break;
                case "scope": hook.Areas = ["licenses"]; break;
            }
            return await db.SaveChangesAsync(Token);
        });
        await Job.RunAsync(Token);
        Assert.Empty(receiver.Posts);
        Assert.False(await host.UseDatabaseAsync(db => db.WebhookDeliveries.AnyAsync(d => d.WebhookId == hook.Id, Token)));
    }

    [Fact]
    public async Task Crash_after_acceptance_repeats_same_signed_id_and_parallel_workers_do_not_duplicate()
    {
        var hook = await Add();
        await Emit(hook.CustomerId);
        await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE webhook_deliveries ADD CONSTRAINT simulate_crash CHECK (delivered_at IS NULL) NOT VALID", Token));
        try { await Assert.ThrowsAnyAsync<DbUpdateException>(() => Job.RunAsync(Token)); }
        finally
        {
            await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE webhook_deliveries DROP CONSTRAINT simulate_crash", Token));
        }
        await Task.WhenAll(Job.RunAsync(Token), Job.RunAsync(Token));
        var posts = receiver.Posts.ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Id, posts[1].Id);
        Assert.Equal(posts[0].Body, posts[1].Body);
        Assert.DoesNotContain("private", posts[0].Body);
        Assert.Equal(hook.CustomerId, JsonDocument.Parse(posts[0].Body).RootElement.GetProperty("customerId").GetGuid());
    }

    [Fact]
    public async Task Gone_disables_and_discards_other_waiting_events()
    {
        var hook = await Add();
        await Emit(hook.CustomerId);
        await Emit(hook.CustomerId);
        receiver.Status = HttpStatusCode.Gone;
        await Job.RunAsync(Token);
        Assert.Single(receiver.Posts);
        Assert.False(await host.UseDatabaseAsync(db => db.Webhooks.AnyAsync(h => h.Id == hook.Id && h.Enabled, Token)));
        var row = await host.UseDatabaseAsync(db => db.WebhookDeliveries.SingleAsync(d => d.WebhookId == hook.Id, Token));
        Assert.NotNull(row.FailedAt);
        Assert.DoesNotContain("private", row.LastError);
    }

    [Theory]
    [InlineData("success", "{}", "success")]
    [InlineData("requested", "{\"total\":3}", "requested")]
    [InlineData("partial", "{}", "failure")]
    [InlineData("failure", "{\"outcome\":\"not_sent\"}", "failure")]
    [InlineData("failure", "{\"total\":3,\"outcome\":\"unconfirmed\"}", "unknown")]
    [InlineData("failure", "{\"results\":[{\"Status\":\"success\"},{\"Status\":\"unconfirmed\"}]}", "unknown")]
    [InlineData("failure", "{\"results\":[{\"Status\":\"failed\"}]}", "failure")]
    [InlineData("failure", "{\"Row\":2,\"Step\":\"unconfirmed\",\"Restoring\":false}", "unknown")]
    [InlineData("failure", "{\"Row\":3,\"Step\":\"skipped\",\"Restoring\":false}", "failure")]
    [InlineData("failure", "{\"Succeeded\":1,\"Failed\":2,\"unknown\":1}", "unknown")]
    [InlineData("failure", "{\"Succeeded\":1,\"Failed\":2,\"unknown\":0}", "failure")]
    [InlineData("unexpected", null, "unknown")]
    public void Unconfirmed_changes_are_reported_as_unknown(string recorded, string? detail, string sent) =>
        Assert.Equal(sent, WebhookSender.Result(new AuditEvent { Result = recorded, Detail = detail }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_event_recorded_next_to_a_suspension_is_not_sent_after_reactivation(bool eventFirst)
    {
        var hook = await Add();
        async Task Status(PlatformDbContext db, string value, string action)
        {
            await db.Customers.Where(c => c.Id == hook.CustomerId).ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, value), Token);
            await new AuditService(db).WriteAsync(hook.CustomerId, null, action, "customer", hook.CustomerId, "success", new { }, Token);
        }
        Task Suspend() => host.UseDatabaseAsync(async db => { await Status(db, "suspended", "customer.suspended"); return true; });
        await host.UseDatabaseAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            if (eventFirst)
            {
                await new AuditService(db).WriteAsync(hook.CustomerId, null, "autopilot.batch.created", "batch", null, "success", new { }, Token);
                await Suspend().WaitAsync(TimeSpan.FromSeconds(60), Token);
            }
            else
            {
                // The later event still sees an active customer because the suspension is not committed.
                await Status(db, "suspended", "customer.suspended");
                await Emit(hook.CustomerId).WaitAsync(TimeSpan.FromSeconds(60), Token);
            }
            await tx.CommitAsync(Token);
            return true;
        });
        Assert.True(await host.UseDatabaseAsync(db => db.WebhookDeliveries.AnyAsync(d => d.WebhookId == hook.Id, Token)));
        await host.UseDatabaseAsync(async db => { await Status(db, "active", "customer.reactivated"); return true; });
        await Job.RunAsync(Token);
        Assert.DoesNotContain(receiver.Posts, p => p.Body.Contains("autopilot.batch.created"));
        await Emit(hook.CustomerId);
        await Job.RunAsync(Token);
        Assert.Single(receiver.Posts, p => p.Body.Contains("autopilot.batch.created"));
    }

    [Theory]
    [InlineData("address")]
    [InlineData("area")]
    public async Task An_event_recorded_next_to_a_settings_change_keeps_the_old_revision(string change)
    {
        var hook = await Add();
        await using var app = App();
        using var api = await Admin(app);
        async Task Update(string[] areas, string? address = null) => (await Change(api, hook.Id, "update",
            new { name = "Desk", areas, hook.CustomerId, address, enabled = true })).EnsureSuccessStatusCode();
        // Hold the edit at its audit record, after it cleared the waiting deliveries.
        await host.UseDatabaseAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION hold_edit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
                    IF NEW.action = 'webhook.changed' THEN PERFORM pg_advisory_xact_lock(4711); END IF; RETURN NEW; END $$;
                CREATE TRIGGER hold_edit BEFORE INSERT ON audit_events FOR EACH ROW EXECUTE FUNCTION hold_edit();
                """, Token);
            return true;
        });
        try
        {
            await host.UseDatabaseAsync(async db =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(Token);
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(4711)", Token);
                var edit = change == "address" ? Update(hook.Areas, "https://other.example.test/new") : Update(["licenses"]);
                var waiting = 0;
                // The first request of a new host can take long on a busy machine.
                for (var i = 0; i < 1200 && waiting == 0; i++)
                {
                    await Task.Delay(50, Token);
                    waiting = await db.Database.SqlQuery<int>($"""
                        SELECT count(*)::int AS "Value" FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objid = 4711
                        """).SingleAsync(Token);
                }
                Assert.Equal(1, waiting);
                await Emit(hook.CustomerId).WaitAsync(TimeSpan.FromSeconds(60), Token);
                await tx.CommitAsync(Token);
                await edit;
                return true;
            });
        }
        finally
        {
            await host.UseDatabaseAsync(db => db.Database.ExecuteSqlRawAsync(
                "DROP TRIGGER hold_edit ON audit_events; DROP FUNCTION hold_edit()", Token));
        }
        if (change == "area") await Update(hook.Areas);
        await Job.RunAsync(Token);
        Assert.Empty(receiver.Posts);
        await Emit(hook.CustomerId);
        await Job.RunAsync(Token);
        Assert.Single(receiver.Posts);
    }

    [Fact]
    public async Task Waiting_edits_and_slow_tests_never_block_normal_work()
    {
        var hook = await Add();
        var release = new TaskCompletionSource();
        receiver.Answer = release.Task;
        await using var app = App();
        using var api = await Admin(app);
        var path = $"{Path}/{hook.Id}";
        Task<HttpResponseMessage> edit = null!;
        await host.UseDatabaseAsync(async db =>
        {
            db.Database.SetCommandTimeout(10);
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await db.Database.ExecuteSqlAsync($"SELECT id FROM customers WHERE id = {hook.CustomerId} FOR UPDATE", Token);
            // Moving the receiver away and back makes the second edit wait for the locked customer.
            (await Change(api, hook.Id, "update", new { name = "Desk", hook.Areas, enabled = true })).EnsureSuccessStatusCode();
            edit = Change(api, hook.Id, "update", new { name = "Desk", hook.Areas, hook.CustomerId, enabled = true });
            await Task.Delay(500, Token);
            Assert.False(edit.IsCompleted);
            await new AuditService(db).WriteAsync(hook.CustomerId, null, "autopilot.batch.created", "batch", null, "success", new { }, Token);
            await tx.CommitAsync(Token);
            return true;
        });
        (await edit).EnsureSuccessStatusCode();
        var test = api.PostAsJsonAsync(path + "/test", new { }, Token);
        while (receiver.Posts.IsEmpty) await Task.Delay(10, Token);
        await Emit(hook.CustomerId).WaitAsync(TimeSpan.FromSeconds(5), Token);
        (await Change(api, hook.Id, "update", new { name = "Renamed", hook.Areas, hook.CustomerId, enabled = true })).EnsureSuccessStatusCode();
        Assert.False(test.IsCompleted);
        receiver.Status = HttpStatusCode.Gone;
        release.SetResult();
        (await test).EnsureSuccessStatusCode();
        // The answer belongs to older settings and must not turn off the newer ones.
        Assert.True(await host.UseDatabaseAsync(db => db.Webhooks.AnyAsync(h => h.Id == hook.Id && h.Enabled, Token)));
    }

    [Fact]
    public async Task Retry_after_is_used_old_records_go_and_stale_edits_are_refused()
    {
        var hook = await Add();
        await Emit(hook.CustomerId);
        receiver.Status = HttpStatusCode.ServiceUnavailable;
        receiver.RetryAfter = TimeSpan.FromMinutes(30);
        await Job.RunAsync(Token);
        var row = await host.UseDatabaseAsync(db => db.WebhookDeliveries.SingleAsync(d => d.WebhookId == hook.Id, Token));
        Assert.InRange(row.NextAttemptAt!.Value, DateTimeOffset.UtcNow.AddMinutes(29), DateTimeOffset.UtcNow.AddMinutes(31));
        await host.UseDatabaseAsync(db => db.WebhookDeliveries.Where(d => d.Id == row.Id).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.NextAttemptAt, (DateTimeOffset?)null).SetProperty(d => d.FailedAt, DateTimeOffset.UtcNow.AddDays(-31)), Token));
        await Job.RunAsync(Token);
        Assert.False(await host.UseDatabaseAsync(db => db.WebhookDeliveries.AnyAsync(d => d.Id == row.Id, Token)));
        await using var app = App();
        using var api = await Admin(app);
        var stale = await api.PostAsJsonAsync($"{Path}/{hook.Id}/update",
            new { name = "Desk", hook.Areas, hook.CustomerId, enabled = false, updatedAt = hook.UpdatedAt.AddMinutes(-1) }, Token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        foreach (var operation in new[] { "rotate", "delete" })
        {
            var outdated = await api.PostAsJsonAsync($"{Path}/{hook.Id}/{operation}", new { updatedAt = hook.UpdatedAt.AddMinutes(-1) }, Token);
            Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
        }
        Assert.Equal(store.Secret(hook), store.Secret(await host.UseDatabaseAsync(db => db.Webhooks.SingleAsync(h => h.Id == hook.Id, Token))));
        Assert.True(await host.UseDatabaseAsync(db => db.Webhooks.AnyAsync(h => h.Id == hook.Id && h.Enabled, Token)));
    }

    [Fact]
    public async Task Retry_stops_at_event_deadline()
    {
        var hook = await Add();
        await Emit(hook.CustomerId);
        receiver.Status = HttpStatusCode.Redirect;
        await Job.RunAsync(Token);
        var row = await host.UseDatabaseAsync(db => db.WebhookDeliveries.SingleAsync(d => d.WebhookId == hook.Id, Token));
        Assert.True(row.NextAttemptAt > DateTimeOffset.UtcNow.AddSeconds(50));
        await host.UseDatabaseAsync(async db =>
        {
            (await db.AuditEvents.SingleAsync(e => e.Id == row.AuditEventId, Token)).CreatedAt = DateTimeOffset.UtcNow.AddDays(-2);
            db.Attach(row);
            row.NextAttemptAt = DateTimeOffset.UtcNow;
            return await db.SaveChangesAsync(Token);
        });
        await Job.RunAsync(Token);
        Assert.Single(receiver.Posts);
        Assert.True(await host.UseDatabaseAsync(db => db.WebhookDeliveries.AnyAsync(d => d.Id == row.Id && d.FailedAt != null, Token)));
    }

    [Fact]
    public async Task Rotating_changes_the_key_and_turning_off_cancels_even_before_the_worker_runs()
    {
        var hook = await Add();
        var original = store.Secret(hook);
        await Emit(hook.CustomerId);
        await using var app = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(store)));
        using var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        var path = $"{Path}/{hook.Id}";
        var rotated = await Change(api, hook.Id, "rotate", new { });
        var key = (await rotated.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("secret").GetString()!;
        Assert.NotEqual(original, Convert.FromBase64String(key[6..]));
        Assert.Equal(Convert.FromBase64String(key[6..]), store.Secret(await host.UseDatabaseAsync(db =>
            db.Webhooks.SingleAsync(h => h.Id == hook.Id, Token))));
        foreach (var enabled in new[] { false, true })
        {
            var result = await Change(api, hook.Id, "update", new { name = "Desk", hook.Areas, hook.CustomerId, enabled });
            result.EnsureSuccessStatusCode();
            Assert.DoesNotContain(key, await result.Content.ReadAsStringAsync(Token));
        }
        Assert.Empty(await api.GetFromJsonAsync<JsonElement[]>(path + "/deliveries", Token) ?? throw new InvalidOperationException());
        await Emit(hook.CustomerId);
        Assert.Single(await api.GetFromJsonAsync<JsonElement[]>(path + "/deliveries", Token) ?? throw new InvalidOperationException());
        (await Change(api, hook.Id, "delete", new { })).EnsureSuccessStatusCode();
        Assert.False(await host.UseDatabaseAsync(db => db.WebhookDeliveries.AnyAsync(d => d.WebhookId == hook.Id, Token)));
    }

    [Fact]
    public async Task A_failing_receiver_rests_until_the_next_run_and_a_healthy_one_is_served()
    {
        var failing = await Add();
        var healthy = await Add();
        receiver.Fails = failing.CustomerId.ToString();
        foreach (var hook in new[] { failing, healthy })
            for (var i = 0; i < 3; i++) await Emit(hook.CustomerId);
        await Job.RunAsync(Token);
        int Count(Webhook hook) => receiver.Posts.Count(p => p.Body.Contains(hook.CustomerId!.Value.ToString()));
        Assert.Equal(3, Count(healthy));
        Assert.Equal(1, Count(failing));
        await Job.RunAsync(Token);
        Assert.Equal(2, Count(failing));
    }

    [Fact]
    public async Task Outdated_events_do_not_hold_back_a_fresh_one()
    {
        var hook = await Add();
        for (var i = 0; i < 3; i++) await Emit(hook.CustomerId);
        await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.CustomerId == hook.CustomerId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddDays(-3)), Token));
        await Emit(hook.CustomerId);
        await Job.RunAsync(Token);
        Assert.Single(receiver.Posts);
        Assert.Equal(3, await host.UseDatabaseAsync(db => db.WebhookDeliveries.CountAsync(d => d.WebhookId == hook.Id && d.FailedAt != null && d.Attempts == 0, Token)));
    }

    [Fact]
    public async Task Another_encryption_key_sends_nothing_and_says_how_to_recover()
    {
        var hook = await Add();
        var restored = new WebhookStore(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var result = await new WebhookSender(receiver, restored).Send(hook, Guid.NewGuid(), null, null, Token);
        Assert.Empty(receiver.Posts);
        Assert.Contains("Nothing was sent", result.Error);
        restored.SetAddress(hook, new Uri(Address));
        restored.Rotate(hook);
        Assert.Null((await new WebhookSender(receiver, restored).Send(hook, Guid.NewGuid(), null, null, Token)).Error);
    }

    [Theory]
    [InlineData(true, "Could not complete an approved request.")]
    [InlineData(false, "Rejected a request.")]
    public async Task A_request_that_could_not_be_completed_is_not_called_rejected(bool couldNotComplete, string message)
    {
        var hook = await Add();
        await host.UseDatabaseAsync(async db =>
        {
            db.Attach(hook);
            hook.Areas = ["requests"];
            await db.SaveChangesAsync(Token);
            object detail = couldNotComplete ? new { couldNotComplete, note = "Private note" } : new { note = "Private note" };
            await new AuditService(db).WriteAsync(hook.CustomerId, null, "licenses.commerce_action.rejected",
                "license_commerce_action", Guid.NewGuid(), "success", detail, Token);
            return true;
        });
        await Job.RunAsync(Token);
        var body = JsonDocument.Parse(Assert.Single(receiver.Posts).Body).RootElement;
        Assert.Equal(message, body.GetProperty("message").GetString());
        Assert.DoesNotContain("Private note", body.GetRawText());
    }

    [Fact]
    public async Task Azure_requests_are_distinct_from_license_requests()
    {
        var hook = await Add();
        await host.UseDatabaseAsync(async db =>
        {
            db.Attach(hook);
            hook.Areas = ["azure"];
            await db.SaveChangesAsync(Token);
            foreach (var kind in new[] { "buy", "azure_plan_create" })
                await new AuditService(db).WriteAsync(hook.CustomerId, null, "licenses.commerce_action.created",
                    "license_commerce_action", Guid.NewGuid(), "success", new { ActionType = kind }, Token);
            return true;
        });
        await Job.RunAsync(Token);
        var body = JsonDocument.Parse(Assert.Single(receiver.Posts).Body).RootElement;
        Assert.Equal("azure", body.GetProperty("area").GetString());
        Assert.DoesNotContain("ActionType", body.GetRawText());
    }

    [Fact]
    public async Task Similar_customers_receive_only_their_own_events_and_no_more_than_the_listed_fields()
    {
        static string Own() => $"https://{Guid.NewGuid():N}.example.test/hook";
        string one = Own(), two = Own(), every = Own();
        var first = await Add(one);
        var second = await Add(two);
        var all = await Add(every);
        await host.UseDatabaseAsync(async db =>
        {
            await db.Customers.Where(c => c.Id == first.CustomerId || c.Id == second.CustomerId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, "Synthetic Twin"), Token);
            db.Attach(all);
            all.CustomerId = null;
            return await db.SaveChangesAsync(Token);
        });
        try
        {
            var batch = Guid.NewGuid();
            foreach (var customer in new[] { first.CustomerId, second.CustomerId })
                await host.UseDatabaseAsync(async db =>
                {
                    await new AuditService(db).WriteAsync(customer, null, "autopilot.upload.result", "batch", batch, "failure",
                        new { partnerCost = 12.5m, markup = 20, providerError = "private-provider-text", unknown = 1 }, Token);
                    return true;
                });
            await Job.RunAsync(Token);

            // Other tests share the database, so only the posts to these three addresses count.
            foreach (var (address, customers) in new[] { (one, new[] { first.CustomerId!.Value }),
                (two, new[] { second.CustomerId!.Value }), (every, new[] { first.CustomerId.Value, second.CustomerId.Value }) })
            {
                var bodies = receiver.Posts.Where(p => p.To == new Uri(address))
                    .Select(p => JsonDocument.Parse(p.Body).RootElement).ToArray();
                Assert.Equal(customers.Order(), bodies.Select(b => b.GetProperty("customerId").GetGuid()).Order());
                Assert.All(bodies, body =>
                {
                    Assert.Equal(["area", "customerId", "id", "message", "occurredAt", "result", "schemaVersion", "type"],
                        body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                    Assert.Equal("Finished a device upload.", body.GetProperty("message").GetString());
                    Assert.Equal("autopilot.upload.result", body.GetProperty("type").GetString());
                    Assert.Equal("devices", body.GetProperty("area").GetString());
                    Assert.Equal("unknown", body.GetProperty("result").GetString());
                    Assert.DoesNotContain("private", body.GetRawText());
                    Assert.DoesNotContain("Synthetic Twin", body.GetRawText());
                    Assert.DoesNotContain(batch.ToString(), body.GetRawText());
                });
            }
        }
        finally
        {
            // A receiver for all customers would also receive the events of later tests.
            await host.UseDatabaseAsync(db => db.Webhooks.Where(h => h.Id == all.Id).ExecuteDeleteAsync(Token));
        }
    }

    [Fact]
    public void No_event_that_can_be_sent_speaks_about_money_or_billing()
    {
        var sendable = ActivityActions.All.Where(a => a.Value.Audience != ActivityAudience.Administrator &&
            WebhookEvents.Areas.Contains(a.Value.Area)).ToArray();
        Assert.NotEmpty(sendable);
        Assert.DoesNotContain("billing", WebhookEvents.Areas);
        Assert.All(sendable, a => Assert.DoesNotMatch("(?i)cost|price|markup|margin|invoice|billing", a.Key + " " + a.Value.Message));
    }

    [Fact]
    public async Task An_outage_keeps_the_events_and_the_returning_receiver_gets_them_unchanged()
    {
        const string safe = "Delivery could not be confirmed. Check the address and signing secret.";
        var hook = await Add();
        await Emit(hook.CustomerId);
        await Emit(hook.CustomerId);
        Task<WebhookDelivery[]> Rows() => host.UseDatabaseAsync(db => db.WebhookDeliveries.AsNoTracking()
            .Where(d => d.WebhookId == hook.Id).OrderBy(d => d.Id).ToArrayAsync(Token));
        var ids = (await Rows()).Select(r => r.Id).ToArray();
        Assert.Equal(2, ids.Length);

        // Both events wait after each failure, and only the safe text is stored. A client timeout is the same.
        foreach (var failure in new Exception[] { new HttpRequestException("private-provider-text " + Address),
            new TaskCanceledException("private-provider-text") })
        {
            await Due();
            receiver.Throws = failure;
            await Job.RunAsync(Token);
            var waiting = await Rows();
            Assert.Equal(ids, waiting.Select(r => r.Id));
            Assert.All(waiting, r => { Assert.Null(r.DeliveredAt); Assert.Null(r.FailedAt); Assert.NotNull(r.NextAttemptAt); });
            Assert.Equal(safe, Assert.Single(waiting, r => r.LastError != null).LastError);
        }

        receiver.Throws = null;
        await Due();
        await Job.RunAsync(Token);
        var rows = await Rows();
        Assert.Equal(ids, rows.Select(r => r.Id));
        Assert.All(rows, r => { Assert.NotNull(r.DeliveredAt); Assert.Null(r.LastError); });
        var posts = receiver.Posts.GroupBy(p => Guid.Parse(p.Id)).Where(g => ids.Contains(g.Key)).ToArray();
        Assert.Equal(ids.Order(), posts.Select(g => g.Key).Order());
        Assert.All(posts, g => Assert.Single(g.Select(p => p.Body).Distinct()));
        Assert.Equal(4, posts.Sum(g => g.Count())); // Two failed attempts and one delivery each.

        // Makes both events due and forgets the last error, so each round shows its own.
        Task<int> Due() => host.UseDatabaseAsync(db => db.WebhookDeliveries.Where(d => d.WebhookId == hook.Id && d.NextAttemptAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NextAttemptAt, DateTimeOffset.UtcNow)
                .SetProperty(d => d.LastError, (string?)null), Token));
    }

    [Fact]
    public async Task A_waiting_event_is_signed_with_the_replaced_secret_only()
    {
        var hook = await Add();
        var old = store.Secret(hook);
        await Emit(hook.CustomerId);
        receiver.Status = HttpStatusCode.Unauthorized;
        await Job.RunAsync(Token);
        await using var app = App();
        using var api = await Admin(app);
        var rotated = await Change(api, hook.Id, "rotate");
        rotated.EnsureSuccessStatusCode();
        var key = Convert.FromBase64String((await rotated.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("secret").GetString()![6..]);
        receiver.Status = HttpStatusCode.Accepted;
        await host.UseDatabaseAsync(db => db.WebhookDeliveries.Where(d => d.WebhookId == hook.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.NextAttemptAt, DateTimeOffset.UtcNow), Token));
        await Job.RunAsync(Token);
        var posts = receiver.Posts.ToArray();
        Assert.Equal(2, posts.Length);
        Assert.Equal(posts[0].Id, posts[1].Id);
        string Sign(byte[] secret, Post p) => "v1," + Convert.ToBase64String(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"{p.Id}.{p.Time}.{p.Body}")));
        Assert.Equal(Sign(old, posts[0]), posts[0].Signature);
        Assert.Equal(Sign(key, posts[1]), posts[1].Signature);
        Assert.NotEqual(Sign(old, posts[1]), posts[1].Signature);
    }

    [Fact]
    public async Task Admin_only_secret_once_and_test_while_off()
    {
        using var op = await host.AddPartnerAsync("Partner.DeviceOperator");
        using var customer = (await host.AddCustomerAsync()).Client;
        foreach (var denied in new[] { op, customer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(Path, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.PostAsJsonAsync(Path, new { }, Token)).StatusCode);
        }
        await using var app = App();
        using var api = await Admin(app);
        var response = await api.PostAsJsonAsync(Path, new { name = "Desk", address = Address, areas = new[] { "devices" }, enabled = true }, Token);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        var id = created.GetProperty("id").GetGuid();
        var secret = created.GetProperty("secret").GetString()!;
        Assert.StartsWith("whsec_", secret);
        Assert.DoesNotContain("private", created.GetRawText());
        var list = await api.GetStringAsync(Path, Token);
        Assert.False(JsonDocument.Parse(list).RootElement.GetProperty("receivers").EnumerateArray()
            .Single(h => h.GetProperty("id").GetGuid() == id).GetProperty("enabled").GetBoolean());
        var test = await api.PostAsJsonAsync($"{Path}/{id}/test", new { }, Token);
        test.EnsureSuccessStatusCode();
        var post = Assert.Single(receiver.Posts);
        using var mac = new HMACSHA256(Convert.FromBase64String(secret[6..]));
        var signature = mac.ComputeHash(Encoding.UTF8.GetBytes(string.Join(".", post.Id, post.Time, post.Body)));
        Assert.Equal("v1," + Convert.ToBase64String(signature), post.Signature);
        Assert.Equal("test", JsonDocument.Parse(post.Body).RootElement.GetProperty("type").GetString());
        var details = await host.UseDatabaseAsync(db => db.AuditEvents.Where(e => e.TargetId == id).Select(e => e.Detail).ToListAsync(Token));
        Assert.Equal(2, details.Count);
        var visible = list + await test.Content.ReadAsStringAsync(Token) + string.Join("", details) + string.Join("", host.Logs);
        Assert.DoesNotContain(secret, visible);
        Assert.DoesNotContain("private-path", visible);
        Assert.DoesNotContain("private-value", visible);
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.API.Routes;
using Platform.API.Services.Notifications;
using Platform.Core.Entities;
using Platform.Core.Services;

namespace Platform.Tests;

public sealed class WebhookTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private const string Path = "/api/v1/admin/webhooks";
    private const string Address = "https://desk.example.test/private-path?key=private-value";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly WebhookStore store = new(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    private readonly Fake receiver = new();

    private sealed record Post(string Id, string Time, string Signature, string Body);

    private sealed class Fake : HttpMessageHandler, IHttpClientFactory
    {
        public ConcurrentQueue<Post> Posts { get; } = new();
        public HttpStatusCode Status = HttpStatusCode.Accepted;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string Header(string key) => request.Headers.GetValues(key).Single();
            Posts.Enqueue(new(Header("webhook-id"), Header("webhook-timestamp"), Header("webhook-signature"),
                await request.Content!.ReadAsStringAsync(token)));
            await Task.Delay(20, token);
            return new(Status) { Content = new StringContent("private-response") };
        }
    }

    private WebhookJob Job => new(host.Factory.Services.GetRequiredService<IServiceScopeFactory>(), new(receiver, store));

    private async Task<Webhook> Add()
    {
        var customer = await host.AddCustomerAsync();
        var hook = new Webhook { CustomerId = customer.Customer.Id, Areas = ["devices"], Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        store.SetAddress(hook, new Uri(Address));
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
    [InlineData("success", "success")]
    [InlineData("partial", "failure")]
    [InlineData("failed", "failure")]
    [InlineData("unconfirmed", "unknown")]
    public void Unconfirmed_changes_are_never_reported_as_success(string recorded, string sent) =>
        Assert.Equal(sent, WebhookSender.Result(recorded));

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
        var rotated = await api.PostAsJsonAsync(path + "/rotate", new { }, Token);
        var key = (await rotated.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("secret").GetString()!;
        Assert.NotEqual(original, Convert.FromBase64String(key[6..]));
        Assert.Equal(Convert.FromBase64String(key[6..]), store.Secret(await host.UseDatabaseAsync(db =>
            db.Webhooks.SingleAsync(h => h.Id == hook.Id, Token))));
        foreach (var enabled in new[] { false, true })
        {
            var result = await api.PostAsJsonAsync(path + "/update", new { name = "Desk", hook.Areas, hook.CustomerId, enabled }, Token);
            result.EnsureSuccessStatusCode();
            Assert.DoesNotContain(key, await result.Content.ReadAsStringAsync(Token));
        }
        Assert.Empty(await api.GetFromJsonAsync<JsonElement[]>(path + "/deliveries", Token) ?? throw new InvalidOperationException());
        await Emit(hook.CustomerId);
        Assert.Single(await api.GetFromJsonAsync<JsonElement[]>(path + "/deliveries", Token) ?? throw new InvalidOperationException());
        (await api.PostAsJsonAsync(path + "/delete", new { }, Token)).EnsureSuccessStatusCode();
        Assert.False(await host.UseDatabaseAsync(db => db.WebhookDeliveries.AnyAsync(d => d.WebhookId == hook.Id, Token)));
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
    public async Task Admin_only_secret_once_and_test_while_off()
    {
        using var op = await host.AddPartnerAsync("Partner.DeviceOperator");
        using var customer = (await host.AddCustomerAsync()).Client;
        foreach (var denied in new[] { op, customer })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.GetAsync(Path, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await denied.PostAsJsonAsync(Path, new { }, Token)).StatusCode);
        }
        await using var app = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddSingleton(store);
            s.AddHttpClient("Webhooks").ConfigurePrimaryHttpMessageHandler(() => receiver);
        }));
        using var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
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

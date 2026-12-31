using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Entities;
using Platform.Core.Services;

namespace Platform.Tests;

/// <summary>What proves that a receiver works with its current signing secret. A database of its own: the row sums up all receivers.</summary>
public sealed class WebhookSecretEvidenceTests(DatabaseFactory host) : IClassFixture<DatabaseFactory>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Receiver : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.Accepted;
        public TaskCompletionSource? Entered, Answer;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Entered?.TrySetResult();
            if (Answer != null) await Answer.Task.WaitAsync(token);
            return new(Status);
        }
    }

    [Fact]
    public async Task Rotating_the_secret_ends_the_proof_of_earlier_tests_and_deliveries()
    {
        var store = new WebhookStore(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var receiver = new Receiver();
        await using var app = host.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddSingleton(store);
            s.AddHttpClient("Webhooks").ConfigurePrimaryHttpMessageHandler(() => receiver);
        }));
        using var api = app.CreateClient();
        api.DefaultRequestHeaders.Authorization = (await host.AddPartnerAsync()).DefaultRequestHeaders.Authorization;
        var hook = new Webhook { Areas = ["devices"], Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1), UpdatedAt = DateTimeOffset.UtcNow.AddHours(-2) };
        hook.UpdatedAt = hook.UpdatedAt.AddTicks(-(hook.UpdatedAt.Ticks % TimeSpan.TicksPerMicrosecond));
        store.SetAddress(hook, new Uri("https://desk.example.test/hook"));
        store.Rotate(hook);
        await host.UseDatabaseAsync(db =>
        {
            var audit = new AuditEvent { Id = Guid.NewGuid(), Action = "device.changed", CreatedAt = DateTimeOffset.UtcNow };
            db.AuditEvents.Add(audit);
            db.Webhooks.Add(hook);
            db.WebhookDeliveries.Add(new WebhookDelivery { WebhookId = hook.Id, AuditEventId = audit.Id,
                CreatedAt = audit.CreatedAt, DeliveredAt = audit.CreatedAt });
            return db.SaveChangesAsync(Token);
        });

        async Task<(string State, string Reason, bool Proven)> Status()
        {
            var report = await api.GetFromJsonAsync<JsonElement>("/api/v1/admin/connection-status", Token);
            var status = report.GetProperty("rows").EnumerateArray()
                .Single(r => r.GetProperty("name").GetString() == "Webhooks").GetProperty("status");
            return (status.GetProperty("state").GetString()!,
                string.Join(' ', status.GetProperty("affected").EnumerateArray().Select(a => a.GetProperty("reason").GetString())),
                status.GetProperty("lastSuccessAt").ValueKind != JsonValueKind.Null);
        }
        async Task Test() =>
            (await api.PostAsJsonAsync($"/api/v1/admin/webhooks/{hook.Id}/test", new { }, Token)).EnsureSuccessStatusCode();
        async Task Rotate()
        {
            var seen = await host.UseDatabaseAsync(db => db.Webhooks.Where(h => h.Id == hook.Id).Select(h => h.UpdatedAt).SingleAsync(Token));
            (await api.PostAsJsonAsync($"/api/v1/admin/webhooks/{hook.Id}/rotate", new { updatedAt = seen }, Token)).EnsureSuccessStatusCode();
        }

        await Test();
        Assert.True((await Status()).Proven);
        await Rotate();
        var rotated = await Status();
        Assert.False(rotated.Proven);
        Assert.Equal("Not verified", rotated.State);

        // A failure with the old secret says just as little about the new one.
        receiver.Status = HttpStatusCode.InternalServerError;
        await Test();
        Assert.Contains("latest test failed", (await Status()).Reason);
        await Rotate();
        Assert.DoesNotContain("latest test failed", (await Status()).Reason);

        // The answer to a test sent with the old secret can arrive after the rotation.
        receiver.Status = HttpStatusCode.Accepted;
        receiver.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = Test();
        await receiver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Rotate();
        receiver.Answer.SetResult();
        await late;
        Assert.False((await Status()).Proven);

        await Test();
        Assert.True((await Status()).Proven);
    }
}

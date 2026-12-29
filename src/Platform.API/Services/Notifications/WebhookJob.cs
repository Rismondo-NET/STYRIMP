using System.Collections.Concurrent;
using System.Diagnostics;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services.Notifications;

internal sealed class WebhookJob(IServiceScopeFactory scopes, WebhookSender sender)
{
    private static readonly TimeSpan RunLimit = TimeSpan.FromSeconds(40);
    private sealed record Due(Guid Id, Guid WebhookId);

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var watch = Stopwatch.StartNew();
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddDays(-30);
        await using (var cleanup = await db.Database.BeginTransactionAsync(token))
        {
            var removed = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM webhook_deliveries WHERE id IN (SELECT id FROM webhook_deliveries
                WHERE delivered_at < {cutoff} OR failed_at < {cutoff} FOR UPDATE SKIP LOCKED)
                """, token);
            if (removed > 0)
                await scope.ServiceProvider.GetRequiredService<IAuditService>().WriteAsync(null, null, "webhook.cleanup",
                    "webhook", null, "success", new { removed }, token);
            await cleanup.CommitAsync(token);
        }

        // Round-robin across receivers, then process each receiver sequentially on its own connection.
        var due = await db.Database.SqlQuery<Due>($"""
            SELECT id AS "Id", webhook_id AS "WebhookId" FROM webhook_deliveries
            WHERE next_attempt_at <= {now}
            ORDER BY row_number() OVER (PARTITION BY webhook_id ORDER BY next_attempt_at, id), next_attempt_at, id
            LIMIT 100
            """).ToListAsync(token);
        var queue = new ConcurrentQueue<Queue<Due>>(due.GroupBy(x => x.WebhookId).Select(group => new Queue<Due>(group)));
        await Task.WhenAll(Enumerable.Range(0, Math.Min(4, queue.Count)).Select(_ => Drain()));

        // A run holds the maintenance lease. Hanging receivers must not keep updates waiting:
        // a receiver that failed waits for the next run, and no attempt starts after the limit.
        async Task Drain()
        {
            while (watch.Elapsed < RunLimit && queue.TryDequeue(out var batch))
                if (await Attempt(batch.Dequeue(), token) && batch.Count != 0) queue.Enqueue(batch);
        }
    }

    /// <summary>False when the receiver should rest until the next run.</summary>
    private async Task<bool> Attempt(Due due, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Keep both claims until the outcome commits. A crash rolls back to the same event ID.
        // Only the holder of the receiver changes its waiting deliveries, so they cannot deadlock.
        var hook = (await db.Webhooks.FromSql($"""
            SELECT * FROM webhooks WHERE id = {due.WebhookId} FOR NO KEY UPDATE SKIP LOCKED
            """).ToListAsync(token)).SingleOrDefault();
        if (hook == null) return false;
        var now = DateTimeOffset.UtcNow;
        var row = (await db.WebhookDeliveries.FromSql($"""
            SELECT * FROM webhook_deliveries WHERE id = {due.Id} AND next_attempt_at <= {now} FOR UPDATE SKIP LOCKED
            """).ToListAsync(token)).SingleOrDefault();
        if (row == null) return true;
        var item = await db.AuditEvents.SingleAsync(e => e.Id == row.AuditEventId, token);
        var action = await WebhookEvents.Describe(db, item, token);
        var deadline = item.CreatedAt.AddDays(1);
        row.NextAttemptAt = null;
        // Dropped and outdated events say nothing about the receiver.
        var answered = true;
        if (!hook.Enabled || hook.ExpiresAt <= now || row.Revision != hook.Revision || action == null || !hook.Areas.Contains(action.Area) ||
            hook.CustomerId != null && hook.CustomerId != item.CustomerId ||
            // A suspension ends the right to earlier events, even after the customer is active again.
            item.CustomerId != null && await WebhookEvents.Suspensions(db, item.CustomerId.Value, token) != row.Suspensions)
        {
            db.Remove(row);
        }
        else if (now >= deadline)
        {
            row.FailedAt = now;
            row.LastError = "Delivery stopped after 24 hours.";
        }
        else
        {
            var result = await sender.Send(hook, row.Id, item, action, token);
            row.Attempts++;
            now = DateTimeOffset.UtcNow;
            row.LastError = result.Error;
            answered = result.Error == null;
            if (result.Error == null) row.DeliveredAt = now;
            else if (result.Gone || now >= deadline)
            {
                row.FailedAt = now;
                if (result.Gone)
                {
                    hook.Enabled = false;
                    hook.UpdatedAt = now;
                    await WebhookEvents.Drop(db.WebhookDeliveries.Where(x => x.WebhookId == hook.Id && x.Id != row.Id), token);
                }
            }
            else
            {
                var next = now + Delay(row.Attempts, result.RetryAfter);
                row.NextAttemptAt = next < deadline ? next : deadline;
            }
        }
        // The delivery list records every attempt. Activity shows only events that were given up.
        if (row.FailedAt != null)
            await scope.ServiceProvider.GetRequiredService<IAuditService>().WriteAsync(null, null, "webhook.failed",
                "webhook", hook.Id, "failure", new { row.Id, row.Attempts, row.FailedAt, hook.Enabled }, token);
        else await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return answered;
    }

    internal static TimeSpan Delay(int attempts, TimeSpan? retry)
    {
        var minimum = TimeSpan.FromMinutes(attempts switch { 1 => 1, 2 => 5, 3 => 15, 4 => 60, 5 => 180, _ => 360 });
        return retry > TimeSpan.FromHours(6) ? TimeSpan.FromHours(6) : retry > minimum ? retry.Value : minimum;
    }
}

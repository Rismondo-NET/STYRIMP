using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Platform.Core.Infrastructure;

namespace Platform.Core.Modules.Customers;

public sealed record RefreshResult(string Outcome, DateTimeOffset? LastSyncedAt, DateTimeOffset? RetryAt = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message => Outcome == "failed" ? "Could not update. The stored data may be out of date." : null;
}

public enum RefreshReason { View, Scheduled, Completion }

/// <summary>One process-wide budget. A shared read owns its scope independently of the browser request.</summary>
public sealed class InventoryRefresh(IServiceScopeFactory scopes, ILogger<InventoryRefresh> logger) : IDisposable
{
    private readonly SemaphoreSlim slots = new(2);
    private readonly ConcurrentDictionary<(Guid, bool, bool), Lazy<Task<RefreshResult>>> reads = new();
    // An empty device list has no row timestamp, and unchanged audits can be a day apart.
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> deviceSuccess = new();
    private readonly ConcurrentDictionary<(Guid, bool), DateTimeOffset> failures = new();
    private readonly Dictionary<(Guid, bool), CustomerGate> gates = [];
    private readonly CancellationTokenSource stopping = new();
    private static readonly AsyncLocal<Run?> current = new();
    private static readonly TimeSpan LongestPause = TimeSpan.FromHours(24);
    // Without a header Microsoft gives no time, so the product's usual 30 seconds apply.
    internal static readonly TimeSpan DefaultPause = TimeSpan.FromSeconds(30);
    private readonly Lock gate = new();
    private DateTimeOffset pausedUntil;

    /// <summary>An automatic read. Manual syncs and live pages have none and are never held back.</summary>
    private sealed record Run(Guid Id, bool Devices, WaitBudget Own, WaitBudget? Job)
    {
        public bool TryWait(TimeSpan delay) => (Job == null || delay <= Job.Left) && Own.TryTake(delay) && (Job?.TryTake(delay) ?? true);
    }

    public void Dispose() => stopping.Cancel();

    internal void Pause(string? header, bool throttled = false)
    {
        if (!RetryConditionHeaderValue.TryParse(header ?? (throttled ? $"{DefaultPause.TotalSeconds}" : null), out var retry)) return;
        var now = DateTimeOffset.UtcNow;
        var until = retry.Date ?? now + retry.Delta!.Value;
        // One odd header must not stop every customer for weeks.
        if (until > now + LongestPause) until = now + LongestPause;
        lock (gate) if (until > pausedUntil) pausedUntil = until;
    }

    // A verification pass has a fixed read budget. A shared pause ends the pass instead of sleeping or retrying.
    public async Task<SubscriptionDetails?> ReadForVerificationAsync(Guid customerId, IPartnerCenterAdapter adapter,
        string tenant, Guid subscriptionId, CancellationToken token)
    {
        current.Value = new Run(customerId, false, new(TimeSpan.Zero), null);
        try
        {
            await BeforeRequestAsync(token);
            return await adapter.GetSubscriptionDetailsAsync(tenant, subscriptionId, token);
        }
        catch (InventoryStoppedException stopped) when (stopped.Disabled) { return null; }
        catch (InventoryStoppedException) { throw new PartnerCenterApiException("Partner Center is busy.", null, HttpStatusCode.TooManyRequests); }
        catch (PartnerCenterApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            Pause(ex.RetryAfter, true);
            throw;
        }
        catch (PartnerCenterAuthorizationException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests || ex.RetryAfter != null)
        {
            Pause(ex.RetryAfter, ex.StatusCode == HttpStatusCode.TooManyRequests);
            throw;
        }
    }

    internal static bool IsAutomatic => current.Value != null;

    /// <summary>Whether a retry may sleep this long. Otherwise the read ends and reports the waiting time.</summary>
    internal static bool TryWait(TimeSpan delay) => current.Value?.TryWait(delay) ?? true;

    /// <summary>Runs directly before each Partner Center request, so a pause or a switch that changed during a read stops the rest of it.</summary>
    internal async Task BeforeRequestAsync(CancellationToken token)
    {
        if (current.Value is not { } run) return;
        while (true)
        {
            if (!await IsEligibleAsync(run.Id, run.Devices, token)) throw new InventoryStoppedException(true);
            // Last, because another read can start a pause while the database answers.
            var delay = PauseUntil() - DateTimeOffset.UtcNow;
            if (delay <= TimeSpan.Zero) return;
            if (!run.TryWait(delay)) throw new InventoryStoppedException(false);
            await Task.Delay(delay, token);
        }
    }

    /// <summary>For the shared sign-in, where waiting would hold up everyone else.</summary>
    internal void ThrowIfPaused()
    {
        if (current.Value != null && PauseUntil() > DateTimeOffset.UtcNow) throw new InventoryStoppedException(false);
    }

    internal async Task<bool> IsEligibleAsync(Guid id, bool devices, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var area = devices ? "autopilot" : "licenses";
        return await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().Customers.AnyAsync(c => c.Id == id && c.Status == "active" &&
            c.AllowedModules.Contains(area) && (devices ? c.AutopilotPartnerCenterSyncEnabled : c.LicensesSyncEnabled), token);
    }

    internal void Record(Guid id, bool devices, bool success, Exception? error = null)
    {
        if (error is PartnerCenterApiException api) Pause(api.RetryAfter, api.StatusCode == HttpStatusCode.TooManyRequests);
        if (error is PartnerCenterAuthorizationException auth) Pause(auth.RetryAfter);
        if (!success) failures[(id, devices)] = DateTimeOffset.UtcNow;
        else
        {
            failures.TryRemove((id, devices), out _);
            if (devices) deviceSuccess[id] = DateTimeOffset.UtcNow;
        }
    }

    private sealed class CustomerGate
    {
        public int Users, Shared;
        public bool Exclusive;
        public TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// One read per customer and inventory, so the next one can use its result. Two device syncs would also insert the same
    /// new device twice. Manual license syncs are <paramref name="shared"/>: the later one replaces the earlier.
    /// </summary>
    public async Task<IDisposable> LockAsync(Guid id, bool devices, bool shared, CancellationToken token)
    {
        var key = (id, devices);
        CustomerGate customer;
        lock (gates)
        {
            if (!gates.TryGetValue(key, out customer!)) gates[key] = customer = new();
            customer.Users++;
        }
        try
        {
            while (true)
            {
                Task changed;
                lock (gates)
                {
                    if (!customer.Exclusive && (shared || customer.Shared == 0))
                    {
                        if (shared) customer.Shared++;
                        else customer.Exclusive = true;
                        return new Release(() => Leave(key, customer, shared));
                    }
                    changed = customer.Changed.Task;
                }
                // A manual sync waits only as long as its request may take. An automatic read has no such limit.
                await InteractiveWait.EnterAsync(changed.WaitAsync, token);
            }
        }
        catch
        {
            lock (gates) if (--customer.Users == 0) gates.Remove(key);
            throw;
        }
    }

    private void Leave((Guid, bool) key, CustomerGate customer, bool shared)
    {
        lock (gates)
        {
            if (shared) customer.Shared--;
            else customer.Exclusive = false;
            if (--customer.Users == 0) gates.Remove(key);
            customer.Changed.SetResult();
            customer.Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class Release(Action leave) : IDisposable
    {
        public void Dispose() => leave();
    }

    /// <param name="budget">What a scheduled job may wait in total, over all its customers.</param>
    public async Task<RefreshResult> RunAsync(Guid id, bool devices, RefreshReason reason = RefreshReason.View,
        CancellationToken token = default, WaitBudget? budget = null)
    {
        // Do not make a visitor join a job sleeping through a provider cooldown.
        if (reason == RefreshReason.Scheduled)
        {
            budget ??= new(WaitBudget.Job);
            // A longer pause ends the turn, so the job does not hold its worker. The next hourly run continues.
            for (var delay = PauseUntil() - DateTimeOffset.UtcNow; delay > TimeSpan.Zero && budget.TryTake(delay); delay = PauseUntil() - DateTimeOffset.UtcNow)
                await Task.Delay(delay, token);
        }
        // A completion does not join a running read, which can be too old for it. It waits for that read and then decides.
        var key = (id, devices, reason == RefreshReason.Completion);
        while (true)
        {
            var work = new Lazy<Task<RefreshResult>>(async () =>
            {
                try { return await ReadAsync(id, devices, reason, budget, stopping.Token); }
                finally { reads.TryRemove(key, out _); }
            });
            var shared = reads.GetOrAdd(key, work);
            // A caller who leaves ends only its own wait. Others may have joined the read.
            var result = await shared.Value.WaitAsync(token);
            // The job accepts older data than a visitor who joined it.
            if (shared == work || result.Outcome is not ("current" or "synced") || result.LastSyncedAt > DateTimeOffset.UtcNow - Limit(devices, reason))
                return result;
        }
    }

    private static TimeSpan Limit(bool devices, RefreshReason reason) => reason switch
    {
        RefreshReason.Scheduled => TimeSpan.FromMinutes(30),
        RefreshReason.Completion => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromMinutes(devices ? 15 : 5)
    };

    private async Task<RefreshResult> ReadAsync(Guid id, bool devices, RefreshReason reason, WaitBudget? budget, CancellationToken token)
    {
        var scheduled = reason == RefreshReason.Scheduled;
        current.Value = new Run(id, devices, new(WaitBudget.Read), budget);
        // Before the slot, so a customer whose manual sync is running does not hold up the others.
        using var writer = await LockAsync(id, devices, false, token);
        if (!scheduled) await slots.WaitAsync(token);
        DateTimeOffset? last = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<PlatformDbContext>();
            var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, token);
            if (customer?.Status != "active" || !customer.AllowedModules.Contains(devices ? "autopilot" : "licenses"))
                return new("disabled", null);

            last = customer.LicensesLastSyncSuccessAt;
            // A time ahead of the clock says nothing about the inventory. A few minutes allow for clock drift. Such times are
            // dropped before the latest one is chosen, so they cannot hide a real success or failure.
            var ahead = Ahead();
            var failed = customer.LicensesLastSyncStatus == "failed" && customer.LicensesLastSyncAttemptAt <= ahead
                ? customer.LicensesLastSyncAttemptAt : null;
            if (devices)
            {
                var history = await db.AuditEvents.Where(e => e.CustomerId == id && e.CreatedAt <= ahead &&
                        (e.Action == "autopilot.partner_center_sync.completed" || e.Action == "autopilot.partner_center_sync.failed"))
                    .GroupBy(e => e.Action).Select(g => new { g.Key, At = g.Max(e => e.CreatedAt) }).ToListAsync(token);
                var rows = await db.AutopilotPartnerCenterDevices.Where(d => d.CustomerId == id && d.SyncedAt <= ahead)
                    .MaxAsync(d => (DateTimeOffset?)d.SyncedAt, token);
                last = new[] { rows, history.Find(e => e.Key.EndsWith(".completed"))?.At,
                    deviceSuccess.TryGetValue(id, out var saved) ? saved : (DateTimeOffset?)null }.Where(t => !(t > ahead)).Max();
                failed = history.Find(e => e.Key.EndsWith(".failed"))?.At;
            }
            if (!(devices ? customer.AutopilotPartnerCenterSyncEnabled : customer.LicensesSyncEnabled))
                return new("disabled", last);

            var now = DateTimeOffset.UtcNow;
            var retry = PauseUntil();
            if (failures.TryGetValue((id, devices), out var recent) && recent <= ahead && (failed == null || recent > failed)) failed = recent;
            if (failed is { } at && (last == null || last > ahead || at > last) && at.AddMinutes(5) > retry) retry = at.AddMinutes(5);
            if (retry > now) return new("waiting", last, retry);
            if (last > now - Limit(devices, reason) && last <= ahead) return new("current", last);

            var trigger = scheduled ? "scheduled" : "view";
            if (devices)
            {
                var result = await services.GetRequiredService<IAutopilotPartnerCenterSyncService>()
                    .SyncCustomerAsync(id, trigger, null, token);
                return result == null ? new("disabled", last) : new("synced", result.CompletedAt);
            }
            var summary = await services.GetRequiredService<ILicenseCommerceService>()
                .SyncSubscriptionsAsync(id, null, token, trigger);
            return new(summary.Outcome == "superseded" ? "current" : summary.Outcome,
                await db.Customers.AsNoTracking().Where(c => c.Id == id).Select(c => c.LicensesLastSyncSuccessAt).SingleAsync(token));
        }
        catch (InventoryStoppedException stopped)
        {
            return stopped.Disabled ? new("disabled", last) : new("waiting", last, PauseUntil());
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Inventory refresh failed ({Type}).", ex.GetType().Name);
            Record(id, devices, false, ex);
            return new("failed", last, new[] { PauseUntil(), DateTimeOffset.UtcNow.AddMinutes(5) }.Max());
        }
        finally { if (!scheduled) slots.Release(); }
    }

    private static DateTimeOffset Ahead() => DateTimeOffset.UtcNow.AddMinutes(5);

    private DateTimeOffset PauseUntil() { lock (gate) return pausedUntil; }

    /// <summary>When Partner Center asked this process to wait, or null. Only this process knows it.</summary>
    public DateTimeOffset? WaitingUntil => PauseUntil() is var until && until > DateTimeOffset.UtcNow ? until : null;

    internal static async Task<bool> ShouldAuditAsync(PlatformDbContext db, Guid id, string prefix,
        bool success, bool changed, string trigger, CancellationToken token)
    {
        if (trigger == "manual" || changed) return true;
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        var ahead = Ahead();
        var previous = await db.AuditEvents.Where(e => e.CustomerId == id && e.CreatedAt > since && e.CreatedAt <= ahead &&
                (e.Action == prefix + ".completed" || e.Action == prefix + ".failed"))
            .OrderByDescending(e => e.CreatedAt).Select(e => e.Action).FirstOrDefaultAsync(token);
        return previous != prefix + (success ? ".completed" : ".failed");
    }
}

/// <summary>An automatic read ended early on purpose. It is not a provider failure, so nothing is recorded as failed.</summary>
internal sealed class InventoryStoppedException(bool disabled) : Exception("The automatic read was stopped.")
{
    public bool Disabled { get; } = disabled;
}

/// <summary>Limits how long automatic work may sleep, so that it gives its slot or worker back.</summary>
public sealed class WaitBudget(TimeSpan total)
{
    public static readonly TimeSpan Job = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Read = TimeSpan.FromSeconds(45);
    internal TimeSpan Left { get; private set; } = total;

    internal bool TryTake(TimeSpan delay)
    {
        if (delay > Left) return false;
        Left -= delay;
        return true;
    }
}

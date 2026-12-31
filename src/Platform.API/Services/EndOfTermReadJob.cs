using System.Collections.Concurrent;
using System.Data.Common;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Services;

/// <summary>
/// Reads what happens at the end of the term for license subscriptions that end soon and stores it. Read only at Microsoft.
/// Each finished read is stored at once, so a later failure or a cancelled run keeps it.
/// </summary>
internal sealed class EndOfTermReadJob(PlatformDbContext db, IServiceScopeFactory scopes, Lazy<IPartnerCenterAdapter> adapter,
    InventoryRefresh refresh, ILogger<EndOfTermReadJob> logger, TimeProvider? clock = null)
{
    internal const string Id = "licenses-end-of-term-read";
    // Minute 0 has the device sync and the reminders, 30 the license sync, 45 the request checks and every tenth the recovery.
    internal static string Schedule => Cron.Hourly(15);
    private TimeProvider Clock => clock ?? TimeProvider.System;
    // Attempts whose result could not be saved. Without this they would look never asked and take the same places in every
    // run. Kept in memory only, so a restart allows them once more.
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> Unsaved = new();

    [DisableConcurrentExecution(timeoutInSeconds: 1)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token)
    {
        if (refresh.WaitingUntil != null) return;
        // Held until the run ends, so a second run cannot read the same subscriptions. PostgreSQL releases it with the connection.
        await db.Database.OpenConnectionAsync(token);
        try
        {
            if (!await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_lock(751403894) AS \"Value\"").SingleAsync(token)) return;
            try { await ReadAsync(token); }
            finally { await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_unlock(751403894)", CancellationToken.None); }
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private async Task ReadAsync(CancellationToken token)
    {
        var customers = await db.Customers.AsNoTracking()
            .Where(c => c.Status == "active" && c.LicensesSyncEnabled && c.AllowedModules.Contains("licenses"))
            .ToDictionaryAsync(c => c.Id, token);
        // All rows of these customers: a newer row that is no longer active speaks for an older spelling of the same ID.
        var subscriptions = await db.LicenseSubscriptions.AsNoTracking()
            .Where(s => db.Customers.Any(c => c.Id == s.CustomerId && c.Status == "active" && c.LicensesSyncEnabled &&
                c.AllowedModules.Contains("licenses")))
            .ToListAsync(token);
        var plan = EndOfTermReadPlan.Choose(subscriptions.Where(s => customers.ContainsKey(s.CustomerId))
            .Select(s => Candidate(customers[s.CustomerId], s)), Clock.GetUtcNow());

        var (saved, failed) = (0, 0);
        var run = await EndOfTermReadRunner.RunAsync(plan, async (read, stop) =>
        {
            try
            {
                if (!await StillDueAsync(read, stop)) return null;
                return await refresh.ReadForVerificationAsync(read.CustomerId, adapter.Value, read.PartnerCenterId,
                    read.ProviderSubscriptionId, stop);
            }
            // The eligibility check of one customer must not end the reads of the others.
            catch (DbException ex)
            {
                Failed(ex);
                return null;
            }
        }, Clock, token, async outcome =>
        {
            try
            {
                // A scope of its own, so one failed write leaves nothing behind for the next. A stopped run still stores.
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                if (await EndOfTermStore.SaveAsync(services.GetRequiredService<PlatformDbContext>(),
                        services.GetRequiredService<IAuditService>(), outcome.Read.CustomerId, outcome.Read.SubscriptionId,
                        // An answer for a term that was replaced meanwhile is an attempt without a value.
                        last => last == outcome.Read.LastDay ? outcome.Reading : null, outcome.AttemptedAt, Clock.GetUtcNow(),
                        CancellationToken.None))
                    saved++;
                else Unsaved[outcome.Read.SubscriptionId] = outcome.AttemptedAt;
            }
            catch (Exception ex) when (ex is DbException or DbUpdateException or InvalidOperationException)
            {
                Unsaved[outcome.Read.SubscriptionId] = outcome.AttemptedAt;
                Failed(ex);
            }
        });

        var until = new[] { run.RetryAt, refresh.WaitingUntil }.Max();
        if (until != null)
            logger.LogInformation("Partner Center asked to wait. End-of-term reads continue after {Until:O}.", until);
        token.ThrowIfCancellationRequested();
        if (failed > 0 && saved == 0) throw new InvalidOperationException("No end of term could be stored.");

        void Failed(Exception ex)
        {
            failed++;
            logger.LogWarning("An end of term could not be stored ({Type}).", ex.GetType().Name);
        }
    }

    private static EndOfTermCandidate Candidate(Customer customer, LicenseSubscription subscription)
    {
        var stored = EndOfTermStored.Read(subscription);
        if (Unsaved.TryGetValue(subscription.Id, out var at) && !(stored.FailedAt >= at)) stored = stored with { FailedAt = at };
        return new(customer, subscription, stored);
    }

    // The plan is older with every read. Choose again for this one subscription, from what the database says now.
    private async Task<bool> StillDueAsync(EndOfTermRead read, CancellationToken token)
    {
        var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == read.CustomerId, token);
        if (customer == null) return false;
        var rows = await db.LicenseSubscriptions.AsNoTracking().Where(s => s.CustomerId == read.CustomerId).ToListAsync(token);
        return EndOfTermReadPlan.Choose(rows
            .Where(s => Guid.TryParse(s.PartnerCenterSubscriptionId, out var id) && id == read.ProviderSubscriptionId)
            .Select(s => Candidate(customer, s)), Clock.GetUtcNow()).Contains(read);
    }
}

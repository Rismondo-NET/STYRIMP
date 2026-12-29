using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Routes;

/// <summary>Why a refresh changed nothing. A failed read is no refusal, the link stores its reason.</summary>
internal sealed record Refusal(int Status, string Message);

// A page read returns the last snapshot immediately. Concurrent manual reads join the same task.
internal sealed class FlytimpRefresh(IServiceScopeFactory scopes, FlytimpClient client, FlytimpCredentialStore store,
    IHostApplicationLifetime lifetime, ILogger<FlytimpRefresh> logger)
{
    private readonly ConcurrentDictionary<Guid, Lazy<Task<Refusal?>>> running = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> retries = new();

    // A replacement validates a new credential. Never join it to a read using the previous one.
    internal IDisposable? Reserve(Guid id) =>
        running.TryAdd(id, new Lazy<Task<Refusal?>>(() => Task.FromResult<Refusal?>(Changing)))
            ? new Reservation(() => running.TryRemove(id, out _)) : null;

    private static readonly Refusal Changing = new(409, "The FLYTIMP connection is being changed. Try again shortly.");

    private sealed class Reservation(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    internal bool Due(FlytimpLink link) =>
        link.LastAttemptAt is null || link.LastAttemptAt < DateTimeOffset.UtcNow.AddMinutes(-15);

    internal Task<Refusal?> Run(Guid id, bool manual) =>
        running.GetOrAdd(id, key => new Lazy<Task<Refusal?>>(() => Refresh(key, manual))).Value;

    internal async Task<string?> Read(FlytimpLink link, string tenant, string? credential, CancellationToken token)
    {
        if (retries.TryGetValue(link.CustomerId, out var until) && until > DateTimeOffset.UtcNow)
            return "FLYTIMP is limiting requests. Try again later.";
        retries.TryRemove(link.CustomerId, out _);
        try
        {
            string secret;
            try { secret = credential ?? store.Read(link); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
            {
                return FlytimpHealth.Encryption;
            }
            var result = await client.Read(link.BaseUrl, secret, tenant,
                credential == null ? link.FlytimpCustomerId : null, token);
            link.FlytimpCustomerId = result.Id;
            link.FlytimpCustomerName = result.Name;
            if (credential != null) link.CredentialEncrypted = store.Encrypt(link, credential);
            link.Summary = result.Summary;
            link.SummaryAt = DateTimeOffset.UtcNow;
            return null;
        }
        catch (FlytimpFailure failure)
        {
            if (failure.Retry is { } retry) retries[link.CustomerId] = retry;
            return failure.Message;
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            return FlytimpHealth.Encryption;
        }
        catch (Exception)
        {
            return "Could not read the FLYTIMP report. Check the address and try again.";
        }
    }

    private async Task<Refusal?> Refresh(Guid id, bool manual)
    {
        try
        {
            var token = lifetime.ApplicationStopping;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var row = await (from link in db.FlytimpLinks
                             join customer in db.Customers on link.CustomerId equals customer.Id
                             where customer.Id == id && customer.Status == "active"
                             select new { link, customer.TenantId }).SingleOrDefaultAsync(token);
            if (row == null || !manual && !Due(row.link)) return null;
            row.link.UserErrorReason = await Read(row.link, row.TenantId, null, token);
            row.link.LastAttemptAt = row.link.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateConcurrencyException) { /* Unlinked or replaced while reading. */ }
        catch (Exception)
        {
            logger.LogWarning("Could not save the FLYTIMP read result.");
            return new Refusal(503, "Could not save the FLYTIMP report. Try again later.");
        }
        finally { running.TryRemove(id, out _); }
        return null;
    }
}

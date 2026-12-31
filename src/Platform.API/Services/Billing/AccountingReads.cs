using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore.Storage;

namespace Platform.API.Services.Billing;

internal delegate HttpAccountingReader AccountingReaderFactory(string address, string bearer, bool allowPrivate);

internal sealed class AccountingReads : IDisposable
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(15);
    internal readonly SemaphoreSlim Dispatch = new(1, 1);
    private CancellationTokenSource generation = new();
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 50000 });
    // Kept across link changes. An entry counts only for the same customer, number and connection settings.
    private readonly Dictionary<AccountingLink, (DateTimeOffset? Connection, DateTimeOffset At)> last = [];
    // Keep the gates across invalidations. A relink must not start a parallel read for the same customer.
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private DateTimeOffset checkAfter, retryAfter;
    private int revision = -1;

    internal SemaphoreSlim Gate(Guid customerId) => gates[(uint)customerId.GetHashCode() % gates.Length];

    internal async Task CommitAsync(IDbContextTransaction tx, int current, CancellationToken token)
    {
        await Dispatch.WaitAsync(token);
        try
        {
            await tx.CommitAsync(token);
            Invalidate(current);
        }
        finally { Dispatch.Release(); }
    }

    internal CancellationTokenSource Begin(int current, CancellationToken token)
    {
        Invalidate(current);
        lock (last)
        {
            var operation = CancellationTokenSource.CreateLinkedTokenSource(token,
                current == revision ? generation.Token : new CancellationToken(true));
            operation.CancelAfter(TimeSpan.FromSeconds(60));
            return operation;
        }
    }

    internal bool Changed(int current)
    {
        lock (last) return current != revision;
    }

    internal void Invalidate(int current)
    {
        lock (last)
        {
            if (current <= revision) return;
            revision = current;
            retryAfter = default;
            var old = generation;
            generation = new();
            old.Cancel();
            old.Dispose();
            cache.Clear();
        }
    }

    internal DateTimeOffset? Last(AccountingLink link, DateTimeOffset? connection, int current)
    {
        lock (last)
            return current == revision && last.TryGetValue(link, out var read) && read.Connection == connection ? read.At : null;
    }

    internal void Reserve(bool check = false)
    {
        lock (last)
        {
            var now = DateTimeOffset.UtcNow;
            var until = check && checkAfter > retryAfter ? checkAfter : retryAfter;
            if (until > now) throw new TryLater(until - now, local: true);
            if (check) checkAfter = now.AddMinutes(1);
        }
    }

    internal void Delay(TimeSpan delay, int current)
    {
        lock (last)
        {
            if (current != revision) return;
            var until = DateTimeOffset.UtcNow + (delay > MaxPause ? MaxPause : delay);
            if (until > retryAfter) retryAfter = until;
        }
    }

    internal async Task<AccountView> Read(HttpAccountingReader reader, AccountingLink link, DateTimeOffset? connection,
        int current, CancellationToken token, Action<AccountingFailure> failed)
    {
        var key = (current, link);
        if (cache.TryGetValue<AccountView>(key, out var hit) && hit != null) return hit;
        Reserve();
        // The database has a unique index on the exact number and a single column per customer.
        var view = await AccountingReader.ReadAsync(reader, link.CustomerId, [link], () => DateTimeOffset.UtcNow,
            MaxAge, Last(link, connection, current), token, failed);
        token.ThrowIfCancellationRequested();
        if (view.RetryAfter is { } delay) throw new TryLater(delay);
        lock (last)
        {
            if (current == revision)
            {
                if (!view.Unknown && view.LastGoodRead is { } at) last[link] = (connection, at);
                var expiry = DateTimeOffset.UtcNow.AddSeconds(view.Unknown ? 5 : 30);
                if (!view.Unknown && view.LastGoodRead is { } time && time + MaxAge < expiry) expiry = time + MaxAge;
                cache.Set(key, view, new MemoryCacheEntryOptions().SetAbsoluteExpiration(expiry)
                    // Charge extra units for long retained text in addition to the row limit.
                    .SetSize(1 + (view.Invoices?.Sum(x => 1 + (x.Invoice.Number.Length + x.Invoice.Id.Length
                        + x.Invoice.CustomerNumber.Length) / 64) ?? 0) + (view.Balances?.Count ?? 0)));
            }
        }
        return view;
    }

    internal void Forget(AccountingLink link, int current) => cache.Remove((current, link));
    public void Dispose()
    {
        generation.Dispose();
        Dispatch.Dispose();
        cache.Dispose();
        foreach (var gate in gates) gate.Dispose();
    }
}

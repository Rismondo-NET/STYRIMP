using Microsoft.Extensions.Caching.Memory;

namespace Platform.API.Services.Billing;

internal delegate HttpAccountingReader AccountingReaderFactory(string address, string bearer, bool allowPrivate);

internal sealed class AccountingReads : IDisposable
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 50000 });
    private readonly Dictionary<string, DateTimeOffset> last = [];
    // Keep the gates across invalidations. A relink must not start a parallel read for the same customer.
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private DateTimeOffset checkAfter, retryAfter;
    private int revision = -1;

    internal SemaphoreSlim Gate(Guid customerId) => gates[(uint)customerId.GetHashCode() % gates.Length];

    internal void Invalidate(int current)
    {
        lock (last)
        {
            if (current <= revision) return;
            revision = current;
            last.Clear();
            cache.Clear();
        }
    }

    internal DateTimeOffset? Last(string number, int current)
    {
        lock (last) return current == revision && last.TryGetValue(number, out var time) ? time : null;
    }

    internal void Reserve(bool check = false)
    {
        lock (last)
        {
            var now = DateTimeOffset.UtcNow;
            var until = check && checkAfter > retryAfter ? checkAfter : retryAfter;
            if (until > now) throw new TryLater(until - now);
            if (check) checkAfter = now.AddMinutes(1);
        }
    }

    internal void Delay(TimeSpan delay)
    {
        lock (last)
        {
            var now = DateTimeOffset.UtcNow;
            var until = delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
            if (until > retryAfter) retryAfter = until;
        }
    }

    internal async Task<AccountView> Read(HttpAccountingReader reader, AccountingLink link, int current, CancellationToken token)
    {
        var number = link.CustomerNumber;
        var key = (current, link);
        if (cache.TryGetValue<AccountView>(key, out var hit) && hit != null) return hit;
        Reserve();
        // The database has a unique index on the exact number and a single column per customer.
        var view = await AccountingReader.ReadAsync(reader, link.CustomerId, [link], () => DateTimeOffset.UtcNow,
            MaxAge, Last(number, current), token);
        if (view.RetryAfter is { } delay) throw new TryLater(delay);
        lock (last)
        {
            if (current == revision)
            {
                if (!view.Unknown && view.LastGoodRead is { } at) last[number] = at;
                var expiry = DateTimeOffset.UtcNow.AddSeconds(view.Unknown ? 5 : 30);
                if (!view.Unknown && view.LastGoodRead is { } time && time + MaxAge < expiry) expiry = time + MaxAge;
                cache.Set(key, view, new MemoryCacheEntryOptions().SetAbsoluteExpiration(expiry)
                    .SetSize(1 + (view.Invoices?.Length ?? 0) + (view.Balances?.Count ?? 0)));
            }
        }
        return view;
    }

    internal void Forget(AccountingLink link, int current) => cache.Remove((current, link));
    public void Dispose()
    {
        cache.Dispose();
        foreach (var gate in gates) gate.Dispose();
    }
}

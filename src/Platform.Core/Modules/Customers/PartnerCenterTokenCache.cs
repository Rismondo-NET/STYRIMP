using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

/// <summary>
/// Keeps the Partner Center access token between requests. The adapter itself lives only as long as one request, so
/// without this every page would sign in again. The key names the client secret in use: a replaced secret never reuses
/// the token of the old one.
/// </summary>
public sealed class PartnerCenterTokenCache : IDisposable
{
    private readonly SemaphoreSlim _signIn = new(1, 1);
    private volatile Entry? _entry;

    public async Task<string> GetCurrentAsync(string resource, IRuntimeClientSecrets secrets,
        Func<CurrentClientSecret, Task<(string Token, DateTime ExpiresAt)>> signIn, CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var pair = secrets.GetCurrent(ClientSecretKeys.PartnerCenter);
            var bearer = await GetAsync($"{resource}:{pair.ClientId}:{pair.Revision:D}", () => signIn(pair), token);
            // Another process may have published while we waited for the cache or Microsoft.
            var latest = secrets.GetCurrent(ClientSecretKeys.PartnerCenter);
            if (latest.Revision == pair.Revision && latest.ClientId == pair.ClientId) return bearer;
            Remove(bearer);
        }
        throw new ClientSecretException("APP_CHANGED", "The Partner Center app changed during sign-in. Reload and try again.", 409);
    }

    public async Task<string> GetAsync(string key, Func<Task<(string Token, DateTime ExpiresAt)>> signIn, CancellationToken cancellationToken)
    {
        if (Current(key) is { } cached)
        {
            return cached;
        }

        // Pages read several things at once; only the first one signs in.
        await _signIn.WaitAsync(cancellationToken);
        try
        {
            if (Current(key) is { } signedIn)
            {
                return signedIn;
            }

            var (token, expiresAt) = await signIn();
            _entry = new Entry(key, token, expiresAt);
            return token;
        }
        finally
        {
            _signIn.Release();
        }
    }

    /// <summary>Drops a token that Partner Center refused, but not a newer one.</summary>
    public void Remove(string token)
    {
        if (_entry is { } entry && entry.Token == token)
        {
            Interlocked.CompareExchange(ref _entry, null, entry);
        }
    }

    public void Dispose() => _signIn.Dispose();

    private string? Current(string key) =>
        _entry is { } entry && entry.Key == key && entry.ExpiresAt > DateTime.UtcNow.AddMinutes(5) ? entry.Token : null;

    private sealed class Entry(string key, string token, DateTime expiresAt)
    {
        public string Key { get; } = key;
        public string Token { get; } = token;
        public DateTime ExpiresAt { get; } = expiresAt;
    }
}

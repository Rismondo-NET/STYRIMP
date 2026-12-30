using System.Text;

namespace Platform.Core.Services;

public sealed record AppReplacementStatus(string State, Guid? PreparedId = null, DateTimeOffset? PreparedExpiry = null,
    Guid? PreviousId = null, DateTimeOffset? PreparedAt = null, bool OriginalUnreadable = false);

internal sealed record AppPair(Guid ClientId, string Value, DateTimeOffset? ExpiresAt)
{
    public override string ToString() => "[redacted app]";
}

// A new activation invalidates tokens even when returning to the original client ID.
// Preparing, discarding and finishing must not disturb sessions.
internal sealed record AppEntry(AppPair? Current = null, AppPair? Prepared = null, AppPair? Previous = null,
    DateTimeOffset? PreparedAt = null, DateTimeOffset? ActivatedAt = null, Guid Generation = default)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public AppReplacementStatus Status => new(Prepared != null ? "prepared" : Previous != null ? "active" :
        Current != null ? "finished" : "none", Prepared?.ClientId, Prepared?.ExpiresAt, Previous?.ClientId, PreparedAt);
}

internal sealed record AppSnapshot(Guid Revision, Dictionary<string, AppEntry> Apps);
internal sealed record PendingAppChange(ClientSecretOperation Operation, AppSnapshot Payload);

public sealed partial class EncryptedClientSecretStore
{
    public const string AppFile = "app-replacements.json";
    private const string AppJournal = "app-replacements.pending.json";
    private static readonly byte[] AppData = Encoding.UTF8.GetBytes("styrimp-app-replacements:v1");
    private static readonly byte[] PendingData = Encoding.UTF8.GetBytes("styrimp-app-replacements:pending:v1");
    private static byte[] Purpose(string name, bool customer) => name switch
    {
        AppFile => AppData, AppJournal => PendingData, _ => customer ? CustomerData : AssociatedData
    };

    internal Guid? OriginalId(string key)
    {
        if (key == ClientSecretKeys.Customer) return InstallationId;
        var id = key == ClientSecretKeys.AzureAd
            ? _configuration["AzureAd:ClientId"] ?? _configuration["AZURE_AD_CLIENT_ID"]
            : _configuration["PartnerCenter:ClientId"] ?? _configuration["PARTNER_CENTER_CLIENT_ID"];
        return Guid.TryParse(id, out var guid) ? guid : null;
    }

    internal CurrentClientSecret? Resolve(string key, ClientSecretPayload original, AppEntry? entry)
    {
        if (entry?.Current is { } pair)
            return new(pair.Value, entry.Generation, pair.ClientId.ToString());
        var saved = original.Credentials.GetValueOrDefault(key);
        var value = saved?.Value ?? EnvironmentValue(key);
        var id = key == ClientSecretKeys.Customer ? saved?.ClientId ?? InstallationId : OriginalId(key);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return new(value, entry?.ActivatedAt != null ? EditRevision(original, key == ClientSecretKeys.Customer,
            appsRevision: entry.Generation) : original.Revision, id?.ToString());
    }

    internal AppSnapshot ReadApps()
    {
        var snapshot = ReadEncrypted<AppSnapshot>(AppFile, false);
        if (snapshot == null) return new(Guid.Empty, new());
        Validate(snapshot);
        return snapshot;
    }

    private void Validate(AppSnapshot snapshot)
    {
        if (snapshot.Revision == Guid.Empty || snapshot.Apps == null) throw Unreadable();
        var ids = new HashSet<Guid>();
        foreach (var (key, app) in snapshot.Apps)
        {
            if (key is not (ClientSecretKeys.Customer or ClientSecretKeys.PartnerCenter) || app == null ||
                (app.Prepared != null) != app.PreparedAt.HasValue || app.Prepared != null && app.Prepared.ExpiresAt == null ||
                (app.Generation != Guid.Empty) != app.ActivatedAt.HasValue || app.Current != null && !app.ActivatedAt.HasValue ||
                app.Previous != null && (app.Current == null || app.Prepared != null) ||
                app.PreparedAt is { } at && (at == default || at.Offset != TimeSpan.Zero) ||
                app.ActivatedAt is { } changed && (changed == default || changed.Offset != TimeSpan.Zero)) throw Unreadable();
            foreach (var pair in new[] { app.Current, app.Prepared, app.Previous })
            {
                if (pair == null) continue;
                if (pair.ClientId == Guid.Empty || !ids.Add(pair.ClientId) ||
                    pair.ClientId == OriginalId(ClientSecretKeys.AzureAd) ||
                    pair.ClientId == OriginalId(key == ClientSecretKeys.Customer ? ClientSecretKeys.PartnerCenter : ClientSecretKeys.Customer) ||
                    string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length > 8192 ||
                    pair.ExpiresAt is { } expiry && (expiry == default || expiry.Offset != TimeSpan.Zero)) throw Unreadable();
            }
        }
    }

    public void CheckApps()
    {
        ReadApps();
        ReadAppPending();
    }

    internal PendingAppChange? ReadAppPending()
    {
        var pending = ReadEncrypted<PendingAppChange>(AppJournal, false);
        if (pending == null) return null;
        if (pending.Payload == null || pending.Operation == null || pending.Operation.Revision != pending.Payload.Revision)
            throw Unreadable();
        Validate(pending.Payload);
        return pending;
    }

    internal void WriteAppPending(PendingAppChange pending)
    {
        Validate(pending.Payload);
        WriteEncrypted(AppJournal, pending, false);
    }

    internal void PublishApps(AppSnapshot snapshot) => WriteEncrypted(AppFile, snapshot, false);

    internal void ClearAppPending()
    {
        File.Delete(Path.Combine(_root!, AppJournal));
        FlushDirectory();
    }

    // Reads the active credentials without completing a pending change. Null while one is open.
    public ClientSecretsMetadata? ReadSettled(DateTimeOffset now, bool customer)
    {
        ClientSecretPayload original;
        var unreadable = false;
        try
        {
            if (ReadPending(customer) != null) return null;
            original = Read(customer);
        }
        // An active replacement does not depend on the original file.
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { (original, unreadable) = (new(), true); }
        AppSnapshot? apps = null;
        try { apps = ReadAppPending() == null ? ReadApps() : null; }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { }
        var result = Metadata(original, now, customer, unreadable);
        return result with { Credentials = result.Credentials.Select(item => WithApp(item, original, apps, now)).ToArray() };
    }

    internal ClientSecretMetadata WithApp(ClientSecretMetadata item, ClientSecretPayload original, AppSnapshot? snapshot, DateTimeOffset now)
    {
        if (item.Key == ClientSecretKeys.AzureAd) return item;
        if (snapshot == null) return item with { Unreadable = true, Configured = false, ClientId = null, CheckedAt = null,
            ChangedAt = null, ExpiresAt = null, ExpiresSoon = false, Expired = false, Replacement = new("unreadable") };
        var app = snapshot.Apps.GetValueOrDefault(item.Key);
        // Edits to a self-contained replacement do not depend on the dormant original file.
        var revision = app?.Current == null
            ? EditRevision(original, item.Key == ClientSecretKeys.Customer, item.Unreadable, snapshot.Revision)
            : EditRevision(new(), item.Key == ClientSecretKeys.Customer, appsRevision: snapshot.Revision);
        item = item with { Revision = revision,
            Replacement = app == null ? null : app.Status with { OriginalUnreadable = item.Unreadable } };
        if (app?.ActivatedAt == null) return item;
        var pair = app.Current;
        var expiry = pair == null ? item.ExpiresAt : pair.ExpiresAt;
        var active = Resolve(item.Key, original, app);
        var checkedAt = active != null && _accepted.TryGetValue(item.Key, out var check) && check.At >= app.ActivatedAt &&
            System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(check.Binding,
                Binding("accepted", item.Key, active.Value, pair?.ClientId ?? (item.Key == ClientSecretKeys.Customer ? item.ClientId : null)))
            ? check.At : (DateTimeOffset?)null;
        return item with { ClientId = pair?.ClientId ?? item.ClientId, Configured = pair != null || item.Configured,
            Unreadable = pair == null && item.Unreadable, Source = pair == null ? item.Source : "override",
            InstallationAvailable = pair == null && item.InstallationAvailable, ExpiresAt = expiry,
            ExpiresSoon = expiry <= now.AddDays(30), Expired = expiry <= now, CheckedAt = checkedAt,
            ChangedAt = pair == null && item.ChangedAt > app.ActivatedAt ? item.ChangedAt : app.ActivatedAt };
    }
}

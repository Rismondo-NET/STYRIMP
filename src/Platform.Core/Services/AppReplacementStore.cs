using System.Text;

namespace Platform.Core.Services;

public sealed record AppReplacementStatus(string State, Guid? PreparedId = null, DateTimeOffset? PreparedExpiry = null,
    Guid? PreviousId = null, DateTimeOffset? PreparedAt = null, bool OriginalUnreadable = false,
    DateTimeOffset? PreviousExpiry = null, DateTimeOffset? ConfirmBy = null, DateTimeOffset? ProvenUntil = null,
    string? TrialError = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? ProvenBy { get; init; }
}

public sealed record MspActivation(Guid ClientId, Guid Generation, DateTimeOffset? ActivatedAt, DateTimeOffset? ConfirmBy);
internal sealed record TrialBinding(string Target, Guid Actor, DateTimeOffset At, byte[] Binding, byte[]? TicketHash = null);

internal sealed record AppPair(Guid ClientId, string Value, DateTimeOffset? ExpiresAt)
{
    public override string ToString() => "[redacted app]";
}

// A new activation invalidates tokens even when returning to the original client ID.
// Preparing, discarding and finishing must not disturb sessions.
internal sealed record AppEntry(AppPair? Current = null, AppPair? Prepared = null, AppPair? Previous = null,
    DateTimeOffset? PreparedAt = null, DateTimeOffset? ActivatedAt = null, Guid Generation = default,
    TrialBinding? Trial = null, TrialBinding? Proof = null, DateTimeOffset? ConfirmBy = null, string? TrialError = null,
    DateTimeOffset? SecretChangedAt = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public AppReplacementStatus Status => new(Prepared != null ? "prepared" : Previous != null ? "active" :
        Current != null ? "finished" : "none", Prepared?.ClientId, Prepared?.ExpiresAt, Previous?.ClientId, PreparedAt,
        PreviousExpiry: Previous?.ExpiresAt, ConfirmBy: ConfirmBy, ProvenUntil: Proof?.At + MspAppTrial.ProofLifetime, TrialError: TrialError) { ProvenBy = Proof?.Actor };

    internal AppPair? TargetPair => Prepared ?? Previous;
    internal MspAppFacts Facts => new(Prepared != null, Previous != null,
        Proof == null ? null : new(Proof.Target, Proof.Actor, Proof.At), ConfirmBy);
}

internal sealed record AppSnapshot(Guid Revision, Dictionary<string, AppEntry> Apps);
internal sealed record PendingAppChange(ClientSecretOperation Operation, AppSnapshot Payload);

public sealed partial class EncryptedClientSecretStore
{
    public const string AppFile = "app-replacements.json";
    private const string AppJournal = "app-replacements.pending.json";
    public const string MspFile = "msp-app.json";
    private const string MspJournal = "msp-app.pending.json";
    private static readonly byte[] AppData = Encoding.UTF8.GetBytes("styrimp-app-replacements:v1");
    private static readonly byte[] PendingData = Encoding.UTF8.GetBytes("styrimp-app-replacements:pending:v1");
    private static byte[] Purpose(string name, bool customer) => name switch
    {
        MspFile => "styrimp-msp-app:v1"u8.ToArray(), MspJournal => "styrimp-msp-app:pending:v1"u8.ToArray(),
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
            return new(pair.Value, key == ClientSecretKeys.AzureAd
                ? new Guid(Binding("msp-credential", key, pair.Value, pair.ClientId).AsSpan(0, 16))
                : entry.Generation, pair.ClientId.ToString());
        var saved = original.Credentials.GetValueOrDefault(key);
        var value = saved?.Value ?? EnvironmentValue(key);
        var id = key == ClientSecretKeys.Customer ? saved?.ClientId ?? InstallationId : OriginalId(key);
        if (string.IsNullOrWhiteSpace(value)) return null;
        return new(value, entry?.ActivatedAt != null ? EditRevision(original, key == ClientSecretKeys.Customer,
            appsRevision: entry.Generation) : original.Revision, id?.ToString());
    }

    internal Guid MspTenant => Guid.TryParse(_configuration["AzureAd:TenantId"] ?? _configuration["AZURE_AD_TENANT_ID"],
        out var tenant) ? tenant : Guid.Empty;

    internal byte[] BindTrial(string target, AppPair pair) => Binding("msp-trial", $"{MspTenant:D}/{target}", pair.Value, pair.ClientId);

    public MspActivation Msp()
    {
        var entry = ReadApps(true).Apps.GetValueOrDefault(ClientSecretKeys.AzureAd);
        return new(entry?.Current?.ClientId ?? OriginalId(ClientSecretKeys.AzureAd) ?? Guid.Empty,
            entry?.Generation ?? Guid.Empty, entry?.ActivatedAt, entry?.ConfirmBy);
    }

    // A prepared app, an unconfirmed switch or a return to the installation ID
    // cannot take the place of a refused registration during reinstallation.
    public bool HasActiveReplacement(string key)
    {
        if (key is not (ClientSecretKeys.AzureAd or ClientSecretKeys.PartnerCenter)) return false;
        var msp = key == ClientSecretKeys.AzureAd;
        return OriginalId(key) is { } original && original != Guid.Empty && ReadAppPending(msp) == null &&
            ReadApps(msp).Apps.GetValueOrDefault(key) is { Current: { } active, ConfirmBy: null } &&
            active.ClientId != original;
    }

    // An unreadable journal also needs recovery. Its contents are never an active app.
    public bool MspJournalPending()
    {
        try { return ReadAppPending(true) != null; }
        catch (ClientSecretException) { return true; }
    }

    // A readable open change. Unlike MspJournalPending, a damaged journal is not a change in progress.
    public bool AppChangePending(string key)
    {
        try { return ReadAppPending(key == ClientSecretKeys.AzureAd) != null; }
        catch (ClientSecretException) { return false; }
    }

    internal AppSnapshot ReadApps(bool msp = false)
    {
        var snapshot = ReadEncrypted<AppSnapshot>(msp ? MspFile : AppFile, false);
        if (snapshot == null) return new(Guid.Empty, new());
        Validate(snapshot, msp);
        return snapshot;
    }

    private void Validate(AppSnapshot snapshot, bool msp)
    {
        if (snapshot.Revision == Guid.Empty || snapshot.Apps == null || msp && snapshot.Apps.Count != 1) throw Unreadable();
        var ids = new HashSet<Guid>();
        foreach (var (key, app) in snapshot.Apps)
        {
            if ((msp ? key != ClientSecretKeys.AzureAd : key is not (ClientSecretKeys.Customer or ClientSecretKeys.PartnerCenter)) || app == null ||
                app.Trial != null && app.Proof != null ||
                app.ConfirmBy is { } deadline && (!msp || app.Previous == null || deadline.Offset != TimeSpan.Zero ||
                    deadline != app.ActivatedAt + MspAppTrial.ConfirmWindow || app.Trial != null || app.Proof != null) ||
                (app.Prepared != null) != app.PreparedAt.HasValue || app.Prepared != null && app.Prepared.ExpiresAt == null ||
                (app.Generation != Guid.Empty) != app.ActivatedAt.HasValue || app.Current != null && !app.ActivatedAt.HasValue ||
                app.Previous != null && (app.Current == null || app.Prepared != null) ||
                app.PreparedAt is { } at && (at == default || at.Offset != TimeSpan.Zero) ||
                app.ActivatedAt is { } changed && (changed == default || changed.Offset != TimeSpan.Zero)) throw Unreadable();
            if ((app.Trial ?? app.Proof) is { } trial && (!msp || trial.Actor == Guid.Empty ||
                trial.Target != MspAppTrial.Target(app.Facts) || trial.At == default || trial.At.Offset != TimeSpan.Zero ||
                trial.Binding?.Length != 32 || (app.Trial != null ? trial.TicketHash?.Length != 32 : trial.TicketHash != null)))
                throw Unreadable();
            foreach (var pair in new[] { app.Current, app.Prepared, app.Previous })
            {
                if (pair == null) continue;
                if (pair.ClientId == Guid.Empty || !ids.Add(pair.ClientId) ||
                    !msp && pair.ClientId == OriginalId(ClientSecretKeys.AzureAd) ||
                    msp && pair.ClientId == OriginalId(ClientSecretKeys.PartnerCenter) ||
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
        ReadApps(true);
        ReadAppPending(true);
    }

    internal PendingAppChange? ReadAppPending(bool msp = false)
    {
        var pending = ReadEncrypted<PendingAppChange>(msp ? MspJournal : AppJournal, false);
        if (pending == null) return null;
        if (pending.Payload == null || pending.Operation == null || pending.Operation.Revision != pending.Payload.Revision ||
            (pending.Operation.Key == ClientSecretKeys.AzureAd) != msp)
            throw Unreadable();
        Validate(pending.Payload, msp);
        return pending;
    }

    internal void WriteAppPending(PendingAppChange pending)
    {
        var msp = pending.Operation.Key == ClientSecretKeys.AzureAd;
        Validate(pending.Payload, msp);
        WriteEncrypted(msp ? MspJournal : AppJournal, pending, false);
    }

    internal void PublishApps(AppSnapshot snapshot, bool msp = false) => WriteEncrypted(msp ? MspFile : AppFile, snapshot, false);

    internal void ClearAppPending(bool msp = false)
    {
        File.Delete(Path.Combine(_root!, msp ? MspJournal : AppJournal));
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
        ClientSecretMetadata Settled(ClientSecretMetadata item)
        {
            var msp = item.Key == ClientSecretKeys.AzureAd;
            AppSnapshot? apps = null;
            try { apps = ReadAppPending(msp) == null ? ReadApps(msp) : null; }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { }
            return WithApp(item, original, apps, now);
        }
        var result = Metadata(original, now, customer, unreadable);
        return result with { Credentials = result.Credentials.Select(Settled).ToArray() };
    }

    internal ClientSecretMetadata WithApp(ClientSecretMetadata item, ClientSecretPayload original, AppSnapshot? snapshot, DateTimeOffset now)
    {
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
        var checkedAt = active != null && _accepted.TryGetValue(item.Key, out var check) && check.At >= (app.SecretChangedAt ?? app.ActivatedAt) &&
            System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(check.Binding,
                Binding("accepted", item.Key, active.Value, pair?.ClientId ?? (item.Key == ClientSecretKeys.Customer ? item.ClientId : null)))
            ? check.At : (DateTimeOffset?)null;
        return item with { ClientId = pair?.ClientId ?? item.ClientId, Configured = pair != null || item.Configured,
            Unreadable = pair == null && item.Unreadable, Source = pair == null ? item.Source : "override",
            InstallationAvailable = pair == null && item.InstallationAvailable, ExpiresAt = expiry,
            ExpiresSoon = expiry <= now.AddDays(30), Expired = expiry <= now, CheckedAt = checkedAt,
            ChangedAt = pair == null && item.ChangedAt > app.ActivatedAt ? item.ChangedAt : app.SecretChangedAt ?? app.ActivatedAt };
    }
}

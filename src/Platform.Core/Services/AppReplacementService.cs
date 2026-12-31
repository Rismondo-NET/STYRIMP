namespace Platform.Core.Services;

public sealed record AppImpact(int Customers, int? Approved = null, int? DeviceOperations = null, int? UnknownDeviceOperations = null,
    bool? Costs = null, bool? Invoices = null, int? Staff = null, int? RecentSignIns = null, IReadOnlyList<string>? LegacyStaff = null,
    IReadOnlyList<string>? RestrictedLegacyStaff = null);

public interface IAppReplacementChecks
{
    Task<AppImpact> ImpactAsync(string key, CancellationToken token);
    Task CheckAsync(string key, Guid clientId, string value, AppImpact impact, CancellationToken token);
    Task<IAsyncDisposable> GuardDevicesAsync(CancellationToken token);
}

public sealed partial class ClientSecretRotationService
{
    private IAppReplacementChecks Checks => checks ?? throw new ClientSecretException("APP_CHECK_UNAVAILABLE",
        "App checks are unavailable. Check the server configuration.");

    public static void EnsureReplaceable(string key)
    {
        EncryptedClientSecretStore.EnsureSupported(key);
    }

    private bool EnsureDistinct(AppSnapshot apps, string key, Guid id, bool recovery = false)
    {
        var msp = key == ClientSecretKeys.AzureAd;
        var others = new[] { ClientSecretKeys.AzureAd, ClientSecretKeys.Customer, ClientSecretKeys.PartnerCenter }
            .Where(other => other != key).ToArray();
        AppSnapshot separate;
        try { separate = store.ReadApps(!msp); }
        catch (ClientSecretException) when (recovery) { return false; }
        Guid? savedCustomerId = null;
        var compared = true;
        if (key != ClientSecretKeys.Customer)
        {
            try { savedCustomerId = store.Read(true).Credentials.GetValueOrDefault(ClientSecretKeys.Customer)?.ClientId; }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
            {
                // An emergency return over SSH must not depend on the other app's damaged file.
                compared = false;
                if (!recovery) throw new ClientSecretException(ex.Code,
                    "The original Customer Portal file cannot be read. Restore it before comparing app IDs.");
            }
        }
        if (id == Guid.Empty || id == savedCustomerId || others.Any(other =>
            id == store.OriginalId(other) ||
            (apps.Apps.GetValueOrDefault(other) ?? separate.Apps.GetValueOrDefault(other)) is { } entry &&
            (id == entry.Current?.ClientId || id == entry.Prepared?.ClientId || id == entry.Previous?.ClientId)))
            throw new ClientSecretException("CREDENTIAL_CLIENT_ID_INVALID", "Use a different client ID for each app, including prepared and previous apps.", 400);
        return compared;
    }

    private static ClientSecretException InvalidState() => new("APP_REPLACEMENT_CONFLICT",
        "This step is unavailable. Reload App registrations and check the current app.", 409);

    public async Task<(ClientSecretsMetadata Metadata, AppImpact? Impact)> ChangeAppAsync(string key, string step,
        Guid expectedRevision, Guid? actor, CancellationToken token, Guid? clientId = null, string? value = null,
        DateTimeOffset? expiresAt = null, string? recoveryReason = null, Guid? objectId = null)
    {
        EnsureReplaceable(key);
        var ssh = actor == null && !string.IsNullOrWhiteSpace(recoveryReason);
        var msp = key == ClientSecretKeys.AzureAd;
        if (actor == null && !ssh || step == "force-back" && !ssh || step == "force-switch" && (!msp || !ssh)) throw InvalidState();
        await using var lease = await store.AcquireLockAsync(token);
        var customer = key == ClientSecretKeys.Customer;
        var (apps, original, _) = await ForEditAsync(key, expectedRevision, token);
        var entry = apps.Apps.GetValueOrDefault(key) ?? new();
        if (msp) CheckStep(step, entry, objectId, ssh);
        var current = store.Resolve(key, original, entry);
        if (current == null || !Guid.TryParse(current.ClientId, out var currentId) || currentId == Guid.Empty)
            throw new ClientSecretException("APP_NOT_CONFIGURED", "Set up the current app before replacing it.", 409);
        var op = AppOperation(apps, key, actor, ssh ? "break-glass" : "console", "App " + step + (ssh ? " · " + recoveryReason : ""), expiresAt);
        var switching = step is "switch" or "force-switch" or "back" or "force-back";
        AppImpact? impact = null;
        switch (step)
        {
            case "prepare" when entry.Previous == null && entry.Prepared == null:
                if (clientId == null || clientId == currentId || string.IsNullOrWhiteSpace(value) || value.Length > 8192 ||
                    expiresAt == null || expiresAt <= Now)
                    throw new ClientSecretException("APP_DETAILS_INVALID", "Enter a new client ID, secret value and future expiry date.", 400);
                // The current app differs here, so the original was replaced. It returns only through recovery.
                if (key != ClientSecretKeys.Customer && clientId == store.OriginalId(key))
                    throw new ClientSecretException("CREDENTIAL_CLIENT_ID_INVALID",
                        "This is the client ID of the original app from the installation, which was already replaced. Register a new app, or return to the original with clear-app over SSH.", 400);
                EnsureDistinct(apps, key, clientId.Value);
                entry = entry with { Prepared = new(clientId.Value, value, expiresAt.Value.ToUniversalTime()) };
                impact = await CheckPairAsync(op, entry.Prepared, false, token);
                entry = entry with { PreparedAt = Now };
                break;
            case "review" when entry.Prepared != null || entry.Previous != null:
                impact = await Checks.ImpactAsync(key, token);
                await WriteAuditAsync(op, "reviewed", token);
                return (Metadata(), impact);
            case "discard" when entry.Prepared != null:
                entry = entry with { Prepared = null, PreparedAt = null, Trial = null, Proof = null, TrialError = null };
                break;
            case "switch" or "force-switch" when entry.Prepared is { } next:
                if (next.ClientId == currentId || next.ExpiresAt <= Now)
                    throw new ClientSecretException("APP_PREPARATION_INVALID", "Discard this preparation and check a new app and secret.", 409);
                EnsureDistinct(apps, key, next.ClientId);
                await CheckPairAsync(op, next, false, token);
                if (msp) CheckStep(step, entry, objectId, ssh);
                var expiry = entry.Current == null ? store.Metadata(original, Now, customer)
                    .Credentials.Single(c => c.Key == key).ExpiresAt : entry.Current.ExpiresAt;
                entry = new(next, Previous: new(currentId, current.Value, expiry));
                break;
            case "back" or "force-back" when entry.Previous is { } previous:
                if (!EnsureDistinct(apps, key, previous.ClientId, step == "force-back"))
                    op.Reason += " · Another app file is unreadable, app IDs not compared";
                if (step == "back")
                {
                    await CheckPairAsync(op, previous, true, token);
                    if (msp) CheckStep(step, entry, objectId, ssh);
                }
                entry = RestorePair(key, previous);
                break;
            case "finish" when entry.Previous != null:
                entry = entry with { Previous = null, Trial = null, Proof = null, TrialError = null };
                break;
            default: throw InvalidState();
        }
        if (msp && switching && !ssh)
        {
            op.ProvenApp = entry.Current?.ClientId ?? store.OriginalId(key);
            op.ProvenTenant = store.MspTenant;
        }
        apps.Apps[key] = entry;
        await PublishAppAsync(apps, op, switching, token, guard: key == ClientSecretKeys.PartnerCenter && step is "switch" or "back");
        return (Metadata(), impact);
    }

    private AppEntry RestorePair(string key, AppPair previous)
    {
        // Drop the overlay only if the original can supply this exact pair.
        CurrentClientSecret? baseline = null;
        try { baseline = store.Resolve(key, store.Read(key == ClientSecretKeys.Customer), null); }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { }
        return new(baseline?.ClientId == previous.ClientId.ToString() && baseline.Value == previous.Value ? null : previous);
    }

    private async Task<AppImpact> CheckPairAsync(ClientSecretOperation op, AppPair pair, bool previous, CancellationToken token)
    {
        var impact = await Checks.ImpactAsync(op.Key, token);
        try
        {
            await Checks.CheckAsync(op.Key, pair.ClientId, pair.Value, impact, token);
        }
        catch (Exception ex)
        {
            await WriteAuditAsync(op, "validation_failed", CancellationToken.None);
            if (previous)
                throw new ClientSecretException("APP_PREVIOUS_REJECTED",
                    "The previous app could not be verified. The current app is unchanged. Check the old app or use force-back over SSH.", ex is ClientSecretException e ? e.StatusCode : 502)
                    { RetryAfter = (ex as ClientSecretException)?.RetryAfter };
            throw;
        }
        await WriteAuditAsync(op, "checked", token);
        return impact;
    }

    private async Task<ClientSecretsMetadata> UpdateAppAsync(AppSnapshot apps, string key, AppEntry entry,
        string? value, DateTimeOffset expiresAt, Guid? actor, string source, string? reason, CancellationToken token)
    {
        if (expiresAt <= Now)
            throw new ClientSecretException("CREDENTIAL_EXPIRY_INVALID", "Enter a future expiry date from Entra.", 400);
        var current = entry.Current!;
        var op = AppOperation(apps, key, actor, source, reason ?? "Replace secret", expiresAt);
        if (value != null)
        {
            try { await validator.ValidateAsync(key, value, token, current.ClientId); }
            catch { await WriteAuditAsync(op, "validation_failed", CancellationToken.None); throw; }
        }
        apps.Apps[key] = entry with { Current = current with { Value = value ?? current.Value, ExpiresAt = expiresAt.ToUniversalTime() },
            ActivatedAt = value == null || key == ClientSecretKeys.AzureAd ? entry.ActivatedAt : Now,
            SecretChangedAt = value != null && key == ClientSecretKeys.AzureAd ? Now : entry.SecretChangedAt,
            Generation = value != null && key == ClientSecretKeys.PartnerCenter ? op.Revision : entry.Generation };
        await PublishAppAsync(apps, op, false, token);
        if (value != null) store.Accepted(key, value, current.ClientId);
        return Metadata();
    }

    private ClientSecretOperation AppOperation(AppSnapshot apps, string key, Guid? actor, string source,
        string reason, DateTimeOffset? expiry) => new()
    {
        Revision = Guid.NewGuid(), PreviousRevision = apps.Revision, Key = key, UserId = actor,
        Source = source, Reason = reason, RequestedAt = Now, ExpiresAt = expiry?.ToUniversalTime()
    };

    private async Task ClearAppsAsync(string key, string reason, CancellationToken token, bool resetAll = false)
    {
        AppSnapshot apps;
        var msp = key == ClientSecretKeys.AzureAd;
        var damaged = false;
        try
        {
            await ReconcileAppsAsync(token, msp);
            apps = store.ReadApps(msp);
        }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            if (!msp && key is not ("all" or "apps")) throw new ClientSecretException(ex.Code, "App replacements cannot be read. Restore the backup or use clear apps over SSH.");
            damaged = true;
            apps = new(Guid.Empty, new());
        }
        var keys = (key is "all" or "apps" ? new[] { ClientSecretKeys.PartnerCenter, ClientSecretKeys.Customer } : [key])
            .Where(k => damaged || apps.Apps.GetValueOrDefault(k)?.Status.State is "prepared" or "active" or "finished").ToArray();
        if (keys.Length == 0) return;
        if (!resetAll && key is not ("all" or "apps"))
        {
            // The replacement may hold the only usable pair. Only the explicit reset of both apps gives it up.
            try
            {
                if (!Guid.TryParse(store.Resolve(key, store.Read(key == ClientSecretKeys.Customer), null)?.ClientId, out _))
                    throw new ClientSecretException("APP_NOT_CONFIGURED",
                        "There is no original app to return to, so this replacement was kept. Restore the original first. To give up both replacements anyway, use clear apps.", 409);
            }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
            {
                throw new ClientSecretException(ex.Code,
                    "The original credential file cannot be read, so this replacement was kept. Restore the file from a backup first. To give up both replacements anyway, use clear apps.");
            }
        }
        var op = AppOperation(apps, key, null, "break-glass", "Clear app replacements · " + reason, null);
        if (damaged) await WriteAuditAsync(op, "recovery_from_unreadable_store", token);
        foreach (var k in keys) apps.Apps[k] = new(ActivatedAt: Now, Generation: op.Revision);
        await PublishAppAsync(apps, op, false, token);
    }

    private async Task PublishAppAsync(AppSnapshot apps, ClientSecretOperation op, bool switching,
        CancellationToken token, bool guard = false)
    {
        var msp = op.Key == ClientSecretKeys.AzureAd;
        if (switching)
        {
            var activated = Now;
            apps.Apps[op.Key] = apps.Apps[op.Key] with { ActivatedAt = activated, Generation = op.Revision,
                ConfirmBy = msp && op.ProvenApp != null && apps.Apps[op.Key].Previous != null
                    ? activated + MspAppTrial.ConfirmWindow : null };
        }
        var snapshot = apps with { Revision = op.Revision };
        store.WriteAppPending(new(op, snapshot));
        await WriteAuditAsync(op, "prepare", token);
        // Keep the database gate through the atomic rename. Never replay a provider call on recovery.
        await using (var gate = guard ? await Checks.GuardDevicesAsync(token) : null)
        {
            if (switching && !msp) apps.Apps[op.Key] = apps.Apps[op.Key] with { ActivatedAt = Now };
            store.PublishApps(snapshot, msp);
        }
        await WriteAuditAsync(op, op.Completion, CancellationToken.None);
        store.ClearAppPending(msp);
    }

    private async Task ReconcileAppsAsync(CancellationToken token, bool msp = false)
    {
        PendingAppChange? pending;
        try { pending = store.ReadAppPending(msp); }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            var current = store.ReadApps(msp);
            if (current.Revision == Guid.Empty) throw;
            await WriteAuditAsync(AppOperation(current, msp ? ClientSecretKeys.AzureAd : "apps", null, "system", "Discard unreadable app change journal", null),
                "recovery_from_unreadable_store", token);
            store.ClearAppPending(msp);
            return;
        }
        if (pending == null) return;
        await ReconcileJournalAsync(pending.Operation, () => store.ReadApps(msp).Revision, () => store.ClearAppPending(msp), token);
    }
}

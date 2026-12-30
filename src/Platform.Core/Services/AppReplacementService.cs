namespace Platform.Core.Services;

public sealed record AppImpact(int Customers, int? Approved = null, int? DeviceOperations = null, int? UnknownDeviceOperations = null,
    bool? Costs = null, bool? Invoices = null);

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
        if (key == ClientSecretKeys.AzureAd)
            throw new ClientSecretException("APP_REPLACEMENT_UNAVAILABLE", "STYRIMP - MSP cannot be replaced yet. You can still replace its secret.", 400);
    }

    private bool EnsureDistinct(AppSnapshot apps, string key, Guid id, bool recovery = false)
    {
        var other = key == ClientSecretKeys.Customer ? ClientSecretKeys.PartnerCenter : ClientSecretKeys.Customer;
        var entry = apps.Apps.GetValueOrDefault(other);
        Guid? savedCustomerId = null;
        var compared = true;
        if (other == ClientSecretKeys.Customer)
        {
            try { savedCustomerId = store.Read(true).Credentials.GetValueOrDefault(other)?.ClientId; }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
            {
                // An emergency return over SSH must not depend on the other app's damaged file.
                compared = false;
                if (!recovery) throw new ClientSecretException(ex.Code,
                    "The original Customer Portal file cannot be read. Restore it before comparing app IDs.");
            }
        }
        if (id == Guid.Empty || id == store.OriginalId(ClientSecretKeys.AzureAd) || id == store.OriginalId(other) ||
            id == entry?.Current?.ClientId || id == entry?.Prepared?.ClientId || id == entry?.Previous?.ClientId ||
            id == savedCustomerId)
            throw new ClientSecretException("CREDENTIAL_CLIENT_ID_INVALID", "Use a different client ID for each app, including prepared and previous apps.", 400);
        return compared;
    }

    private static ClientSecretException InvalidState() => new("APP_REPLACEMENT_CONFLICT",
        "This step is unavailable. Reload App registrations and check the current app.", 409);

    public async Task<(ClientSecretsMetadata Metadata, AppImpact? Impact)> ChangeAppAsync(string key, string step,
        Guid expectedRevision, Guid? actor, CancellationToken token, Guid? clientId = null, string? value = null,
        DateTimeOffset? expiresAt = null, string? recoveryReason = null)
    {
        EnsureReplaceable(key);
        var ssh = actor == null && !string.IsNullOrWhiteSpace(recoveryReason);
        if (actor == null && !ssh || step == "force-back" && !ssh) throw InvalidState();
        await using var lease = await store.AcquireLockAsync(token);
        var customer = key == ClientSecretKeys.Customer;
        var (apps, original, _) = await ForEditAsync(key, expectedRevision, token);
        var entry = apps.Apps.GetValueOrDefault(key) ?? new();
        var current = store.Resolve(key, original, entry);
        if (current == null || !Guid.TryParse(current.ClientId, out var currentId) || currentId == Guid.Empty)
            throw new ClientSecretException("APP_NOT_CONFIGURED", "Set up the current app before replacing it.", 409);
        var op = AppOperation(apps, key, actor, ssh ? "break-glass" : "console", "App " + step + (ssh ? " · " + recoveryReason : ""), expiresAt);
        var switching = step is "switch" or "back" or "force-back";
        AppImpact? impact = null;
        switch (step)
        {
            case "prepare" when entry.Previous == null && entry.Prepared == null:
                if (clientId == null || clientId == currentId || string.IsNullOrWhiteSpace(value) || value.Length > 8192 ||
                    expiresAt == null || expiresAt <= DateTimeOffset.UtcNow)
                    throw new ClientSecretException("APP_DETAILS_INVALID", "Enter a new client ID, secret value and future expiry date.", 400);
                EnsureDistinct(apps, key, clientId.Value);
                entry = entry with { Prepared = new(clientId.Value, value, expiresAt.Value.ToUniversalTime()) };
                impact = await CheckPairAsync(op, entry.Prepared, false, token);
                entry = entry with { PreparedAt = DateTimeOffset.UtcNow };
                break;
            case "review" when entry.Prepared != null || entry.Previous != null:
                impact = await Checks.ImpactAsync(key, token);
                await WriteAuditAsync(op, "reviewed", token);
                return (Metadata(), impact);
            case "discard" when entry.Prepared != null:
                entry = entry with { Prepared = null, PreparedAt = null };
                break;
            case "switch" when entry.Prepared is { } next:
                if (next.ClientId == currentId || next.ExpiresAt <= DateTimeOffset.UtcNow)
                    throw new ClientSecretException("APP_PREPARATION_INVALID", "Discard this preparation and check a new app and secret.", 409);
                EnsureDistinct(apps, key, next.ClientId);
                await CheckPairAsync(op, next, false, token);
                var expiry = entry.Current == null ? store.Metadata(original, DateTimeOffset.UtcNow, customer)
                    .Credentials.Single(c => c.Key == key).ExpiresAt : entry.Current.ExpiresAt;
                entry = new(next, Previous: new(currentId, current.Value, expiry));
                break;
            case "back" or "force-back" when entry.Previous is { } previous:
                if (!EnsureDistinct(apps, key, previous.ClientId, step == "force-back"))
                    op.Reason += " · Customer Portal file unreadable, app IDs not compared";
                if (step == "back") await CheckPairAsync(op, previous, true, token);
                // Drop the overlay only if the original can supply this exact pair.
                CurrentClientSecret? baseline = null;
                try { baseline = store.Resolve(key, store.Read(customer), null); }
                catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { }
                entry = new(baseline?.ClientId == previous.ClientId.ToString() && baseline.Value == previous.Value ? null : previous);
                break;
            case "finish" when entry.Previous != null:
                entry = entry with { Previous = null };
                break;
            default: throw InvalidState();
        }
        apps.Apps[key] = entry;
        await PublishAppAsync(apps, op, switching, token, guard: key == ClientSecretKeys.PartnerCenter && step is "switch" or "back");
        return (Metadata(), impact);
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
        if (expiresAt <= DateTimeOffset.UtcNow)
            throw new ClientSecretException("CREDENTIAL_EXPIRY_INVALID", "Enter a future expiry date from Entra.", 400);
        var current = entry.Current!;
        var op = AppOperation(apps, key, actor, source, reason ?? "Replace secret", expiresAt);
        if (value != null)
        {
            try { await validator.ValidateAsync(key, value, token, current.ClientId); }
            catch { await WriteAuditAsync(op, "validation_failed", CancellationToken.None); throw; }
        }
        apps.Apps[key] = entry with { Current = current with { Value = value ?? current.Value, ExpiresAt = expiresAt.ToUniversalTime() },
            ActivatedAt = value == null ? entry.ActivatedAt : DateTimeOffset.UtcNow,
            Generation = value != null && key == ClientSecretKeys.PartnerCenter ? op.Revision : entry.Generation };
        await PublishAppAsync(apps, op, false, token);
        if (value != null) store.Accepted(key, value, current.ClientId);
        return Metadata();
    }

    private static ClientSecretOperation AppOperation(AppSnapshot apps, string key, Guid? actor, string source,
        string reason, DateTimeOffset? expiry) => new()
    {
        Revision = Guid.NewGuid(), PreviousRevision = apps.Revision, Key = key, UserId = actor,
        Source = source, Reason = reason, RequestedAt = DateTimeOffset.UtcNow, ExpiresAt = expiry?.ToUniversalTime()
    };

    private async Task ClearAppsAsync(string key, string reason, CancellationToken token)
    {
        AppSnapshot apps;
        var damaged = false;
        try
        {
            await ReconcileAppsAsync(token);
            apps = store.ReadApps();
        }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            if (key is not ("all" or "apps")) throw new ClientSecretException(ex.Code, "App replacements cannot be read. Restore the backup or use clear apps over SSH.");
            damaged = true;
            apps = new(Guid.Empty, new());
        }
        var keys = (key is "all" or "apps" ? new[] { ClientSecretKeys.PartnerCenter, ClientSecretKeys.Customer } : [key])
            .Where(k => damaged || apps.Apps.GetValueOrDefault(k)?.Status.State is "prepared" or "active" or "finished").ToArray();
        if (keys.Length == 0) return;
        if (key is not ("all" or "apps"))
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
        foreach (var k in keys) apps.Apps[k] = new(ActivatedAt: DateTimeOffset.UtcNow, Generation: op.Revision);
        await PublishAppAsync(apps, op, false, token);
    }

    private async Task PublishAppAsync(AppSnapshot apps, ClientSecretOperation op, bool switching,
        CancellationToken token, bool guard = false)
    {
        if (switching) apps.Apps[op.Key] = apps.Apps[op.Key] with { ActivatedAt = DateTimeOffset.UtcNow, Generation = op.Revision };
        var snapshot = apps with { Revision = op.Revision };
        store.WriteAppPending(new(op, snapshot));
        await WriteAuditAsync(op, "prepare", token);
        // Keep the database gate through the atomic rename. Never replay a provider call on recovery.
        await using (var gate = guard ? await Checks.GuardDevicesAsync(token) : null)
        {
            if (switching) apps.Apps[op.Key] = apps.Apps[op.Key] with { ActivatedAt = DateTimeOffset.UtcNow };
            store.PublishApps(snapshot);
        }
        await WriteAuditAsync(op, "success", CancellationToken.None);
        store.ClearAppPending();
    }

    private async Task ReconcileAppsAsync(CancellationToken token)
    {
        PendingAppChange? pending;
        try { pending = store.ReadAppPending(); }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            var current = store.ReadApps();
            if (current.Revision == Guid.Empty) throw;
            await WriteAuditAsync(AppOperation(current, "apps", null, "system", "Discard unreadable app change journal", null),
                "recovery_from_unreadable_store", token);
            store.ClearAppPending();
            return;
        }
        if (pending == null) return;
        await ReconcileJournalAsync(pending.Operation, () => store.ReadApps().Revision, store.ClearAppPending, token);
    }
}

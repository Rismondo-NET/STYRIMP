namespace Platform.Core.Services;

public sealed partial class ClientSecretRotationService(
    EncryptedClientSecretStore store,
    IClientSecretValidator validator,
    IClientSecretRotationAudit audit,
    IAppReplacementChecks? checks = null,
    TimeProvider? clock = null)
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<ClientSecretsMetadata> GetMetadataAsync(CancellationToken cancellationToken)
    {
        if (!store.Enabled) return Metadata();
        await using var lease = await store.AcquireLockAsync(cancellationToken);
        foreach (var msp in new[] { false, true })
        {
            try { await ReconcileAppsAsync(cancellationToken, msp); }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { }
        }
        foreach (var customer in new[] { false, true })
        {
            try { await ReconcileAsync(cancellationToken, customer); }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { }
        }
        return Metadata();
    }

    private ClientSecretsMetadata Metadata()
    {
        var now = Now;
        AppSnapshot? staffApp;
        try { store.ReadAppPending(true); staffApp = store.ReadApps(true); }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { staffApp = null; }
        AppSnapshot? apps;
        try { store.ReadAppPending(); apps = store.ReadApps(); }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE") { apps = null; }
        ClientSecretsMetadata Snapshot(bool customer)
        {
            ClientSecretPayload original;
            var unreadable = false;
            try
            {
                store.ReadPending(customer);
                original = store.Read(customer);
            }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE")
            {
                original = new();
                unreadable = true;
            }
            var result = store.Metadata(original, now, customer, unreadable);
            return result with { Credentials = result.Credentials.Select(item => store.WithApp(item, original, item.Key == ClientSecretKeys.AzureAd ? staffApp : apps, now)).ToArray() };
        }
        var staff = Snapshot(false);
        return staff with { Credentials = [.. staff.Credentials, .. Snapshot(true).Credentials] };
    }

    public async Task<ClientSecretsMetadata> ReplaceAsync(string key, string value, DateTimeOffset expiresAt,
        Guid expectedRevision, Guid? userId, string source, string? reason, CancellationToken cancellationToken, Guid? clientId = null)
    {
        EncryptedClientSecretStore.EnsureSupported(key);
        var customer = key == ClientSecretKeys.Customer;
        if (customer ? !store.ValidCustomerId(clientId) : clientId.HasValue)
            throw new ClientSecretException("CREDENTIAL_CLIENT_ID_INVALID", "Enter a distinct customer application ID from Entra.", 400);
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192)
        {
            throw new ClientSecretException("CREDENTIAL_VALUE_INVALID", "Enter a client secret of at most 8,192 characters.", 400);
        }
        if (expiresAt <= DateTimeOffset.UtcNow)
        {
            throw new ClientSecretException("CREDENTIAL_EXPIRY_INVALID", "Enter the future expiry date shown in Entra for this replacement.", 400);
        }

        await using var lease = await store.AcquireLockAsync(cancellationToken);
        var (apps, current, _) = await ForEditAsync(key, expectedRevision, cancellationToken);
        var app = apps.Apps.GetValueOrDefault(key);
        if (customer)
        {
            var activeId = app?.Current?.ClientId ?? current.Credentials.GetValueOrDefault(key)?.ClientId ?? store.InstallationId;
            if (activeId != null && clientId != activeId)
                throw new ClientSecretException("APP_REPLACEMENT_REQUIRED", "To change the client ID, choose Replace app in App registrations.", 409);
            EnsureDistinct(apps, key, clientId!.Value);
        }
        if (app?.Current != null)
            return await UpdateAppAsync(apps, key, app, value, expiresAt, userId, source, reason, cancellationToken);
        var operation = CreateOperation(current, key, userId, source, reason, expiresAt, clientId);
        await ValidateAsync(operation, value, cancellationToken);

        var credentials = new Dictionary<string, ClientSecretValue>(current.Credentials, StringComparer.Ordinal)
        {
            [key] = new()
            {
                ClientId = clientId, Value = value, ExpiresAt = expiresAt.ToUniversalTime(), ChangedAt = operation.RequestedAt
            }
        };
        var payload = new ClientSecretPayload
        {
            Revision = operation.Revision, UpdatedAt = operation.RequestedAt, Credentials = credentials,
            InstallationDates = current.InstallationDates, InstallationActivations = current.InstallationActivations
        };
        await ActivateAsync(operation, payload, cancellationToken, () => credentials[key].ChangedAt = DateTimeOffset.UtcNow);
        store.Accepted(key, value, clientId);
        return Metadata();
    }

    private async Task ValidateAsync(ClientSecretOperation operation, string? value, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 8192)
                throw new ClientSecretException("CREDENTIAL_NOT_CONFIGURED", "The installation secret is unavailable. Keep the saved secret or replace it.", 400);
            await validator.ValidateAsync(operation.Key, value, cancellationToken, operation.ClientId);
        }
        catch
        {
            await WriteAuditAsync(operation, "validation_failed", CancellationToken.None);
            throw;
        }
    }

    public async Task<ClientSecretsMetadata> CheckAsync(string key, Guid revision, Guid userId, CancellationToken token)
    {
        EncryptedClientSecretStore.EnsureSupported(key);
        await using var lease = await store.AcquireLockAsync(token);
        var customer = key == ClientSecretKeys.Customer;
        var (apps, current, _) = await ForEditAsync(key, revision, token);
        var app = apps.Apps.GetValueOrDefault(key);
        var saved = current.Credentials.GetValueOrDefault(key);
        var id = app?.Current?.ClientId ?? (customer ? saved?.ClientId ?? store.InstallationId : null);
        var operation = CreateOperation(current, key, userId, "console", "Check secret", null, id);
        var value = store.Resolve(key, current, app)?.Value;
        store.BeginCheck(key);
        await ValidateAsync(operation, value, token);
        await WriteAuditAsync(operation, "checked", CancellationToken.None);
        store.Accepted(key, value!, id);
        return Metadata();
    }

    public async Task<ClientSecretsMetadata> ChangeOverrideAsync(string key, Guid revision, Guid userId,
        DateTimeOffset? expiry, CancellationToken token)
    {
        EncryptedClientSecretStore.EnsureSupported(key);
        await using var lease = await store.AcquireLockAsync(token);
        var customer = key == ClientSecretKeys.Customer;
        var (apps, current, unreadable) = await ForEditAsync(key, revision, token, allowRemoval: !expiry.HasValue);
        var app = apps.Apps.GetValueOrDefault(key);
        if (app?.Current != null && expiry.HasValue)
            return await UpdateAppAsync(apps, key, app, null, expiry.Value, userId, "console", "Correct expiry date", token);
        var activeId = app?.Current?.ClientId ?? current.Credentials.GetValueOrDefault(key)?.ClientId;
        if (!expiry.HasValue && activeId != null && store.OriginalId(key) is { } installed && installed != activeId)
            throw new ClientSecretException("APP_REPLACEMENT_REQUIRED",
                "The installation secret belongs to a different app. Choose Replace app in App registrations to change apps.", 409);
        if (!expiry.HasValue && (app?.Current != null || app?.Prepared != null))
            throw new ClientSecretException("APP_INSTALLATION_UNAVAILABLE", "The installation secret belongs to the original app. Cancel the prepared change or use app recovery over SSH.", 409);
        if (!current.Credentials.TryGetValue(key, out var saved) && !unreadable && !expiry.HasValue)
            throw new ClientSecretException("CREDENTIAL_NOT_OVERRIDDEN", "The installation secret is already in use. Reload the page.", 409);
        var remove = unreadable || (customer && !expiry.HasValue && !store.InstallationId.HasValue);
        var reason = expiry.HasValue
            ? saved == null ? "Record installation expiry date" : "Correct expiry date"
            : unreadable ? "Remove unreadable STYRIMP - Customer Portal" : remove ? "Remove STYRIMP - Customer Portal" : "Use installation secret";
        var installation = !expiry.HasValue && !remove ? store.EnvironmentValue(key) : null;
        var operation = CreateOperation(current, key, userId, "console", reason, expiry,
            customer && (!expiry.HasValue || saved == null) && !remove ? store.InstallationId : saved?.ClientId);
        if (unreadable) await WriteAuditAsync(operation, "recovery_from_unreadable_store", token);
        var credentials = new Dictionary<string, ClientSecretValue>(current.Credentials, StringComparer.Ordinal);
        if (expiry is { } recorded && saved == null)
        {
            current.InstallationDates[key] = store.RecordDate(key, recorded);
        }
        else if (expiry is { } date)
        {
            if (date <= DateTimeOffset.UtcNow)
                throw new ClientSecretException("CREDENTIAL_EXPIRY_INVALID", "Enter a future expiry date from Entra.", 400);
            credentials[key] = new() { ClientId = saved!.ClientId, Value = saved.Value, ChangedAt = saved.ChangedAt, ExpiresAt = date.ToUniversalTime() };
        }
        else
        {
            try { if (!remove) await ValidateAsync(operation, installation, token); }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_VALIDATION_FAILED")
            {
                throw new ClientSecretException(ex.Code, "Microsoft rejected the installation secret. The saved secret is still in use. Check the app registration or replace the secret.", 400);
            }
            credentials.Remove(key);
        }
        var payload = new ClientSecretPayload
        {
            Revision = operation.Revision, UpdatedAt = operation.RequestedAt, Credentials = credentials,
            InstallationDates = current.InstallationDates, InstallationActivations = current.InstallationActivations
        };
        await ActivateAsync(operation, payload, token, expiry.HasValue ? null : () => payload.ActivateInstallation([key]));
        if (installation != null) store.Accepted(key, installation, operation.ClientId);
        return Metadata();
    }

    public async Task<ClientSecretsMetadata> ClearAppAsync(string key, string reason, CancellationToken token)
    {
        EnsureReplaceable(key);
        await using var lease = await store.AcquireLockAsync(token);
        await ClearAppsAsync(key, reason, token);
        return Metadata();
    }

    public async Task<ClientSecretsMetadata> ClearAsync(string key, string reason, CancellationToken cancellationToken,
        Action? accountingRemoved = null)
    {
        if (key is not ("all" or "apps")) EncryptedClientSecretStore.EnsureSupported(key);
        await using var lease = await store.AcquireLockAsync(cancellationToken);
        if (key is "all" or "apps")
        {
            await ClearAppsAsync(key, reason, cancellationToken);
            if (key == "all") await ClearAppsAsync(ClientSecretKeys.AzureAd, reason, cancellationToken, resetAll: true);
            if (key == "apps") return Metadata();
        }
        else
        {
            var msp = key == ClientSecretKeys.AzureAd;
            await ReconcileAppsAsync(cancellationToken, msp);
            if (store.ReadApps(msp).Apps.GetValueOrDefault(key) is { } entry && (entry.Current != null || entry.Prepared != null))
                throw new ClientSecretException("APP_REPLACEMENT_EXISTS",
                    "This app has a replacement. Use clear-app for this key first to restore the original app.", 409);
        }
        await ClearStoreAsync(key, reason, cancellationToken);
        if (key == "all")
        {
            await ClearStoreAsync(ClientSecretKeys.Customer, reason, cancellationToken, clearAll: true);
            var accounting = store.Accounting;
            if (accounting.UnreadableForRecovery())
            {
                var operation = CreateOperation(new(), "accounting", null, "break-glass", reason, null);
                await WriteAuditAsync(operation, "prepare", cancellationToken);
                accounting.RemoveUnderLock();
                accountingRemoved?.Invoke();
                await WriteAuditAsync(operation, "success", CancellationToken.None);
            }
        }
        return Metadata();
    }

    private async Task ClearStoreAsync(string key, string reason, CancellationToken cancellationToken, bool clearAll = false)
    {
        var customer = key == ClientSecretKeys.Customer;
        var recoveredUnreadableStore = false;
        ClientSecretPayload current;
        try
        {
            await ReconcileAsync(cancellationToken, customer);
            current = store.Read(customer);
        }
        catch (ClientSecretException exception) when (exception.Code == "CREDENTIAL_STORE_UNREADABLE" && (key == "all" || customer))
        {
            // Unreadable staff ciphertext needs the explicit clear-all. The customer file holds only this app.
            current = new ClientSecretPayload();
            recoveredUnreadableStore = true;
        }
        if (clearAll && !recoveredUnreadableStore && current.Revision == Guid.Empty) return;
        var operation = CreateOperation(current, key, null, "break-glass", reason, null,
            current.Credentials.GetValueOrDefault(key)?.ClientId);
        if (recoveredUnreadableStore)
        {
            await WriteAuditAsync(operation, "recovery_from_unreadable_store", cancellationToken);
        }
        var credentials = key == "all" ? new Dictionary<string, ClientSecretValue>(StringComparer.Ordinal)
            : current.Credentials.Where(entry => entry.Key != key)
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var payload = new ClientSecretPayload
        {
            Revision = operation.Revision, UpdatedAt = operation.RequestedAt, Credentials = credentials,
            InstallationDates = current.InstallationDates, InstallationActivations = current.InstallationActivations
        };
        var cleared = (key == "all" ? ClientSecretKeys.Staff : [key]).Where(k => recoveredUnreadableStore || current.Credentials.ContainsKey(k));
        await ActivateAsync(operation, payload, cancellationToken, () => payload.ActivateInstallation(cleared));
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken, bool customer = false)
    {
        PendingClientSecretRotation? pending;
        try { pending = store.ReadPending(customer); }
        catch (ClientSecretException exception) when (customer && exception.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            // Only the journal is damaged when the app itself can be read. Keep the app and discard the journal.
            var current = store.Read(customer);
            // Without a saved app nothing proves that the key is right. Leave the journal for an explicit repair.
            if (current.Revision == Guid.Empty) throw;
            await WriteAuditAsync(CreateOperation(current, ClientSecretKeys.Customer, null, "system",
                "Discard unreadable change journal", null, current.Credentials.GetValueOrDefault(ClientSecretKeys.Customer)?.ClientId),
                "recovery_from_unreadable_store", cancellationToken);
            store.ClearPending(customer);
            return;
        }
        if (pending is null)
        {
            return;
        }
        await ReconcileJournalAsync(pending.Operation, () => store.Read(customer).Revision,
            () => store.ClearPending(customer), cancellationToken);
    }

    private async Task ReconcileJournalAsync(ClientSecretOperation operation, Func<Guid> readRevision, Action clear,
        CancellationToken cancellationToken)
    {
        var prepared = await audit.ExistsAsync(operation.Revision, "prepare", cancellationToken);
        var published = false;
        try
        {
            published = readRevision() == operation.Revision;
        }
        catch (ClientSecretException exception) when (exception.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            // A recovery may have prepared a new snapshot while the old snapshot was unreadable.
        }
        if (prepared && published)
        {
            store.FlushDirectory();
        }
        var phase = prepared && published ? operation.Completion : "interrupted";
        if (!await audit.ExistsAsync(operation.Revision, phase, cancellationToken))
        {
            await WriteAuditAsync(operation, phase, cancellationToken);
        }
        clear();
    }

    private async Task ActivateAsync(ClientSecretOperation operation, ClientSecretPayload payload, CancellationToken cancellationToken,
        Action? stamp = null)
    {
        // Persist the encrypted journal first; an interrupted prepare can then be audited after restart.
        var customer = operation.Key == ClientSecretKeys.Customer;
        store.WritePending(new PendingClientSecretRotation { Operation = operation, Payload = payload }, customer);
        await WriteAuditAsync(operation, "prepare", cancellationToken);
        // Access seen while Microsoft checked the secret still belongs to the previous one.
        stamp?.Invoke();

        try
        {
            store.Publish(payload, customer);
        }
        catch
        {
            var publicationConfirmedAbsent = false;
            try
            {
                publicationConfirmedAbsent = store.Read(customer).Revision == operation.PreviousRevision;
            }
            catch (ClientSecretException)
            {
                // A failed durability check can happen after rename; retain the journal for reconciliation.
            }
            if (!publicationConfirmedAbsent)
            {
                throw new ClientSecretException("CREDENTIAL_WRITE_UNCONFIRMED",
                    "The replacement may have been saved. Check the credential volume and reload the settings before retrying.");
            }
            await WriteAuditAsync(operation, "failure", CancellationToken.None);
            store.ClearPending(customer);
            throw new ClientSecretException("CREDENTIAL_WRITE_FAILED", "The replacement could not be saved. The current secret is unchanged. Check the credential volume and retry.");
        }

        // Cancellation after publication must not skip the success audit. If it fails, reconcile before confirming.
        await WriteAuditAsync(operation, "success", CancellationToken.None);
        store.ClearPending(customer);
    }

    private async Task WriteAuditAsync(ClientSecretOperation operation, string phase, CancellationToken cancellationToken)
    {
        try
        {
            await audit.WriteAsync(operation, phase, cancellationToken);
        }
        catch
        {
            throw new ClientSecretException("CREDENTIAL_AUDIT_UNAVAILABLE",
                "The credential change could not be confirmed in the audit log. Reload this page before retrying, or check the database.");
        }
    }

    private static ClientSecretOperation CreateOperation(ClientSecretPayload current, string key, Guid? userId,
        string source, string? reason, DateTimeOffset? expiresAt, Guid? clientId = null) => new()
    {
        Revision = Guid.NewGuid(), PreviousRevision = current.Revision, Key = key, UserId = userId, ClientId = clientId,
        Source = source, Reason = reason, RequestedAt = DateTimeOffset.UtcNow, ExpiresAt = expiresAt?.ToUniversalTime()
    };

    private async Task<(AppSnapshot Apps, ClientSecretPayload Original, bool Unreadable)> ForEditAsync(
        string key, Guid expected, CancellationToken token, bool allowRemoval = false)
    {
        var msp = key == ClientSecretKeys.AzureAd;
        await ReconcileAppsAsync(token, msp);
        var apps = store.ReadApps(msp);
        var customer = key == ClientSecretKeys.Customer;
        var unreadable = false;
        ClientSecretPayload original = new();
        if (apps.Apps.GetValueOrDefault(key)?.Current == null)
        {
            try
            {
                await ReconcileAsync(token, customer);
                original = store.Read(customer);
            }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_STORE_UNREADABLE" && customer && allowRemoval)
            {
                // Only the customer file can be discarded individually.
                unreadable = true;
            }
        }
        if (store.EditRevision(original, customer, unreadable, apps.Revision) != expected)
            throw new ClientSecretException("CREDENTIAL_REVISION_CONFLICT", "The app settings changed. Reload this page and try again.", 409);
        return (apps, original, unreadable);
    }
}

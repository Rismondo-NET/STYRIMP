namespace Platform.Core.Services;

public sealed class ClientSecretRotationService(
    EncryptedClientSecretStore store,
    IClientSecretValidator validator,
    IClientSecretRotationAudit audit)
{
    public async Task<ClientSecretsMetadata> GetMetadataAsync(CancellationToken cancellationToken)
    {
        if (!store.Enabled)
        {
            return store.Metadata(store.Read(), DateTimeOffset.UtcNow);
        }
        await using var lease = await store.AcquireLockAsync(cancellationToken);
        await ReconcileAsync(cancellationToken);
        return store.Metadata(store.Read(), DateTimeOffset.UtcNow);
    }

    public async Task<ClientSecretsMetadata> ReplaceAsync(string key, string value, DateTimeOffset expiresAt,
        Guid expectedRevision, Guid? userId, string source, string? reason, CancellationToken cancellationToken)
    {
        EncryptedClientSecretStore.EnsureSupported(key);
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192)
        {
            throw new ClientSecretException("CREDENTIAL_VALUE_INVALID", "Enter a client secret of at most 8,192 characters.", 400);
        }
        if (expiresAt <= DateTimeOffset.UtcNow)
        {
            throw new ClientSecretException("CREDENTIAL_EXPIRY_INVALID", "Enter the future expiry date shown in Entra for this replacement.", 400);
        }

        await using var lease = await store.AcquireLockAsync(cancellationToken);
        await ReconcileAsync(cancellationToken);
        var current = store.Read();
        EnsureRevision(current, expectedRevision);
        var operation = CreateOperation(current, key, userId, source, reason, expiresAt);
        await ValidateAsync(operation, value, cancellationToken);

        var credentials = new Dictionary<string, ClientSecretValue>(current.Credentials, StringComparer.Ordinal)
        {
            [key] = new()
            {
                Value = value, ExpiresAt = expiresAt.ToUniversalTime(), ChangedAt = operation.RequestedAt
            }
        };
        var payload = new ClientSecretPayload
        {
            Revision = operation.Revision, UpdatedAt = operation.RequestedAt, Credentials = credentials
        };
        await ActivateAsync(operation, payload, cancellationToken);
        return store.Metadata(payload, DateTimeOffset.UtcNow);
    }

    private async Task ValidateAsync(ClientSecretOperation operation, string? value, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 8192)
                throw new ClientSecretException("CREDENTIAL_NOT_CONFIGURED", "The installation secret is unavailable. Keep the saved secret or replace it.", 400);
            await validator.ValidateAsync(operation.Key, value, cancellationToken);
        }
        catch
        {
            await WriteAuditAsync(operation, "validation_failed", CancellationToken.None);
            throw;
        }
    }

    // Only console overrides can be changed here. The recovery command has separate clear-all semantics.
    public async Task<ClientSecretsMetadata> ChangeOverrideAsync(string key, Guid revision, Guid userId,
        DateTimeOffset? expiry, CancellationToken token)
    {
        EncryptedClientSecretStore.EnsureSupported(key);
        await using var lease = await store.AcquireLockAsync(token);
        await ReconcileAsync(token);
        var current = store.Read();
        EnsureRevision(current, revision);
        if (!current.Credentials.TryGetValue(key, out var saved))
            throw new ClientSecretException("CREDENTIAL_NOT_OVERRIDDEN", "The installation secret is already in use. Reload the page.", 409);
        var operation = CreateOperation(current, key, userId, "console",
            expiry.HasValue ? "Correct expiry date" : "Use installation secret", expiry);
        var credentials = new Dictionary<string, ClientSecretValue>(current.Credentials, StringComparer.Ordinal);
        if (expiry is { } date)
        {
            if (date <= DateTimeOffset.UtcNow)
                throw new ClientSecretException("CREDENTIAL_EXPIRY_INVALID", "Enter a future expiry date from Entra.", 400);
            credentials[key] = new() { Value = saved.Value, ChangedAt = saved.ChangedAt, ExpiresAt = date.ToUniversalTime() };
        }
        else
        {
            try { await ValidateAsync(operation, store.EnvironmentValue(key), token); }
            catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_VALIDATION_FAILED")
            {
                throw new ClientSecretException(ex.Code, "Microsoft rejected the installation secret. The saved secret is still in use. Check the app registration or replace the secret.", 400);
            }
            credentials.Remove(key);
        }
        var payload = new ClientSecretPayload
        {
            Revision = operation.Revision, UpdatedAt = operation.RequestedAt, Credentials = credentials
        };
        await ActivateAsync(operation, payload, token);
        return store.Metadata(payload, DateTimeOffset.UtcNow);
    }

    public async Task<ClientSecretsMetadata> ClearAsync(string key, string reason, CancellationToken cancellationToken)
    {
        if (key != "all")
        {
            EncryptedClientSecretStore.EnsureSupported(key);
        }
        await using var lease = await store.AcquireLockAsync(cancellationToken);
        var recoveredUnreadableStore = false;
        ClientSecretPayload current;
        try
        {
            await ReconcileAsync(cancellationToken);
            current = store.Read();
        }
        catch (ClientSecretException exception) when (exception.Code == "CREDENTIAL_STORE_UNREADABLE" && key == "all")
        {
            // Only the explicit SSH recovery clear-all may discard unreadable ciphertext.
            current = new ClientSecretPayload();
            recoveredUnreadableStore = true;
        }
        var operation = CreateOperation(current, key, null, "break-glass", reason, null);
        if (recoveredUnreadableStore)
        {
            await WriteAuditAsync(operation, "recovery_from_unreadable_store", cancellationToken);
        }
        var credentials = key == "all" ? new Dictionary<string, ClientSecretValue>(StringComparer.Ordinal)
            : current.Credentials.Where(entry => entry.Key != key)
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var payload = new ClientSecretPayload
        {
            Revision = operation.Revision, UpdatedAt = operation.RequestedAt, Credentials = credentials
        };
        await ActivateAsync(operation, payload, cancellationToken);
        return store.Metadata(payload, DateTimeOffset.UtcNow);
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var pending = store.ReadPending();
        if (pending is null)
        {
            return;
        }
        var operation = pending.Operation;
        if (operation.Revision == Guid.Empty || pending.Payload.Revision != operation.Revision)
        {
            throw new ClientSecretException("CREDENTIAL_STORE_UNREADABLE", "The client secret recovery journal could not be read. Use the recovery script to clear all overrides.");
        }

        var prepared = await audit.ExistsAsync(operation.Revision, "prepare", cancellationToken);
        var published = false;
        try
        {
            published = store.Read().Revision == operation.Revision;
        }
        catch (ClientSecretException exception) when (exception.Code == "CREDENTIAL_STORE_UNREADABLE")
        {
            // A recovery may have prepared a new snapshot while the old snapshot was unreadable.
        }
        if (prepared && published)
        {
            store.FlushDirectory();
        }
        var phase = prepared && published ? "success" : "interrupted";
        if (!await audit.ExistsAsync(operation.Revision, phase, cancellationToken))
        {
            await WriteAuditAsync(operation, phase, cancellationToken);
        }
        store.ClearPending();
    }

    private async Task ActivateAsync(ClientSecretOperation operation, ClientSecretPayload payload, CancellationToken cancellationToken)
    {
        // Persist the encrypted journal first; an interrupted prepare can then be audited after restart.
        store.WritePending(new PendingClientSecretRotation { Operation = operation, Payload = payload });
        try
        {
            await WriteAuditAsync(operation, "prepare", cancellationToken);
        }
        catch
        {
            // Retain the journal for reconciliation. No active secret has changed.
            throw;
        }

        try
        {
            store.Publish(payload);
        }
        catch
        {
            var publicationConfirmedAbsent = false;
            try
            {
                publicationConfirmedAbsent = store.Read().Revision == operation.PreviousRevision;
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
            store.ClearPending();
            throw new ClientSecretException("CREDENTIAL_WRITE_FAILED", "The replacement could not be saved. The current secret is unchanged. Check the credential volume and retry.");
        }

        // Cancellation after publication must not skip the success audit. If it fails, reconcile before confirming.
        await WriteAuditAsync(operation, "success", CancellationToken.None);
        store.ClearPending();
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
        string source, string? reason, DateTimeOffset? expiresAt) => new()
    {
        Revision = Guid.NewGuid(), PreviousRevision = current.Revision, Key = key, UserId = userId,
        Source = source, Reason = reason, RequestedAt = DateTimeOffset.UtcNow, ExpiresAt = expiresAt?.ToUniversalTime()
    };

    private static void EnsureRevision(ClientSecretPayload current, Guid expected)
    {
        if (current.Revision != expected)
        {
            throw new ClientSecretException("CREDENTIAL_REVISION_CONFLICT",
                "Another administrator changed a client secret. Reload this page before replacing it.", 409);
        }
    }
}

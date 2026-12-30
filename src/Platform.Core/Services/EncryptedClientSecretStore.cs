using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Platform.Core.Services;

/// <summary>The API and recovery CLI are the only writers. Readers reload the atomic encrypted snapshot.</summary>
public sealed partial class EncryptedClientSecretStore : IRuntimeClientSecrets
{
    internal AccountingTokenStore Accounting => new(this, _configuration);
    public const string FileName = "client-secrets.json";
    public const string CustomerFile = "customer-app.json";
    private static string Journal(bool customer) => customer ? "customer-app.pending.json" : "client-secrets.pending.json";
    private static readonly byte[] CustomerData = Encoding.UTF8.GetBytes("styrimp-customer-app:v1");
    private const int MaximumFileBytes = 1024 * 1024;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("skye-client-secrets:v1");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly byte[]? _key;
    private readonly byte[]? _bindingKey;
    private readonly string? _root;
    private readonly IConfiguration _configuration;
    private readonly SemaphoreSlim _processLock = new(1, 1);

    public EncryptedClientSecretStore(IConfiguration configuration)
    {
        _configuration = configuration;
        var root = configuration["CLIENT_SECRETS_ROOT"];
        var key = configuration["CLIENT_SECRETS_ENCRYPTION_KEY"];
        if (string.IsNullOrWhiteSpace(root) && string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(key) || !Path.IsPathFullyQualified(root))
            {
                throw new FormatException();
            }
            _key = SecretEnvelope.DecodeKey(key);
            _bindingKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32,
                info: Encoding.UTF8.GetBytes("styrimp:client-secret-bindings:v1"));
            _root = Path.GetFullPath(root);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or NotSupportedException)
        {
            throw new ClientSecretException("CREDENTIAL_CONFIGURATION_INVALID", "Client secret storage is not configured correctly. Check the storage path and encryption key.");
        }
    }

    public bool Enabled => _root is not null;
    public string? RootPath => _root;

    public CurrentClientSecret GetCurrent(string key)
    {
        EnsureSupported(key);
        var apps = key == ClientSecretKeys.AzureAd ? null : ReadApps();
        var app = apps?.Apps.GetValueOrDefault(key);
        var original = app?.Current == null ? Read(key == ClientSecretKeys.Customer) : new();
        var pair = Resolve(key, original, app) ?? throw new ClientSecretException("CREDENTIAL_NOT_CONFIGURED",
            "The application client secret is not configured. Ask a partner administrator to replace it.");
        if (key == ClientSecretKeys.Customer && apps?.Apps.GetValueOrDefault(ClientSecretKeys.PartnerCenter) is { } partner &&
            new[] { partner.Current, partner.Prepared, partner.Previous }.Any(p => p?.ClientId.ToString() == pair.ClientId))
            throw Unreadable();
        return pair;
    }

    public bool ValidCustomerId(Guid? id) => id.HasValue && id != Guid.Empty &&
        (!Guid.TryParse(_configuration["AzureAd:ClientId"] ?? _configuration["AZURE_AD_CLIENT_ID"], out var staff) || staff != id) &&
        (!Guid.TryParse(_configuration["PartnerCenter:ClientId"] ?? _configuration["PARTNER_CENTER_CLIENT_ID"], out var partner) || partner != id);

    // Select a complete configuration source before inspecting either value.
    private (Guid? Id, string? Secret) InstallationApp()
    {
        var client = _configuration["CustomerPortal:ClientId"];
        var secret = _configuration["CustomerPortal:ClientSecret"];
        if (client is null && secret is null)
        {
            client = _configuration["CUSTOMER_PORTAL_CLIENT_ID"];
            secret = _configuration[ClientSecretKeys.Customer];
        }
        return Guid.TryParseExact(client?.Trim(), "D", out var id) && ValidCustomerId(id) && !string.IsNullOrWhiteSpace(secret)
            ? (id, secret.Trim()) : (null, null);
    }

    internal Guid? InstallationId => InstallationApp().Id;

    public Guid? ReadCustomerId()
    {
        try { return Guid.Parse(GetCurrent(ClientSecretKeys.Customer).ClientId!); }
        catch (ClientSecretException ex) when (ex.Code == "CREDENTIAL_NOT_CONFIGURED") { return null; }
    }

    public Guid? CustomerId()
    {
        try { return ReadCustomerId(); }
        catch (ClientSecretException) { return null; }
    }

    public ClientSecretPayload Read(bool customer = false)
    {
        if (!Enabled)
        {
            return new ClientSecretPayload();
        }
        var payload = ReadEncrypted<ClientSecretPayload>(customer ? CustomerFile : FileName, customer);
        if (payload is null)
        {
            return new ClientSecretPayload();
        }
        if (payload.Credentials is null || payload.Credentials.Any(entry =>
            entry.Value is null || (customer
                ? entry.Key != ClientSecretKeys.Customer || !ValidCustomerId(entry.Value.ClientId)
                : !ClientSecretKeys.Staff.Contains(entry.Key)) ||
            string.IsNullOrWhiteSpace(entry.Value.Value) || entry.Value.Value.Length > 8192 ||
            entry.Value.ExpiresAt == default || entry.Value.ExpiresAt.Offset != TimeSpan.Zero ||
            entry.Value.ChangedAt == default || entry.Value.ChangedAt.Offset != TimeSpan.Zero) ||
            payload.Revision == Guid.Empty || payload.UpdatedAt == default || payload.UpdatedAt.Offset != TimeSpan.Zero)
        {
            throw Unreadable();
        }
        return payload;
    }

    // Accessed under the writer lease. Checks are evidence for this process only.
    private readonly Dictionary<string, DateTimeOffset> _attempts = new();
    private readonly Dictionary<string, (byte[] Binding, DateTimeOffset At)> _accepted = new();

    internal void BeginCheck(string key)
    {
        var now = DateTimeOffset.UtcNow;
        if (_attempts.TryGetValue(key, out var last) && now < last.AddMinutes(1))
            throw new ClientSecretException("CREDENTIAL_CHECK_LIMIT", "Wait one minute before checking this app again.", 429)
                { RetryAfter = "60" };
        _attempts[key] = now;
        _accepted.Remove(key);
    }

    private byte[] Binding(string purpose, string key, string value, Guid? id) =>
        HMACSHA256.HashData(_bindingKey!, Encoding.UTF8.GetBytes($"styrimp:{purpose}:v1\0{key}\0{id}\0{value}"));

    internal void Accepted(string key, string value, Guid? id) =>
        _accepted[key] = (Binding("accepted", key, value, id), DateTimeOffset.UtcNow);

    internal InstallationExpiry RecordDate(string key, DateTimeOffset expiry)
    {
        var value = EnvironmentValue(key);
        if (string.IsNullOrWhiteSpace(value))
            throw new ClientSecretException("CREDENTIAL_NOT_CONFIGURED", "Configure the app before recording an expiry date.", 400);
        return new()
        {
            Binding = Binding("installation-expiry", key, value, key == ClientSecretKeys.Customer ? InstallationId : null),
            ExpiresAt = expiry.ToUniversalTime()
        };
    }

    private DateTimeOffset? InstallationDate(ClientSecretPayload payload, string key, string value)
    {
        if (payload.InstallationDates.TryGetValue(key, out var saved))
        {
            if (saved.Binding.Length != 32 || saved.ExpiresAt == default || saved.ExpiresAt.Offset != TimeSpan.Zero)
                return null;
            if (CryptographicOperations.FixedTimeEquals(saved.Binding,
                    Binding("installation-expiry", key, value, key == ClientSecretKeys.Customer ? InstallationId : null)))
                return saved.ExpiresAt;
        }
        if (!DateOnly.TryParseExact(_configuration[key + "_EXPIRY"], "dd.MM.yyyy",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)
            || day.Year < 2) return null;
        var end = day.ToDateTime(new TimeOnly(23, 59, 59, 999));
        return TimeZoneInfo.ConvertTimeToUtc(end, TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna"));
    }

    // The journal and audit keep their random file revision. Only the opaque edit token
    // also covers the installation values that could become active on this write.
    public Guid EditRevision(ClientSecretPayload payload, bool customer, bool unreadable = false, Guid appsRevision = default)
    {
        if (!Enabled) return payload.Revision;
        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _bindingKey!);
        mac.AppendData("styrimp:edit-revision:v1"u8);
        mac.AppendData(payload.Revision.ToByteArray());
        if (appsRevision != Guid.Empty) mac.AppendData(appsRevision.ToByteArray());
        mac.AppendData([unreadable ? (byte)1 : (byte)0]);
        foreach (var key in customer ? new[] { ClientSecretKeys.Customer } : ClientSecretKeys.Staff)
        {
            var id = key switch
            {
                ClientSecretKeys.Customer => InstallationId?.ToString(),
                ClientSecretKeys.AzureAd => _configuration["AzureAd:ClientId"] ?? _configuration["AZURE_AD_CLIENT_ID"],
                _ => _configuration["PartnerCenter:ClientId"] ?? _configuration["PARTNER_CENTER_CLIENT_ID"]
            };
            mac.AppendData(Binding("edit-id", key, id ?? "", null));
            mac.AppendData(Binding("edit-secret", key, EnvironmentValue(key) ?? "", null));
        }
        return new Guid(mac.GetHashAndReset().AsSpan(0, 16));
    }

    public ClientSecretsMetadata Metadata(ClientSecretPayload payload, DateTimeOffset now, bool customer = false, bool unreadable = false)
    {
        var revision = EditRevision(payload, customer, unreadable);
        return new ClientSecretsMetadata(revision, Enabled, (customer ? new[] { ClientSecretKeys.Customer } : ClientSecretKeys.Staff).Select(key =>
        {
            payload.Credentials.TryGetValue(key, out var replacement);
            var installation = EnvironmentValue(key);
            var installed = !string.IsNullOrWhiteSpace(installation);
            var expiry = replacement?.ExpiresAt ?? (installed && !unreadable ? InstallationDate(payload, key, installation!) : null);
            var active = replacement?.Value ?? installation;
            var id = customer ? replacement?.ClientId ?? InstallationId : null;
            DateTimeOffset? checkedAt = !unreadable && active != null && _accepted.TryGetValue(key, out var check) &&
                CryptographicOperations.FixedTimeEquals(check.Binding, Binding("accepted", key, active, id)) ? check.At : null;
            return new ClientSecretMetadata(key,
                !unreadable && (replacement is not null || installed),
                replacement is null ? "environment" : "override",
                expiry, replacement?.ChangedAt ?? (installed ? payload.ActivationTime(key) : null),
                expiry is not null && expiry <= now.AddDays(30),
                expiry is not null && expiry <= now,
                customer ? unreadable ? null : id : OriginalId(key),
                revision, installed, unreadable, checkedAt);
        }).ToArray());
    }

    public async Task<IAsyncDisposable> AcquireLockAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            throw new ClientSecretException("CREDENTIAL_ROTATION_DISABLED", "Client secret rotation is not configured. Configure encrypted storage before replacing a secret.");
        }
        await _processLock.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_root!);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_root!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.SetGroup);
            }
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var stream = new FileStream(Path.Combine(_root!, "client-secrets.lock"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    try
                    {
                        if (!OperatingSystem.IsWindows())
                        {
                            File.SetUnixFileMode(stream.Name, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        }
                        return new LockLease(stream, _processLock);
                    }
                    catch
                    {
                        stream.Dispose();
                        throw;
                    }
                }
                catch (IOException)
                {
                    if (started.Elapsed >= TimeSpan.FromSeconds(30))
                    {
                        throw new ClientSecretException("CREDENTIAL_STORE_BUSY", "Client secret storage is busy or unavailable. Wait a moment and retry.");
                    }
                    await Task.Delay(100, cancellationToken);
                }
            }
        }
        catch
        {
            _processLock.Release();
            throw;
        }
    }

    public PendingClientSecretRotation? ReadPending(bool customer = false)
    {
        var pending = ReadEncrypted<PendingClientSecretRotation>(Journal(customer), customer);
        if (pending != null && (pending.Operation is null || pending.Payload is null ||
            pending.Operation.Revision == Guid.Empty || pending.Payload.Revision != pending.Operation.Revision ||
            (pending.Operation.Key == ClientSecretKeys.Customer) != customer))
            throw Unreadable();
        return pending;
    }
    public void WritePending(PendingClientSecretRotation pending, bool customer = false) => WriteEncrypted(Journal(customer), pending, customer);
    public void Publish(ClientSecretPayload payload, bool customer = false) => WriteEncrypted(customer ? CustomerFile : FileName, payload, customer);
    public void ClearPending(bool customer = false)
    {
        File.Delete(Path.Combine(_root!, Journal(customer)));
        FlushDirectory();
    }

    public void FlushDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        // Flush the directory entry as well as the encrypted file before writing a success audit.
        var descriptor = OpenDirectory(_root!, 0); // O_RDONLY; the path was already verified as the storage directory.
        if (descriptor < 0)
        {
            throw new ClientSecretException("CREDENTIAL_WRITE_UNCONFIRMED", "The credential directory could not be persisted. Check the volume and reload before retrying.");
        }
        try
        {
            if (SyncDirectory(descriptor) != 0)
            {
                throw new ClientSecretException("CREDENTIAL_WRITE_UNCONFIRMED", "The credential directory could not be persisted. Check the volume and reload before retrying.");
            }
        }
        finally
        {
            CloseDirectory(descriptor);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int SyncDirectory(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseDirectory(int descriptor);

    internal string? EnvironmentValue(string key) => key switch
    {
        ClientSecretKeys.Customer => InstallationApp().Secret,
        ClientSecretKeys.AzureAd => _configuration["AzureAd:ClientSecret"] ?? _configuration[key],
        _ => _configuration["PartnerCenter:ClientSecret"] ?? _configuration[key]
    };

    public static void EnsureSupported(string key)
    {
        if (!ClientSecretKeys.IsSupported(key))
        {
            throw new ClientSecretException("CREDENTIAL_KEY_INVALID", "Choose a supported application secret.", 400);
        }
    }

    private T? ReadEncrypted<T>(string name, bool customer) where T : class
    {
        if (!Enabled)
        {
            return null;
        }
        var path = Path.Combine(_root!, name);
        try
        {
            // File.Exists also returns false on access errors. Only an explicit missing file bootstraps.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > MaximumFileBytes)
            {
                throw Unreadable();
            }
            var envelope = JsonSerializer.Deserialize<SecretEnvelope>(stream, JsonOptions) ?? throw Unreadable();
            return envelope.Decrypt<T>(_key!, Purpose(name, customer));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException or
            IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw Unreadable();
        }
    }

    private void WriteEncrypted<T>(string name, T value, bool customer)
    {
        var envelope = SecretEnvelope.Encrypt(_key!, Purpose(name, customer), value);
        var tempPath = Path.Combine(_root!, $"{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                // Container processes use the dedicated volume; plaintext is never written to disk.
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                        UnixFileMode.GroupRead);
                }
                JsonSerializer.Serialize(stream, envelope, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, Path.Combine(_root!, name), overwrite: true);
            FlushDirectory();
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    private static ClientSecretException Unreadable() => new("CREDENTIAL_STORE_UNREADABLE",
        "Encrypted client secret storage could not be read. Use the recovery script or restore the volume with its original encryption key.");

    private sealed class LockLease(FileStream stream, SemaphoreSlim processLock) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            stream.Dispose();
            processLock.Release();
            return ValueTask.CompletedTask;
        }
    }
}

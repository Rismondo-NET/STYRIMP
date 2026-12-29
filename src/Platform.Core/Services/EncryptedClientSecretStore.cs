using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Platform.Core.Services;

/// <summary>The API and recovery CLI are the only writers. Readers reload the atomic encrypted snapshot.</summary>
public sealed class EncryptedClientSecretStore : IRuntimeClientSecrets
{
    public const string FileName = "client-secrets.json";
    private const int MaximumFileBytes = 1024 * 1024;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("skye-client-secrets:v1");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly byte[]? _key;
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
        var payload = Read();
        var value = payload.Credentials.TryGetValue(key, out var replacement)
            ? replacement.Value : EnvironmentValue(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ClientSecretException("CREDENTIAL_NOT_CONFIGURED", "The application client secret is not configured. Ask a partner administrator to replace it.");
        }
        return new CurrentClientSecret(value, payload.Revision);
    }

    public ClientSecretPayload Read()
    {
        if (!Enabled)
        {
            return new ClientSecretPayload();
        }
        var payload = ReadEncrypted<ClientSecretPayload>(FileName);
        if (payload is null)
        {
            return new ClientSecretPayload();
        }
        if (payload.Credentials is null || payload.Credentials.Any(entry =>
            !ClientSecretKeys.IsSupported(entry.Key) || entry.Value is null ||
            string.IsNullOrWhiteSpace(entry.Value.Value) || entry.Value.Value.Length > 8192 ||
            entry.Value.ExpiresAt == default || entry.Value.ExpiresAt.Offset != TimeSpan.Zero ||
            entry.Value.ChangedAt == default || entry.Value.ChangedAt.Offset != TimeSpan.Zero) ||
            payload.Revision == Guid.Empty || payload.UpdatedAt == default || payload.UpdatedAt.Offset != TimeSpan.Zero)
        {
            throw Unreadable();
        }
        return payload;
    }

    public ClientSecretsMetadata Metadata(ClientSecretPayload payload, DateTimeOffset now)
    {
        return new ClientSecretsMetadata(payload.Revision, Enabled, ClientSecretKeys.All.Select(key =>
        {
            payload.Credentials.TryGetValue(key, out var replacement);
            var expiry = replacement?.ExpiresAt;
            return new ClientSecretMetadata(key,
                replacement is not null || !string.IsNullOrWhiteSpace(EnvironmentValue(key)),
                replacement is null ? "environment" : "override",
                expiry, replacement?.ChangedAt,
                expiry is not null && expiry <= now.AddDays(30),
                expiry is not null && expiry <= now);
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

    public PendingClientSecretRotation? ReadPending() => ReadEncrypted<PendingClientSecretRotation>("client-secrets.pending.json");
    public void WritePending(PendingClientSecretRotation pending) => WriteEncrypted("client-secrets.pending.json", pending);
    public void Publish(ClientSecretPayload payload) => WriteEncrypted(FileName, payload);
    public void ClearPending()
    {
        File.Delete(Path.Combine(_root!, "client-secrets.pending.json"));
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

    internal string? EnvironmentValue(string key) => key == ClientSecretKeys.AzureAd
        ? _configuration["AzureAd:ClientSecret"] ?? _configuration[key]
        : _configuration["PartnerCenter:ClientSecret"] ?? _configuration[key];

    public static void EnsureSupported(string key)
    {
        if (!ClientSecretKeys.IsSupported(key))
        {
            throw new ClientSecretException("CREDENTIAL_KEY_INVALID", "Choose the sign-in secret or Partner Center secret.", 400);
        }
    }

    private T? ReadEncrypted<T>(string name) where T : class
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
            return envelope.Decrypt<T>(_key!, AssociatedData);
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

    private void WriteEncrypted<T>(string name, T value)
    {
        var envelope = SecretEnvelope.Encrypt(_key!, AssociatedData, value);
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

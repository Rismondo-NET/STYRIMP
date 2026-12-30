using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Platform.Core.Services;

public sealed class AccountingTokenStore(EncryptedClientSecretStore volume, IConfiguration configuration)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] Purpose = "styrimp-accounting-token:v1"u8.ToArray();
    private sealed record Payload(string Address, int Revision, string Value);
    private string PathName => Path.Combine(volume.RootPath!, "accounting-token.json");
    private byte[] Key => SecretEnvelope.DecodeKey(configuration["CLIENT_SECRETS_ENCRYPTION_KEY"]!);

    public static bool Valid(string? value) => value is { Length: > 0 and <= 4096 } &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9._~+/-]+=*\z");

    private Payload? Open(bool recovery = false)
    {
        if (!volume.Enabled) return null;
        try
        {
            using var stream = File.OpenRead(PathName);
            if (stream.Length > 65536) throw new FormatException();
            var value = JsonSerializer.Deserialize<SecretEnvelope>(stream, Json)?.Decrypt<Payload>(Key, Purpose);
            return value is { Address.Length: > 0, Revision: > 0 } && Valid(value.Value) ? value : throw new FormatException();
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception error) when (!recovery || error is FormatException or JsonException
            or System.Security.Cryptography.CryptographicException or ArgumentNullException)
        {
            throw new ClientSecretException("ACCOUNTING_TOKEN_UNREADABLE", "The accounting token cannot be read. Restore the original key or replace the token.");
        }
    }

    public void CheckArchive() => Open();

    // Caller holds the volume lock. A storage I/O failure must never authorize removal.
    internal bool UnreadableForRecovery()
    {
        try { Open(recovery: true); return false; }
        catch (ClientSecretException) { return true; }
    }

    internal void RemoveUnderLock()
    {
        File.Delete(PathName);
        volume.FlushDirectory();
    }

    // A replacement is published only after the database accepted its audit. If the commit then
    // failed, a later edit must not advance the database to the uncommitted file's revision.
    public void GuardRevision(int revision)
    {
        Payload? value;
        try { value = Open(); }
        catch (ClientSecretException) { return; }
        if (value?.Revision > revision)
            throw new ClientSecretException("ACCOUNTING_REVISION", "The token and settings do not match. Replace or remove the token first.", 409);
    }

    public string State(string? address, int revision, out string? token)
    {
        token = null;
        if (!volume.Enabled) return "unavailable";
        try
        {
            var value = Open();
            if (value == null) return "missing";
            if (value.Address != address || value.Revision > revision) return "unreadable";
            token = value.Value;
            return "saved";
        }
        catch (ClientSecretException) { return "unreadable"; }
    }

    public async Task ReplaceAsync(string? address, int revision, string? value, CancellationToken cancellation)
    {
        await using var lease = await volume.AcquireLockAsync(cancellation);
        if (value == null)
        {
            RemoveUnderLock();
            return;
        }
        if (string.IsNullOrEmpty(address) || !Valid(value)) throw new ArgumentException("Check the accounting settings.");
        var temp = $"{PathName}.{Guid.NewGuid():N}.tmp";
        try
        {
            var envelope = SecretEnvelope.Encrypt(Key, Purpose, new Payload(address, revision, value));
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                JsonSerializer.Serialize(stream, envelope, Json);
                stream.Flush(true);
            }
            File.Move(temp, PathName, overwrite: true);
            volume.FlushDirectory();
        }
        finally { File.Delete(temp); }
    }
}

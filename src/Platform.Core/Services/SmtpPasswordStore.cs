using System.Security.Cryptography;
using System.Text.Json;
using Platform.Core.Entities;

namespace Platform.Core.Services;

// SMTP is independent of the client-secret file, journal and sign-in readers. Its envelope
// commits with the database settings and audit, and is valid only for this server identity.
public sealed class SmtpPasswordStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly byte[]? key;
    public bool Available => key != null;

    public SmtpPasswordStore(string? encodedKey)
    {
        if (string.IsNullOrWhiteSpace(encodedKey)) return;
        try { key = SecretEnvelope.DecodeKey(encodedKey); }
        catch (FormatException) { key = null; }
    }

    private static byte[] Purpose(NotificationSettings settings) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        purpose = "skye-notification-settings:smtp-password:v1",
        settings.Id, settings.Host, settings.Port, settings.Security, settings.Username
    });

    public string Encrypt(NotificationSettings settings, string password)
    {
        if (key == null) throw new InvalidOperationException("The encryption key is unavailable.");
        return JsonSerializer.Serialize(SecretEnvelope.Encrypt(key, Purpose(settings), password), JsonOptions);
    }

    public string? Read(NotificationSettings settings)
    {
        if (key == null || settings.PasswordEncrypted == null) return null;
        try
        {
            var envelope = JsonSerializer.Deserialize<SecretEnvelope>(settings.PasswordEncrypted, JsonOptions);
            return envelope?.Decrypt<string>(key, Purpose(settings));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}

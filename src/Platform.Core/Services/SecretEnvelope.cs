using System.Security.Cryptography;
using System.Text.Json;

namespace Platform.Core.Services;

// Shared version-1 envelope. The application credential file and its web reader retain their original format.
internal sealed class SecretEnvelope
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public int Version { get; init; }
    public string Nonce { get; init; } = string.Empty;
    public string Ciphertext { get; init; } = string.Empty;
    public string Tag { get; init; } = string.Empty;

    public static byte[] DecodeKey(string encoded)
    {
        var key = Convert.FromBase64String(encoded);
        if (key.Length != 32) throw new FormatException();
        return key;
    }

    public T Decrypt<T>(byte[] key, byte[] associatedData) where T : class
    {
        if (Version != 1)
        {
            throw new FormatException();
        }
        var nonce = Convert.FromBase64String(Nonce);
        var tag = Convert.FromBase64String(Tag);
        var ciphertext = Convert.FromBase64String(Ciphertext);
        if (nonce.Length != 12 || tag.Length != 16)
        {
            throw new FormatException();
        }
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return JsonSerializer.Deserialize<T>(plaintext, JsonOptions) ?? throw new FormatException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static SecretEnvelope Encrypt<T>(byte[] key, byte[] associatedData, T value)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        return new SecretEnvelope
        {
            Version = 1, Nonce = Convert.ToBase64String(nonce),
            Ciphertext = Convert.ToBase64String(ciphertext), Tag = Convert.ToBase64String(tag)
        };
    }
}

using System.Text.Json;
using Platform.Core.Entities;

namespace Platform.Core.Services;

public sealed class FlytimpCredentialStore(string? encodedKey)
{
    private byte[] Key() => SecretEnvelope.DecodeKey(encodedKey ?? "");
    private static byte[] Purpose(FlytimpLink link) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        purpose = "styrimp:flytimp:read:v1", link.CustomerId, link.BaseUrl, link.FlytimpCustomerId
    });

    public string Encrypt(FlytimpLink link, string credential) =>
        JsonSerializer.Serialize(SecretEnvelope.Encrypt(Key(), Purpose(link), credential));

    public string Read(FlytimpLink link) =>
        (JsonSerializer.Deserialize<SecretEnvelope>(link.CredentialEncrypted) ?? throw new FormatException())
            .Decrypt<string>(Key(), Purpose(link));
}

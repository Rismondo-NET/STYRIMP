using System.Text.Json;
using System.Text.Json.Serialization;

namespace Platform.Core.Services;

public static class ClientSecretKeys
{
    public const string AzureAd = "AZURE_AD_CLIENT_SECRET";
    public const string PartnerCenter = "PARTNER_CENTER_CLIENT_SECRET";
    public const string Customer = "CUSTOMER_PORTAL_CLIENT_SECRET";
    public static readonly string[] Staff = [AzureAd, PartnerCenter];
    public static bool IsSupported(string key) => key == Customer || Staff.Contains(key, StringComparer.Ordinal);
}

public sealed class ClientSecretException(string code, string message, int statusCode = 503) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
    public string? RetryAfter { get; init; }
}

public sealed class ClientSecretValue
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ClientId { get; init; }
    public string Value { get; init; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset ChangedAt { get; set; }
    public override string ToString() => "[redacted client secret]";
}

public sealed class InstallationExpiry
{
    public byte[] Binding { get; init; } = [];
    public DateTimeOffset ExpiresAt { get; init; }
}

// Optional reminders must never make a working credential unreadable.
internal sealed class InstallationDatesConverter : JsonConverter<Dictionary<string, InstallationExpiry>>
{
    public override bool HandleNull => true;

    public override Dictionary<string, InstallationExpiry> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var dates = new Dictionary<string, InstallationExpiry>(StringComparer.Ordinal);
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return dates;
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            if (!ClientSecretKeys.IsSupported(entry.Name)) continue;
            var value = entry.Value;
            dates[entry.Name] = value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("binding", out var binding) && binding.ValueKind == JsonValueKind.String &&
                binding.TryGetBytesFromBase64(out var bytes) && bytes.Length == 32 &&
                value.TryGetProperty("expiresAt", out var expiry) && expiry.ValueKind == JsonValueKind.String &&
                expiry.TryGetDateTimeOffset(out var at) && at != default && at.Offset == TimeSpan.Zero
                ? new InstallationExpiry { Binding = bytes, ExpiresAt = at }
                : new InstallationExpiry();
        }
        return dates;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, InstallationExpiry> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

public sealed class ClientSecretPayload
{
    public Guid Revision { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    // Separate from credentials so older readers never treat a reminder as an override.
    [JsonConverter(typeof(InstallationDatesConverter))]
    public Dictionary<string, InstallationExpiry> InstallationDates { get; init; } = new(StringComparer.Ordinal);
    // Read optional activation times independently so malformed entries cannot block sign-in.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement InstallationActivations { get; set; }

    public DateTimeOffset? ActivationTime(string key) =>
        InstallationActivations.ValueKind == JsonValueKind.Object &&
        InstallationActivations.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var at) && at != default && at.Offset == TimeSpan.Zero ? at : null;

    public void ActivateInstallation(IEnumerable<string> keys)
    {
        var times = ClientSecretKeys.Staff.Append(ClientSecretKeys.Customer)
            .Where(k => ActivationTime(k).HasValue).ToDictionary(k => k, ActivationTime);
        var now = DateTimeOffset.UtcNow;
        foreach (var key in keys) times[key] = now;
        InstallationActivations = JsonSerializer.SerializeToElement(times);
    }

    public Dictionary<string, ClientSecretValue> Credentials { get; init; } = new(StringComparer.Ordinal);
}

public sealed class CurrentClientSecret(string value, Guid revision, string? clientId = null)
{
    public string? ClientId { get; } = clientId;
    [JsonIgnore]
    public string Value { get; } = value;
    public Guid Revision { get; } = revision;
    public override string ToString() => "[redacted client secret]";
}

public sealed record ClientSecretMetadata(
    string Key, bool Configured, string Source, DateTimeOffset? ExpiresAt,
    DateTimeOffset? ChangedAt, bool ExpiresSoon, bool Expired,
    Guid? ClientId = null, Guid? Revision = null, bool InstallationAvailable = false, bool Unreadable = false, DateTimeOffset? CheckedAt = null,
    AppReplacementStatus? Replacement = null);

public sealed record ClientSecretsMetadata(Guid Revision, bool RotationEnabled, IReadOnlyList<ClientSecretMetadata> Credentials);

public sealed class ClientSecretOperation
{
    public string Completion { get; set; } = "success";
    public Guid? ProvenApp { get; set; }
    public Guid? ProvenTenant { get; set; }
    public Guid Revision { get; init; }
    public Guid PreviousRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ClientId { get; init; }
    public Guid? UserId { get; init; }
    public string Key { get; init; } = string.Empty;
    public string Source { get; init; } = "console";
    public string? Reason { get; set; }
    public DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed class PendingClientSecretRotation
{
    public ClientSecretOperation Operation { get; init; } = new();
    public ClientSecretPayload Payload { get; init; } = new();
}

public interface IClientSecretValidator
{
    Task ValidateAsync(string key, string value, CancellationToken cancellationToken, Guid? clientId = null);
}

public interface IClientSecretRotationAudit
{
    Task WriteAsync(ClientSecretOperation operation, string phase, CancellationToken cancellationToken);
    Task<bool> ExistsAsync(Guid revision, string phase, CancellationToken cancellationToken);
}

public interface IRuntimeClientSecrets
{
    CurrentClientSecret GetCurrent(string key);
}

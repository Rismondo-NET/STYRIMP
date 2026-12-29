using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Platform.API.Services.Certificates;

// Browser uploads are checked twice. Nothing from the preview is kept on the server.
internal sealed record CertificateUpload(string? Pfx, string? Password, string? Chain, string? Key,
    string? DeploymentId, string? ExpectedFingerprint, string? Fingerprint)
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 3
    };

    private sealed record Internal(string DeploymentId, string ExpectedFingerprint, bool Confirm);

    internal static async Task<CertificateUpload> ReadInternalAsync(HttpRequest request, CancellationToken token)
    {
        if (!request.HasJsonContentType())
            throw new CertificateRefusal(415, "JSON_REQUIRED", "Send the confirmation as JSON.");
        var invalid = new CertificateRefusal(400, "VALIDATION_ERROR", "Review the current certificate and confirm the switch.");
        var buffer = new byte[4097];
        var n = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (n == buffer.Length) throw new CertificateRefusal(413, "PAYLOAD_TOO_LARGE", "Send up to 4 KiB.");
        try
        {
            var input = JsonSerializer.Deserialize<Internal>(buffer.AsSpan(0, n), Strict);
            if (input is not { Confirm: true, DeploymentId.Length: 36 } ||
                !Guid.TryParseExact(input.DeploymentId, "D", out _) ||
                !Regex.IsMatch(input.ExpectedFingerprint ?? "", @"\A[a-f0-9]{64}\z")) throw invalid;
            return new(null, null, null, null, input.DeploymentId, input.ExpectedFingerprint, null);
        }
        catch (JsonException) { throw invalid; }
    }

    internal static async Task<CertificateUpload> ReadAsync(HttpRequest request, bool preview, CancellationToken token)
    {
        if (!request.HasJsonContentType())
            throw new CertificateRefusal(415, "JSON_REQUIRED", "Send the certificate files as JSON.");
        var invalid = new CertificateRefusal(400, "VALIDATION_ERROR", "Choose a PFX and password or a PEM chain and unencrypted key. Check the files again before installing.");
        var buffer = new byte[1_450_001];
        try
        {
            var n = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (n == buffer.Length) throw new CertificateRefusal(413, "PAYLOAD_TOO_LARGE", "Use a certificate file up to 1 MiB and a PEM key up to 32 KiB.");
            var input = JsonSerializer.Deserialize<CertificateUpload>(buffer.AsSpan(0, n), Strict);
            if (input is not ({ Pfx.Length: > 0 and <= 1_400_000, Password.Length: <= 4000, Chain: null, Key: null }
                or { Chain.Length: > 0, Key.Length: > 0, Pfx: null, Password: null })) throw invalid;
            if (input.Chain != null && (Encoding.UTF8.GetByteCount(input.Chain) > 1 << 20 ||
                Encoding.UTF8.GetByteCount(input.Key!) > 32768)) throw invalid;
            if (preview)
            {
                if (input.DeploymentId != null || input.ExpectedFingerprint != null || input.Fingerprint != null) throw invalid;
            }
            else if (input.DeploymentId?.Length != 36 || !Guid.TryParseExact(input.DeploymentId, "D", out _) ||
                !Regex.IsMatch(input.ExpectedFingerprint ?? "", @"\A[a-f0-9]{64}\z") ||
                !Regex.IsMatch(input.Fingerprint ?? "", @"\A[a-f0-9]{64}\z")) throw invalid;
            return input;
        }
        catch (JsonException) { throw invalid; }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}

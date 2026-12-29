using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Platform.API.Services.Certificates;

internal sealed class CertificateRefusal(int status, string code, string message) : Exception(message)
{
    internal string Code => code;
    internal IResult Result() => Results.Json(new { error = Message, code }, statusCode: status);
    internal static CertificateRefusal Busy() => new(409, "PLATFORM_BUSY", "Wait for host maintenance to finish and try again.");
    internal static CertificateRefusal Listener() => new(503, "LISTENER_CHECK_FAILED", "Could not check the HTTPS listener. Check Caddy and try again.");
    internal static CertificateRefusal Invalid(string message) => new(422, "CERTIFICATE_INVALID", message);
}

internal sealed record DeploymentInput(string DeploymentId, string ExpectedFingerprint, string Fingerprint,
    string Pfx, string Password)
{
    internal CertificateUpload AsUpload() => new(Pfx, Password, null, null, DeploymentId, ExpectedFingerprint, Fingerprint);

    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 3
    };

    internal static async Task<DeploymentInput> ReadAsync(HttpRequest request, CancellationToken token)
    {
        var invalid = new CertificateRefusal(400, "VALIDATION_ERROR", "Send a deployment UUID, two lowercase SHA-256 fingerprints, a base64 PFX and its password as JSON.");
        if (!request.HasJsonContentType()) throw invalid;
        var buffer = new byte[1_450_001];
        try
        {
            var n = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (n == buffer.Length) throw new CertificateRefusal(413, "PAYLOAD_TOO_LARGE", "Send a PFX of at most 1 MiB.");
            var value = JsonSerializer.Deserialize<DeploymentInput>(buffer.AsSpan(0, n), Strict);
            if (value is not { DeploymentId.Length: 36, ExpectedFingerprint.Length: 64, Fingerprint.Length: 64,
                    Password.Length: <= 4000, Pfx.Length: > 0 and <= 1_400_000 } ||
                !Guid.TryParseExact(value.DeploymentId, "D", out _) ||
                !Regex.IsMatch(value.Fingerprint, @"\A[a-f0-9]{64}\z") ||
                !Regex.IsMatch(value.ExpectedFingerprint, @"\A[a-f0-9]{64}\z")) throw invalid;
            return value;
        }
        catch (JsonException) { throw invalid; }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}

internal static class CertificateMaterial
{
    internal static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));

    internal static string[] Names(X509Certificate2 leaf) =>
        leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>().SingleOrDefault()?.EnumerateDnsNames().ToArray() ?? [];

    private static void ReadPem(string chain, string key, X509Certificate2Collection certificates)
    {
        var invalid = CertificateRefusal.Invalid("Use a leaf-first PEM chain and a single matching, unencrypted PEM key.");
        ReadOnlySpan<char> remaining = chain.AsSpan().Trim();
        while (!remaining.IsEmpty)
        {
            if (certificates.Count == 10 || !PemEncoding.TryFind(remaining, out var fields) ||
                fields.Location.Start.Value != 0 || !remaining[fields.Label].SequenceEqual("CERTIFICATE")) throw invalid;
            certificates.Add(X509Certificate2.CreateFromPem(remaining[fields.Location]));
            remaining = remaining[fields.Location.End..].TrimStart();
        }
        var pem = key.AsSpan().Trim();
        if (certificates.Count == 0 || !PemEncoding.TryFind(pem, out var block) ||
            pem[block.Location].Length != pem.Length ||
            pem[block.Label] is not ("PRIVATE KEY" or "RSA PRIVATE KEY" or "EC PRIVATE KEY")) throw invalid;
        using var leaf = certificates[0];
        certificates[0] = X509Certificate2.CreateFromPem(leaf.ExportCertificatePem(), pem);
    }

    internal static (string Chain, string Key) Open(DeploymentInput input, CertificateHost host) =>
        Open(input.AsUpload(), host).Pair;

    internal sealed record Summary(string Fingerprint, string[] DnsNames, string Issuer, DateTimeOffset NotAfter);

    internal static ((string Chain, string Key) Pair, Summary Certificate) Open(CertificateUpload input, CertificateHost host)
    {
        byte[] bytes = [];
        X509Certificate2Collection certificates = [];
        try
        {
            if (input.Chain != null) ReadPem(input.Chain, input.Key!, certificates);
            else
            {
                bytes = Convert.FromBase64String(input.Pfx!);
                if (bytes.Length > 1 << 20 || Convert.ToBase64String(bytes) != input.Pfx || input.Password!.Contains('\0'))
                    throw CertificateRefusal.Invalid("Use canonical base64 for a PFX of at most 1 MiB and check its password.");
                certificates = X509CertificateLoader.LoadPkcs12Collection(bytes, input.Password,
                    X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable,
                    new Pkcs12LoaderLimits { MaxKeys = 1, MaxCertificates = 10 });
            }
            var leaf = certificates.Single(c => c.HasPrivateKey);
            var fingerprint = Fingerprint(leaf);
            if (input.Fingerprint != null && fingerprint != input.Fingerprint)
                throw new CertificateRefusal(422, "FINGERPRINT_MISMATCH", "Check the fingerprint of the new certificate.");
            if (!leaf.MatchesHostname(host.Hostname, allowCommonName: false) ||
                host.ExternalHostname is { Length: > 0 } other && !leaf.MatchesHostname(other, allowCommonName: false))
                throw new CertificateRefusal(422, "HOSTNAME_MISMATCH", "Include every configured console host name in the certificate's DNS names.");
            var now = DateTime.UtcNow;
            if (leaf.NotBefore.ToUniversalTime() > now || leaf.NotAfter.ToUniversalTime() <= now.AddDays(1))
                throw CertificateRefusal.Invalid("Use a certificate valid now and for more than one day.");
            if (leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e =>
                    !e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value is "1.3.6.1.5.5.7.3.1" or "2.5.29.37.0")))
                throw CertificateRefusal.Invalid("Use a certificate that permits Server Authentication.");
            if (leaf.Extensions.OfType<X509KeyUsageExtension>().Any(e =>
                    !e.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature)))
                throw CertificateRefusal.Invalid("Use a certificate that permits Digital Signature.");

            using AsymmetricAlgorithm? key = (AsymmetricAlgorithm?)leaf.GetRSAPrivateKey() ?? leaf.GetECDsaPrivateKey();
            if (!(key is RSA { KeySize: >= 2048 } || key is ECDsa ec &&
                    ec.ExportParameters(false).Curve.Oid.Value is "1.2.840.10045.3.1.7" or "1.3.132.0.34"))
                throw CertificateRefusal.Invalid("Use RSA with at least 2048 bits, P-256 or P-384.");
            if (!key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(leaf.PublicKey.ExportSubjectPublicKeyInfo()))
                throw CertificateRefusal.Invalid("Include the matching private key.");

            var chain = OrderedChain(leaf, certificates);
            return ((chain, key.ExportPkcs8PrivateKeyPem() + "\n"),
                new(fingerprint, Names(leaf), leaf.Issuer, leaf.NotAfter.ToUniversalTime()));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidOperationException or ArgumentException)
        {
            throw CertificateRefusal.Invalid(input.Chain == null ? "Check the PFX, password and matching private key."
                : "Check the PEM chain and its matching unencrypted private key.");
        }
        finally
        {
            foreach (var cert in certificates) cert.Dispose();
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string OrderedChain(X509Certificate2 leaf, X509Certificate2Collection certificates)
    {
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.DisableCertificateDownloads = true;
        policy.RevocationMode = X509RevocationMode.NoCheck;
        policy.ExtraStore.AddRange(certificates);
        // The last supplied intermediate may be privately issued. Do not fetch
        // issuers or require a private root to be installed in this container.
        policy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        var invalid = CertificateRefusal.Invalid("Include the issuing certificates in order and check their validity and signatures.");
        if (!chain.Build(leaf)) throw invalid;
        var path = chain.ChainElements.Select(e => e.Certificate).ToArray();
        var supplied = path.Take(certificates.Count);
        // PKCS#12 collections can enumerate in reverse bag order. Emit only a
        // single verified path in listener order, never extra certificates.
        if (!supplied.SequenceEqual(certificates) && !supplied.SequenceEqual(certificates.Reverse())) throw invalid;
        if (path.Length > certificates.Count && (path.Length != certificates.Count + 1 ||
            !path[^1].SubjectName.RawData.SequenceEqual(path[^1].IssuerName.RawData))) throw invalid;
        if (path.Length == 1 && !leaf.SubjectName.RawData.SequenceEqual(leaf.IssuerName.RawData)) throw invalid;
        return string.Concat(path.Take(certificates.Count).Select(c => c.ExportCertificatePem() + "\n"));
    }
}

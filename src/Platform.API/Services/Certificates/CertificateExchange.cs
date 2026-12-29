using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Platform.Core.Entities;

namespace Platform.API.Services.Certificates;

internal sealed record CertificateHost(Guid InstanceId, string Hostname, string ExternalHostname, int Port,
    string? SavedFingerprint, string CustomerHostname = "");
internal sealed record CertificateResult(Guid RequestId, string State, string Code, string? Fingerprint = null);
internal sealed record ServedCertificate(string Fingerprint, DateTimeOffset NotBefore, DateTimeOffset NotAfter,
    string[] DnsNames, string Chain, [property: JsonIgnore] string Issuer);

internal class CertificateExchange(string root, string? version)
{
    internal string? Version => version;
    internal bool Enabled => File.Exists(Path.Combine(root, "certificate-host.json"));
    private readonly string _request = Path.Combine(root, "inbox", "certificate.json");
    private readonly string _tmp = Path.Combine(root, "inbox", "certificate.tmp");

    private T? Read<T>(string name)
    {
        var path = Path.Combine(root, name);
        if (!File.Exists(path)) return default;
        using var stream = File.OpenRead(path);
        if (stream.Length > 4096) throw new InvalidDataException();
        return JsonSerializer.Deserialize<T>(stream, JsonSerializerOptions.Web);
    }

    internal CertificateHost Host()
    {
        var host = Read<CertificateHost>("certificate-host.json");
        if (host is null || host.InstanceId == Guid.Empty || host.Port is < 1 or > 65535)
            throw new CertificateRefusal(409, "HTTPS_NOT_MANAGED", "Ask the host administrator to enable the certificate service.");
        if (string.IsNullOrWhiteSpace(host.Hostname))
            throw new CertificateRefusal(409, "HOSTNAME_NOT_SET", "Configure the console host name before deploying.");
        return host;
    }

    internal FileStream Lease()
    {
        try { return File.Open(Path.Combine(root, "maintenance.lock"), FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (IOException) { throw CertificateRefusal.Busy(); }
    }

    internal virtual async Task<ServedCertificate> ServedAsync(CertificateHost host, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("caddy", host.Port, timeout.Token);
            using var ssl = new SslStream(client.GetStream());
            ServedCertificate? result = null;
            // Observe the actual listener, including internal or expired leaves.
            // No application data is exchanged and no issuer URL may be fetched.
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host.Hostname, AllowTlsResume = false,
                CertificateChainPolicy = new() { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck },
                RemoteCertificateValidationCallback = (_, certificate, chain, _) =>
                {
                    if (certificate is not X509Certificate2 leaf || chain is null) return false;
                    var pem = string.Concat(chain.ChainElements.Select(e => e.Certificate)
                        .Where((c, i) => i == 0 || !c.IssuerName.RawData.SequenceEqual(c.SubjectName.RawData))
                        .Select(c => c.ExportCertificatePem() + "\n"));
                    result = new(CertificateMaterial.Fingerprint(leaf), leaf.NotBefore.ToUniversalTime(),
                        leaf.NotAfter.ToUniversalTime(), CertificateMaterial.Names(leaf), pem, leaf.Issuer);
                    return true;
                }
            }, timeout.Token);
            return result ?? throw CertificateRefusal.Listener();
        }
        catch when (!token.IsCancellationRequested) { throw CertificateRefusal.Listener(); }
    }

    internal async Task<ServedCertificate?> CustomerCertificateAsync(CertificateHost host, CancellationToken token)
    {
        if (string.IsNullOrEmpty(host.CustomerHostname)) return null;
        var served = await ServedAsync(host with { Hostname = host.CustomerHostname }, token);
        using var leaf = X509Certificate2.CreateFromPem(served.Chain);
        if (!leaf.MatchesHostname(host.CustomerHostname, allowCommonName: false) ||
            host.SavedFingerprint != null && host.SavedFingerprint != served.Fingerprint)
            throw new CertificateRefusal(409, "HOSTNAME_MISMATCH",
                $"Check the certificate served for {host.CustomerHostname}.");
        return served;
    }

    // The host and the API share the maintenance lock. Only the API has
    // concurrent readers, serialized at deployment time by PostgreSQL.
    internal void Publish(CertificateDeployment row, (string Chain, string Key)? material)
    {
        var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(_tmp, options))
            {
                object request = material is { } pair
                    ? new { row.RequestId, deploymentId = row.Id, row.ExpectedFingerprint, row.Fingerprint, pair.Chain, pair.Key }
                    : new { row.RequestId, deploymentId = row.Id, row.ExpectedFingerprint, mode = "internal" };
                JsonSerializer.Serialize(stream, request, JsonSerializerOptions.Web);
                stream.Flush(true);
            }
            File.Move(_tmp, _request, overwrite: false);
        }
        finally { File.Delete(_tmp); }
    }

    internal CertificateResult? Result(CertificateDeployment row)
    {
        var result = Read<CertificateResult>("certificate-result.json");
        if (row.Fingerprint == DeploymentView.InternalTarget && result?.State == "installed" &&
            (result.Fingerprint is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigitLower))) return null;
        if (result?.RequestId == row.RequestId &&
            (result is { State: "installed", Code: "" } or { State: "failed", Code: "RESTORE_FAILED" or "INTERRUPTED" }
                or { State: "restored", Code: "WRITE_FAILED" or "LISTENER_CHECK_FAILED" or "INTERRUPTED" })) return result;
        return null;
    }

    internal bool SettingsPending => GeneralSettingsExchange.IsPending(root) || GeneralSettingsExchange.BackupPending(root);
    internal bool Pending => File.Exists(_request) || Recovering;
    internal bool Recovering => File.Exists(Path.Combine(root, "certificate-busy"));
    internal void Clean() { File.Delete(_tmp); File.Delete(_request); }
}

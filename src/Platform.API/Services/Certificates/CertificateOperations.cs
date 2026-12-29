using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services.Certificates;

internal sealed record DeploymentView(Guid DeploymentId, string State, string Code, string Fingerprint,
    string PreviousFingerprint, DateTimeOffset UpdatedAt)
{
    // Only the console distinguishes a renewing target. Machine reads keep the same response shape.
    internal const string InternalTarget = "internal:";
    internal bool Automatic { get; init; }
    internal static DeploymentView From(CertificateDeployment row)
    {
        var automatic = row.Fingerprint.StartsWith(InternalTarget, StringComparison.Ordinal);
        return new(row.Id, row.State, row.Code, automatic ? row.Fingerprint[InternalTarget.Length..] : row.Fingerprint,
            row.PreviousFingerprint, row.UpdatedAt) { Automatic = automatic };
    }
}

internal sealed class CertificateOperations(CertificateExchange exchange, PlatformDbContext db, IAuditService audit)
{
    private Task LockAsync(CancellationToken token) =>
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(72617482)", token);

    internal async Task<DeploymentView?> ReadAsync(Guid? id, CancellationToken token)
    {
        await ObserveAsync(token);
        var row = await db.CertificateDeployments.AsNoTracking().Where(d => id == null || d.Id == id)
            .OrderByDescending(d => d.CreatedAt).FirstOrDefaultAsync(token);
        return row is null ? null : DeploymentView.From(row);
    }

    private static CertificateRefusal Running() => new(409, "DEPLOYMENT_RUNNING", "Another certificate deployment is running. Check its result first.");

    private static DeploymentView Replay(CertificateUpload input, CertificateDeployment row)
    {
        var matches = input.Fingerprint == null ? DeploymentView.From(row).Automatic : input.Fingerprint == row.Fingerprint;
        if (!matches || input.ExpectedFingerprint != row.ExpectedFingerprint)
            throw new CertificateRefusal(409, "DEPLOYMENT_CONFLICT", "This ID was used with different fingerprints. Use a new deployment ID.");
        return DeploymentView.From(row);
    }

    internal async Task<DeploymentView> SubmitAsync(CertificateUpload input, Guid? credential, Guid? actor, CancellationToken token)
    {
        if (credential.HasValue == actor.HasValue || credential.HasValue && input.Fingerprint == null) throw new InvalidOperationException();
        var id = Guid.Parse(input.DeploymentId!);
        await ObserveAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await LockAsync(token);
        var existing = await db.CertificateDeployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, token);
        if (existing != null) return Replay(input, existing);
        if (await db.CertificateDeployments.AnyAsync(d => d.State == "installing", token)) throw Running();

        var host = exchange.Host();
        using var lease = exchange.Lease();
        if (exchange.Pending) throw Running();
        if (exchange.SettingsPending) throw CertificateRefusal.Busy();
        var automatic = input.Fingerprint == null;
        if (automatic && host.SavedFingerprint == null)
            throw new CertificateRefusal(409, "CERTIFICATE_CHANGED", "The internal certificate is already in use. Refresh the page.");
        (string Chain, string Key)? material = automatic ? null : CertificateMaterial.Open(input, host).Pair;
        var served = await exchange.ServedAsync(host, token);
        var current = exchange.Host();
        if (host != current)
            throw new CertificateRefusal(422, "HOSTNAME_MISMATCH", "Console settings changed. Check the names and try again.");
        var same = served.Fingerprint == input.Fingerprint;
        if ((!same && input.ExpectedFingerprint != served.Fingerprint) ||
            host.SavedFingerprint is not null && host.SavedFingerprint != served.Fingerprint)
            throw new CertificateRefusal(409, "CERTIFICATE_CHANGED", "The active certificate changed. Read the console certificate again.");
        // Serialize the last permission check with revocation.
        if (credential.HasValue)
        {
            var author = await db.CertificateCredentials.FromSqlInterpolated(
                $"SELECT * FROM certificate_credentials WHERE id = {credential} FOR UPDATE").SingleOrDefaultAsync(token);
            if (author is null || author.RevokedAt != null || author.ExpiresAt <= DateTimeOffset.UtcNow || !author.CanWrite)
                throw new CertificateRefusal(401, "CREDENTIAL_EXPIRED", "Check the certificate credential and try again.");
        }

        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10)); // PostgreSQL round-trip precision
        var row = new CertificateDeployment
        {
            Id = id, CredentialId = credential, ExpectedFingerprint = input.ExpectedFingerprint!,
            Fingerprint = input.Fingerprint ?? DeploymentView.InternalTarget, PreviousFingerprint = served.Fingerprint, CreatedAt = now, UpdatedAt = now
        };
        db.CertificateDeployments.Add(row);
        await audit.WriteAsync(null, actor, "certificate.requested", "certificate_deployment", id, "requested",
            new { credentialId = credential, row.PreviousFingerprint, input.Fingerprint, automatic }, token);
        if (same) await FinishAsync(row, "installed", "", token);
        await tx.CommitAsync(token);

        // A crash from here on has a durable, audited row. A missing hand-over
        // is reconciled from the listener after the publication grace period.
        if (!same)
        {
            try { exchange.Publish(row, material); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await ObserveAsync(CancellationToken.None, publicationFailed: true);
                return (await ReadAsync(id, CancellationToken.None))!;
            }
        }
        return DeploymentView.From(row);
    }

    internal async Task ObserveAsync(CancellationToken token, bool publicationFailed = false)
    {
        if (!exchange.Enabled || !await db.CertificateDeployments.AsNoTracking().AnyAsync(d => d.State == "installing", token)) return;
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await LockAsync(token);
        var row = await db.CertificateDeployments.SingleOrDefaultAsync(d => d.State == "installing", token);
        if (row is null) return;
        var result = exchange.Result(row);
        if (result is not null)
        {
            await FinishAsync(row, result.State, result.Code, token, result.Fingerprint);
        }
        else
        {
            if (!publicationFailed && row.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-2)) return;
            FileStream lease;
            try { lease = exchange.Lease(); }
            catch (CertificateRefusal) { return; }
            using (lease)
            {
                if (exchange.Recovering) return;
                result = exchange.Result(row);
                if (result is not null) await FinishAsync(row, result.State, result.Code, token, result.Fingerprint);
                else
                {
                    exchange.Clean();
                    var host = exchange.Host();
                    string? served = null;
                    try { served = (await exchange.ServedAsync(host, token)).Fingerprint; }
                    catch (CertificateRefusal) { }
                    if (served == row.PreviousFingerprint && (host.SavedFingerprint == null || host.SavedFingerprint == served))
                        await FinishAsync(row, "restored", publicationFailed ? "WRITE_FAILED" : "INTERRUPTED", token);
                    else await FinishAsync(row, "failed", "INTERRUPTED", token);
                }
            }
        }
        await tx.CommitAsync(token);
    }

    private async Task FinishAsync(CertificateDeployment row, string state, string code, CancellationToken token, string? digest = null)
    {
        if (row.Fingerprint == DeploymentView.InternalTarget && state == "installed")
            row.Fingerprint += digest;
        row.State = state;
        row.Code = code;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.UpdatedAt = row.UpdatedAt.AddTicks(-(row.UpdatedAt.Ticks % 10));
        var actor = row.CredentialId.HasValue ? null : await db.AuditEvents.AsNoTracking()
            .Where(e => e.TargetId == row.Id && e.Action == "certificate.requested")
            .OrderByDescending(e => e.CreatedAt).Select(e => e.UserId).FirstOrDefaultAsync(token);
        await audit.WriteAsync(null, actor, "certificate.outcome", "certificate_deployment", row.Id,
            state == "installed" ? "success" : "failure", new { row.CredentialId, state, code, DeploymentView.From(row).Fingerprint }, token);
        await db.CertificateDeployments.Where(d => d.State != "installing").OrderByDescending(d => d.CreatedAt)
            .Skip(20).ExecuteDeleteAsync(token);
    }
}

internal sealed class CertificateObserver(CertificateExchange exchange, IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!exchange.Enabled) continue;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<CertificateOperations>().ObserveAsync(stoppingToken);
            }
            catch when (!stoppingToken.IsCancellationRequested)
            {
                // Retry after database or host recovery. Never log request details.
            }
        }
    }
}

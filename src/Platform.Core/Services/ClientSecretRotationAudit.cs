using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;

namespace Platform.Core.Services;

public sealed class ClientSecretRotationAudit(IAuditService auditService, PlatformDbContext dbContext) : IClientSecretRotationAudit
{
    private const string Prefix = "client_secret.";

    public async Task WriteAsync(ClientSecretOperation operation, string phase, CancellationToken cancellationToken)
    {
        try
        {
            var proof = phase == "success" && operation.ProvenApp.HasValue && operation.ProvenTenant.HasValue;
            await using var tx = proof ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
            if (proof)
            {
                // An administrator can sign in after publication but before journal recovery.
                // Serialize with the sign-in proof and fill only the events still missing.
                await dbContext.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(72617485)", cancellationToken);
                if (await ExistsAsync(operation.Revision, phase, cancellationToken)) return;
                var detail = new { clientId = operation.ProvenApp, tenantId = operation.ProvenTenant };
                var saved = await dbContext.AuditEvents.Where(e => e.TargetId == operation.Revision && e.Result == "success")
                    .Select(e => e.Action).ToListAsync(cancellationToken);
                if (!saved.Contains("staff_membership.confirmed"))
                    await auditService.WriteAsync(null, operation.UserId, "staff_membership.confirmed", "application",
                        operation.Revision, "success", detail, cancellationToken);
                if (!saved.Contains("staff_membership.cutover"))
                    await auditService.WriteAsync(null, operation.UserId, "staff_membership.cutover", "installation",
                        operation.Revision, "success", detail, cancellationToken);
            }
            await auditService.WriteAsync(null, operation.UserId, Prefix + phase, "client_secret",
                operation.Revision, phase is "success" or "checked" or "reviewed" or "trial_started" or "trial_passed" or "confirmed" or "reverted_unconfirmed" ? "success" : phase == "prepare" ? "prepared" : "failure",
                new
                {
                    credential = operation.Key,
                    clientId = operation.ProvenApp,
                    application = operation.Key switch
                    {
                        ClientSecretKeys.AzureAd => "STYRIMP - MSP",
                        ClientSecretKeys.PartnerCenter => "STYRIMP - Partner Center",
                        ClientSecretKeys.Customer => "STYRIMP - Customer Portal",
                        "accounting" => "Accounting token",
                        _ => "All app registrations"
                    },
                    previousRevision = operation.PreviousRevision,
                    revision = operation.Revision,
                    source = operation.Source,
                    reason = operation.Reason,
                    expiresAt = operation.ExpiresAt,
                    requestedAt = operation.RequestedAt
                }, cancellationToken);
            if (tx != null) await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            // A failed SaveChanges must not accidentally persist a stale prepare on the next audit attempt.
            foreach (var entry in dbContext.ChangeTracker.Entries<AuditEvent>()
                .Where(entry => entry.State == EntityState.Added && entry.Entity.TargetId == operation.Revision))
            {
                entry.State = EntityState.Detached;
            }
            throw;
        }
    }

    public Task<bool> ExistsAsync(Guid revision, string phase, CancellationToken cancellationToken) =>
        dbContext.AuditEvents.AsNoTracking().AnyAsync(entry => entry.TargetId == revision &&
            entry.TargetType == "client_secret" && entry.Action == Prefix + phase, cancellationToken);
}

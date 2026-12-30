using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Services;

namespace Platform.API.Services;

public sealed class StaffMembershipProof(PlatformDbContext db, IAuditService audit, IConfiguration configuration,
    ILogger<StaffMembershipProof> logger, IHttpContextAccessor? accessor = null,
    EncryptedClientSecretStore? store = null, ClientSecretRotationService? rotation = null)
{
    // The updater accepts a confirmation for this long.
    public static readonly TimeSpan Validity = TimeSpan.FromDays(7);
    private const string Action = "staff_membership.confirmed";
    private readonly MspActivation active = accessor?.HttpContext?.Features.Get<MspActivation>() ?? store?.Msp() ??
        new(Guid.TryParse(configuration["AzureAd:ClientId"], out var client) ? client : Guid.Empty, Guid.Empty, null, null);
    private Guid clientId => active.ClientId;
    private Guid? Generation => active.Generation == Guid.Empty ? null : active.Generation;
    private readonly Guid tenantId = Guid.TryParse(configuration["AzureAd:TenantId"], out var tenant) ? tenant : Guid.Empty;

    public static bool Current(DateTimeOffset? confirmedAt)
    {
        var now = DateTimeOffset.UtcNow;
        return confirmedAt >= now - Validity && confirmedAt <= now;
    }

    public StaffMembershipClass Classify(ClaimsPrincipal user) => StaffMembership.Classify(
        user.FindAll("acct").Select(c => c.Value).ToArray(),
        user.Claims.Where(c => c.Type is "idp" or "http://schemas.microsoft.com/identity/claims/identityprovider")
            .Select(c => c.Value).ToArray(), tenantId.ToString());

    public Task<DateTimeOffset?> ConfirmedAtAsync(CancellationToken token)
    {
        if (clientId == Guid.Empty || tenantId == Guid.Empty) return Task.FromResult<DateTimeOffset?>(null);
        var detail = JsonSerializer.Serialize(new { clientId, tenantId });
        var now = DateTimeOffset.UtcNow;
        return db.AuditEvents.Where(e => e.Action == Action && e.Result == "success" && e.Detail == detail && e.CreatedAt <= now &&
            e.TargetId == Generation && (active.ActivatedAt == null || e.CreatedAt >= active.ActivatedAt))
            .MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);
    }

    internal static bool FreshToken(ClaimsPrincipal user)
    {
        if (user.FindAll("iat").ToArray() is not [var issued] || !long.TryParse(issued.Value, out var seconds))
            return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Allows the same five minutes of clock difference as the token validation.
        return seconds <= now + 300 && seconds >= now - 600;
    }

    // Only after successful MSP provisioning. A session can revisit the sign-in completion page and renew
    // its token first. That is sufficient: Entra issues it for this app with the current role and acct.
    public async Task TryRecordAsync(ClaimsPrincipal user, Guid userId, CancellationToken token, bool freshStaffSignIn = false)
    {
        try
        {
            if (clientId == Guid.Empty || tenantId == Guid.Empty ||
                !user.Claims.Any(c => c.Type is "roles" or ClaimTypes.Role && c.Value == "Partner.Admin") ||
                user.Claims.Where(c => c.Type is "tid" or "http://schemas.microsoft.com/identity/claims/tenantid").ToArray() is not [var tid] ||
                !Guid.TryParse(tid.Value, out var loginTenant) || loginTenant != tenantId ||
                Classify(user) != StaffMembershipClass.Member ||
                !FreshToken(user))
                return;

            // Only the normal OIDC callback confirms a switch. A renewed session can
            // refresh the staff check but cannot cancel the automatic return.
            if (rotation != null && active.ConfirmBy != null && freshStaffSignIn)
                await rotation.ConfirmMspAsync(active, userId, token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            // Serialize the check and insert across API instances, including the first sign-in.
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(72617485)", token);
            if ((await ConfirmedAtAsync(token))?.UtcDateTime.Date != DateTime.UtcNow.Date)
                await audit.WriteAsync(null, userId, "staff_membership.confirmed", "application", Generation, "success", new { clientId, tenantId }, token);
            // Recovery starts a new generation without a trial. Its own first confirmed
            // administrator sign-in supplies the marker, even if a daily proof already exists.
            if (Generation.HasValue && !await StaffCutover.RecordedAsync(db, clientId, tenantId, Generation))
                await audit.WriteAsync(null, userId, "staff_membership.cutover", "installation", Generation, "success", new { clientId, tenantId }, token);
            await transaction.CommitAsync(token);
        }
        catch
        {
            logger.LogWarning("Could not record the staff check. Sign-in continued.");
        }
    }
}

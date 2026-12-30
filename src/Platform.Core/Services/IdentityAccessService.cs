using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;

namespace Platform.Core.Services
{
    // Access is read from the database on every request. A cached copy could outlive a suspension.
    public sealed class IdentityAccessService(
        PlatformDbContext dbContext,
        IAuditService auditService,
        IConfiguration configuration,
        ILogger<IdentityAccessService> logger) : IIdentityAccessService
    {
        private readonly string? _partnerTenantId = configuration["PartnerCenter:TenantId"];

        private AccessRejectedException Refuse(string reason, string message)
        {
            logger.LogWarning("Staff access refused: {Reason}", reason);
            return new AccessRejectedException(message);
        }

        private void RequireStaff(AuthenticatedUserInput input)
        {
            if (!Guid.TryParse(_partnerTenantId, out var partner) || partner == Guid.Empty ||
                !Guid.TryParse(input.LoginTenantId, out var login) || login != partner ||
                !Guid.TryParse(input.TenantId, out var home) || home != partner ||
                !input.TokenRoles.Any(r => r is "Partner.Admin" or "Partner.DeviceOperator") ||
                input.TokenRoles.Any(r => r is not ("Partner.Admin" or "Partner.DeviceOperator") && !CustomerRoles.All.Contains(r)))
                throw Refuse("tenant or role", "This sign-in is for partner staff. Customers must sign in through their organisation.");

            var membership = StaffMembership.Classify(input.AccountClaims, input.IdentityProviders, _partnerTenantId!);
            if (membership == StaffMembershipClass.Guest)
                throw Refuse("guest", "Guest sign-in has ended. Sign in with a member account of the partner directory.");
            if (membership != StaffMembershipClass.Member)
                throw Refuse("unverified membership", "Staff membership could not be verified. Add the acct claim to access tokens in STYRIMP - MSP, then sign in again.");
        }

        public async Task<AuthenticatedUserContext> GetCurrentUserAsync(
            AuthenticatedUserInput input,
            CancellationToken cancellationToken = default)
        {
            RequireStaff(input);
            try
            {
                return await SignInAsync(input, cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex, "ix_users_entra_oid_home_tenant_id"))
            {
                // Another first sign-in stored the same record. Nothing of this attempt was kept, and the record is found now.
                logger.LogInformation("Concurrent sign-in. Retrying once.");
                dbContext.ChangeTracker.Clear();
                return await SignInAsync(input, cancellationToken);
            }
        }

        private async Task<AuthenticatedUserContext> SignInAsync(AuthenticatedUserInput input, CancellationToken cancellationToken)
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            // A missing directory key cannot be row-locked. Serialize adoption and first provision
            // for this person so the next sign-in sees the committed key, even across API instances.
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtext({input.TenantId}), hashtext({input.EntraOid}))", cancellationToken);
            var user = await dbContext.Users.FromSql($"""
                SELECT * FROM users WHERE entra_oid = {input.EntraOid} AND home_tenant_id = {input.TenantId} FOR NO KEY UPDATE
                """).SingleOrDefaultAsync(cancellationToken);
            var adopted = false;
            // A GUID can already be another person's directory key. Never rename such a row.
            if (user == null && input.LegacySubject is { } subject && !Guid.TryParse(subject, out _))
            {
                user = await dbContext.Users.FromSql($"""
                    SELECT * FROM users WHERE entra_oid = {subject} AND home_tenant_id = {input.TenantId} FOR UPDATE
                    """).SingleOrDefaultAsync(cancellationToken);
                if (user != null)
                {
                    if (user.CustomerId != null || user.GuestSuspendedAt != null ||
                        await dbContext.CustomerIdentities.AnyAsync(i => i.UserId == user.Id ||
                            i.GuestKey == subject && i.GuestHomeTenant == input.TenantId, cancellationToken))
                        throw Refuse("restricted account", "This account is restricted or linked to customer sign-in. Contact your administrator.");
                    adopted = true;
                }
            }
            await CheckGuestAsync(input, cancellationToken);
            if (user?.CustomerId != null && (user.GuestSuspendedAt != null ||
                await dbContext.CustomerIdentities.AnyAsync(i => i.UserId == user.Id && (i.GuestKey == null || i.GuestBlocked), cancellationToken)))
                throw Refuse("restricted account", "This account is restricted or linked to customer sign-in. Contact your administrator.");

            if (user?.CustomerId != null && !input.FreshStaffSignIn)
                throw Refuse("fresh sign-in required", "Sign in again through the staff page to remove the old customer link.");

            var isProvisioned = user == null;
            var now = DateTime.UtcNow;
            user ??= new User { Id = Guid.NewGuid(), EntraOid = input.EntraOid, HomeTenantId = input.TenantId, CreatedAt = now };

            var linkChanged = user.CustomerId != null;
            var contact = input.ContactEmail is { } claim && !claim.Any(char.IsControl) ? claim.Trim() : null;
            if (contact is { Length: 0 or > 254 }) contact = null;
            var contactChanged = user.ContactEmail != contact;
            if (isProvisioned || adopted || linkChanged || contactChanged || user.DisplayName != input.DisplayName || user.Email != input.Email)
            {
                if (adopted) user.EntraOid = input.EntraOid;
                user.DisplayName = input.DisplayName;
                user.Email = input.Email;
                user.ContactEmail = contact;
                user.CustomerId = null;
                user.UpdatedAt = now;
                if (isProvisioned)
                {
                    dbContext.Users.Add(user);
                }

                await auditService.WriteAsync(Guid.Empty, user.Id, isProvisioned ? "user.provisioned" : "user.updated", "User", user.Id, "success",
                    new { linkChanged, contactChanged, directoryKeyAdopted = adopted }, cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new AuthenticatedUserContext
            {
                UserId = user.Id,
                EntraOid = user.EntraOid,
                Roles = input.TokenRoles,
                IsProvisioned = isProvisioned,
                IsPartnerUser = true
            };
        }

        public async Task<ResolvedRequestContext> ResolveRequestContextAsync(
            AuthenticatedUserInput input,
            CancellationToken cancellationToken = default)
        {
            RequireStaff(input);
            await CheckGuestAsync(input, cancellationToken);
            var user = await dbContext.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u =>
                    u.EntraOid == input.EntraOid &&
                    u.HomeTenantId == input.TenantId,
                    cancellationToken);

            if (user == null)
            {
                throw new AccessRejectedException("Your account is not provisioned.");
            }

            if (user.CustomerId != null)
                throw new AccessRejectedException("This staff account is still linked to a customer. Sign in again through the staff page.");

            return new ResolvedRequestContext
            {
                UserId = user.Id,
                CustomerId = user.CustomerId,
                EntraOid = user.EntraOid,
                HomeTenantId = user.HomeTenantId,
                DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? input.DisplayName : user.DisplayName,
                Email = string.IsNullOrWhiteSpace(user.Email) ? input.Email : user.Email,
                Roles = input.TokenRoles,
                IsPartnerUser = true
            };
        }

        private async Task CheckGuestAsync(AuthenticatedUserInput input, CancellationToken token)
        {
            if (await dbContext.CustomerIdentities.AnyAsync(i => i.GuestBlocked &&
                i.GuestHomeTenant == input.TenantId && (i.GuestKey == input.EntraOid ||
                    input.LegacySubject != null && i.GuestKey == input.LegacySubject), token))
                throw Refuse("blocked account", "Guest sign-in is disabled for this account. Sign in through your organisation.");
        }

        private static bool IsUniqueConstraintViolation(DbUpdateException exception, string constraintName)
        {
            return exception.InnerException?.Message.Contains(constraintName, StringComparison.OrdinalIgnoreCase) == true;
        }

    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using Platform.Core.Models;

namespace Platform.Core.Services
{
    // Access is read from the database on every request. A cached copy could outlive a suspension.
    public sealed class IdentityAccessService(
        PlatformDbContext dbContext,
        IPartnerCenterAdapter partnerCenterAdapter,
        IAuditService auditService,
        IConfiguration configuration,
        ILogger<IdentityAccessService> logger) : IIdentityAccessService
    {
        private const string GuestSuspended = "Your access has been suspended. Please contact your partner.";
        private static readonly TimeSpan VerificationLifetime = TimeSpan.FromHours(24);
        private readonly string? _partnerTenantId = configuration["PartnerCenter:TenantId"];

        public async Task<AuthenticatedUserContext> GetCurrentUserAsync(
            AuthenticatedUserInput input,
            CancellationToken cancellationToken = default)
        {
            try
            {
                return await SignInAsync(input, cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex, "ix_users_entra_oid_home_tenant_id")
                || IsUniqueConstraintViolation(ex, "ix_customers_tenant_id"))
            {
                // Another first sign-in stored the same record. Nothing of this attempt was kept, and the record is found now.
                logger.LogInformation("Sign-in for tenant {TenantId} raced with another one and runs again", input.TenantId);
                dbContext.ChangeTracker.Clear();
                return await SignInAsync(input, cancellationToken);
            }
        }

        private async Task<AuthenticatedUserContext> SignInAsync(AuthenticatedUserInput input, CancellationToken cancellationToken)
        {
            var isPartnerUser = IsPartnerUser(input.TokenRoles);
            var isPartnerTenantUser = isPartnerUser
                && !string.IsNullOrWhiteSpace(_partnerTenantId)
                && string.Equals(input.LoginTenantId, _partnerTenantId, StringComparison.OrdinalIgnoreCase);

            Customer? customer = null;

            if (!isPartnerTenantUser)
            {
                if (await dbContext.Access.IsHeldAsync(cancellationToken)) throw new AccessRejectedException(AccessRecovery.Message);
                // Before Partner Center is asked and before a customer could be created.
                if (!isPartnerUser && await IsRefusedNewGuestAsync(input, cancellationToken))
                {
                    // Someone moved to customer sign-in is no new guest and needs the right hint.
                    await CheckGuestAsync(input, cancellationToken);
                    throw await RefuseNewGuestAsync();
                }
                customer = await FindOrVerifyCustomerAsync(input.TenantId, cancellationToken);

                if (customer == null)
                {
                    logger.LogWarning("Tenant {TenantId} is not a valid customer", input.TenantId);
                    await RejectAsync(Guid.Empty, "unknown_tenant");
                    throw new AccessRejectedException("Your organisation is not registered. Please contact your partner.");
                }

                if (customer.AccessHold) throw new AccessRejectedException(AccessRecovery.Message);
                if (IsSuspended(customer.Status))
                {
                    logger.LogWarning("Tenant {TenantId} is suspended", input.TenantId);
                    await RejectAsync(customer.Id, "suspended");
                    throw new AccessRejectedException("Your account has been suspended. Please contact your partner.");
                }
            }
            else
            {
                logger.LogInformation("Allowing partner-tenant login for tenant {TenantId}", input.TenantId);
            }

            // The customer, the user and their audit events are stored together or not at all.
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

            // Serialize the lookup itself with linking, even when the profile needs no update.
            if (customer != null && dbContext.Entry(customer).State != EntityState.Detached)
            {
                await dbContext.Database.ExecuteSqlAsync(
                    $"SELECT 1 FROM customers WHERE id = {customer.Id} FOR NO KEY UPDATE", cancellationToken);
            }
            // There is no customer row to lock on a first sign-in. Serialize creation with pause/open.
            // While any customer is still under review, an unknown one may have been suspended after the backup.
            if (customer != null && dbContext.Entry(customer).State == EntityState.Detached)
            {
                await dbContext.Access.LockAsync(cancellationToken);
                if (await dbContext.Customers.AnyAsync(c => c.AccessHold, cancellationToken))
                    throw new AccessRejectedException(AccessRecovery.Message);
            }
            if (customer != null && (await dbContext.Access.IsHeldAsync(cancellationToken) ||
                await dbContext.Customers.AnyAsync(c => c.Id == customer.Id && c.AccessHold, cancellationToken)))
                throw new AccessRejectedException(AccessRecovery.Message);
            await CheckGuestAsync(input, cancellationToken);

            // The partner-role path has no customer lock. Serialize changes to the link on the user itself.
            var user = await dbContext.Users.FromSql($"""
                SELECT * FROM users WHERE entra_oid = {input.EntraOid} AND home_tenant_id = {input.TenantId} FOR NO KEY UPDATE
                """).SingleOrDefaultAsync(cancellationToken);
            if (user != null && await IsSuspendedGuestAsync(user, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
                await RejectAsync(user.CustomerId ?? Guid.Empty, "guest_suspended");
                throw new AccessRejectedException(GuestSuspended);
            }

            // The final decision, under the lock that the switch takes: once it is off, no sign-in already on its way adds anyone.
            if (!isPartnerUser && (customer == null || dbContext.Entry(customer).State == EntityState.Detached || user?.CustomerId != customer.Id))
            {
                await dbContext.Access.LockAsync(cancellationToken);
                if (!await dbContext.AccessStates.AnyAsync(s => s.NewGuests, cancellationToken))
                {
                    // Nothing of the sign-in stays, only the record of the refusal.
                    await transaction.RollbackAsync(cancellationToken);
                    dbContext.ChangeTracker.Clear();
                    throw await RefuseNewGuestAsync();
                }
            }
            var isProvisioned = user == null;
            var now = DateTime.UtcNow;
            user ??= new User { Id = Guid.NewGuid(), EntraOid = input.EntraOid, HomeTenantId = input.TenantId, CreatedAt = now };

            if (customer != null && dbContext.Entry(customer).State == EntityState.Detached)
            {
                dbContext.Customers.Add(customer);
                await auditService.WriteAsync(customer.Id, user.Id, "customer.created", "customer", customer.Id, "success",
                    new { customer.Name, customer.TenantId, source = "first_sign_in" }, cancellationToken);
            }
            else if (customer != null && dbContext.Entry(customer).State == EntityState.Modified)
            {
                var entry = dbContext.Entry(customer);
                await auditService.WriteAsync(customer.Id, user.Id, "customer.verified", "customer", customer.Id, "success", new
                {
                    nameChanged = entry.Property(item => item.Name).IsModified,
                    partnerCenterIdChanged = entry.Property(item => item.PartnerCenterId).IsModified,
                    source = "sign_in"
                }, cancellationToken);
            }

            var linkChanged = user.CustomerId != customer?.Id;
            var contact = input.ContactEmail is { } claim && !claim.Any(char.IsControl) ? claim.Trim() : null;
            if (contact is { Length: 0 or > 254 }) contact = null;
            var contactChanged = user.ContactEmail != contact;
            if (isProvisioned || linkChanged || contactChanged || user.DisplayName != input.DisplayName || user.Email != input.Email)
            {
                user.DisplayName = input.DisplayName;
                user.Email = input.Email;
                user.ContactEmail = contact;
                user.CustomerId = customer?.Id;
                user.UpdatedAt = now;
                if (isProvisioned)
                {
                    dbContext.Users.Add(user);
                }

                await auditService.WriteAsync(customer?.Id ?? Guid.Empty, user.Id, isProvisioned ? "user.provisioned" : "user.updated", "User", user.Id, "success",
                    new { linkChanged, contactChanged }, cancellationToken);
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new AuthenticatedUserContext
            {
                UserId = user.Id,
                EntraOid = user.EntraOid,
                Customer = customer == null
                    ? null
                    : new CustomerSummary
                    {
                        Id = customer.Id,
                        Name = customer.Name,
                        TenantId = customer.TenantId,
                        Status = customer.Status
                    },
                Roles = input.TokenRoles,
                IsProvisioned = isProvisioned,
                IsPartnerUser = isPartnerUser
            };

            async Task<AccessRejectedException> RefuseNewGuestAsync()
            {
                logger.LogWarning("A new guest of tenant {TenantId} was refused because new guests are off", input.TenantId);
                await RejectAsync(Guid.Empty, "new_guest");
                return new AccessRejectedException("Your account is not set up in this portal. Ask your partner for access.");
            }

            Task RejectAsync(Guid customerId, string reason) => auditService.WriteAsync(
                customerId, Guid.Empty, "user.login.rejected", "User", Guid.Empty, "failure", new { reason, tid = input.TenantId }, cancellationToken);
        }

        public async Task<ResolvedRequestContext> ResolveRequestContextAsync(
            AuthenticatedUserInput input,
            CancellationToken cancellationToken = default)
        {
            var isPartnerUser = IsPartnerUser(input.TokenRoles);

            if (!isPartnerUser && await dbContext.Access.IsHeldAsync(cancellationToken))
                throw new AccessRejectedException(AccessRecovery.Message);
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

            Customer? customer = null;
            if (await IsSuspendedGuestAsync(user, cancellationToken)) throw new AccessRejectedException(GuestSuspended);
            if (user.CustomerId.HasValue)
            {
                customer = await dbContext.Customers
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == user.CustomerId.Value, cancellationToken);

                if (customer == null || !CustomerVerification.IsSameTenant(customer.TenantId, input.TenantId))
                {
                    logger.LogWarning("The customer {CustomerId} of user {UserId} does not belong to the tenant of the sign-in", user.CustomerId, user.Id);
                    throw new AccessRejectedException("Your customer access could not be resolved.");
                }

                if (customer.AccessHold) throw new AccessRejectedException(AccessRecovery.Message);
                if (IsSuspended(customer.Status))
                {
                    throw new AccessRejectedException("Your account has been suspended. Please contact your partner.");
                }
            }
            else if (!isPartnerUser)
            {
                throw new AccessRejectedException("Your account is not linked to a customer.");
            }

            return new ResolvedRequestContext
            {
                UserId = user.Id,
                CustomerId = user.CustomerId,
                EntraOid = user.EntraOid,
                HomeTenantId = user.HomeTenantId,
                DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? input.DisplayName : user.DisplayName,
                Email = string.IsNullOrWhiteSpace(user.Email) ? input.Email : user.Email,
                Roles = input.TokenRoles,
                AllowedModules = customer == null ? [] : isPartnerUser ? customer.AllowedModules
                    : customer.AllowedModules.Except(customer.DisabledModules, StringComparer.OrdinalIgnoreCase).ToArray(),
                IsPartnerUser = isPartnerUser
            };
        }

        /// <summary>
        /// Finds the customer of a tenant and confirms the relationship with Partner Center once a day.
        /// A customer that is not stored yet is returned detached. Nothing is saved here.
        /// </summary>
        private async Task<Customer?> FindOrVerifyCustomerAsync(string tenantId, CancellationToken cancellationToken)
        {
            var customer = await FindCustomerAsync(tenantId, cancellationToken);
            if (customer != null && (IsSuspended(customer.Status) || customer.PcLastVerifiedAt > DateTimeOffset.UtcNow - VerificationLifetime))
            {
                return customer;
            }

            var pcResult = await partnerCenterAdapter.GetCustomerByTenantAsync(tenantId, cancellationToken);
            var isConfirmed = pcResult.IsCustomer && !string.IsNullOrWhiteSpace(pcResult.PartnerCenterId);

            if (!isConfirmed)
            {
                // The provider text is never logged.
                var isTransient = pcResult.IsCustomer || pcResult.IsTransientError;
                logger.LogWarning("Partner Center did not confirm tenant {TenantId} (transient: {IsTransient})", tenantId, isTransient);
                if (isTransient && customer == null)
                {
                    // Not an answer about this organisation, so it must not be told that it is not registered.
                    throw new PartnerCenterApiException("The organisation could not be checked with Partner Center.", null,
                        pcResult.IsThrottled ? System.Net.HttpStatusCode.TooManyRequests : null, pcResult.RetryAfter);
                }

                return isTransient ? customer : null;
            }

            var now = DateTimeOffset.UtcNow;
            if (customer == null)
            {
                return new Customer
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    PartnerCenterId = pcResult.PartnerCenterId!,
                    Name = pcResult.Name ?? "Unknown",
                    Status = "active",
                    AllowedModules = ["autopilot"],
                    PcLastVerifiedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now
                };
            }

            customer.PartnerCenterId = pcResult.PartnerCenterId!;
            customer.Name = pcResult.Name ?? customer.Name;
            customer.PcLastVerifiedAt = now;
            customer.UpdatedAt = now;
            return customer;
        }

        /// <summary>Older records keep the tenant ID as it was typed, so the text alone does not find them.</summary>
        private async Task<Customer?> FindCustomerAsync(string tenantId, CancellationToken cancellationToken)
        {
            var customer = await dbContext.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId, cancellationToken);
            if (customer != null)
            {
                return customer;
            }

            var known = await dbContext.Customers.Select(c => new { c.Id, c.TenantId }).ToListAsync(cancellationToken);
            var match = known.FirstOrDefault(c => CustomerVerification.IsSameTenant(c.TenantId, tenantId));
            return match == null ? null : await dbContext.Customers.FirstOrDefaultAsync(c => c.Id == match.Id, cancellationToken);
        }

        /// <summary>A guest is known once a user record links them to an existing customer. Without one, the switch decides.</summary>
        private async Task<bool> IsRefusedNewGuestAsync(AuthenticatedUserInput input, CancellationToken token) =>
            !await dbContext.Users.AnyAsync(u => u.EntraOid == input.EntraOid && u.HomeTenantId == input.TenantId &&
                dbContext.Customers.Any(c => c.Id == u.CustomerId), token)
            && !await dbContext.AccessStates.AnyAsync(s => s.NewGuests, token);

        private Task<bool> IsSuspendedGuestAsync(User user, CancellationToken token) =>
            user.GuestSuspendedAt == null || user.CustomerId == null ? Task.FromResult(false) :
                dbContext.GuestUsers().AnyAsync(g => g.Id == user.Id && dbContext.Customers.Any(c => c.Id == g.CustomerId), token);

        private async Task CheckGuestAsync(AuthenticatedUserInput input, CancellationToken token)
        {
            if (await dbContext.CustomerIdentities.AnyAsync(i => i.GuestBlocked &&
                i.GuestKey == input.EntraOid && i.GuestHomeTenant == input.TenantId, token))
                throw new AccessRejectedException("Guest sign-in is disabled for this account. Sign in through your organisation.");
        }

        private static bool IsUniqueConstraintViolation(DbUpdateException exception, string constraintName)
        {
            return exception.InnerException?.Message.Contains(constraintName, StringComparison.OrdinalIgnoreCase) == true;
        }

        private static bool IsPartnerUser(IReadOnlyCollection<string> roles)
        {
            return roles.Any(r => r.StartsWith("Partner.", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsSuspended(string? status)
        {
            return string.Equals(status, "suspended", StringComparison.OrdinalIgnoreCase);
        }
    }
}

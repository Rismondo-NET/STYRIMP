using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;

namespace Platform.Core.Services;

// Changes are left pending here: IAuditService.WriteAsync saves them together with their audit event.
public class CustomerAdminService(PlatformDbContext dbContext, IAuditService auditService, IPartnerCenterAdapter partnerCenterAdapter) : ICustomerAdminService
{
    private static readonly string[] AllowedModuleKeys = ["autopilot", "licenses", "azure", "costs", "azure-costs", "invoices", "prices", "change-requests"];
    public static string[] PermittedModules(Customer customer) =>
        AllowedModuleKeys.Intersect(customer.AllowedModules, StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task<CustomerListItem> CreateCustomerAsync(string name, string tenantId, string? emailDomain, AuthenticatedUserContext actor, CancellationToken cancellationToken = default,
        bool licenseBilling = false, bool azureBilling = false)
    {
        var normalizedName = name.Trim();
        var normalizedTenantId = CustomerVerification.NormalizeTenantId(tenantId);

        // Older records keep the tenant ID as it was typed, so the text alone does not find them.
        var knownTenantIds = await dbContext.Customers.Select(customer => customer.TenantId).ToListAsync(cancellationToken);
        if (knownTenantIds.Any(known => CustomerVerification.IsSameTenant(known, normalizedTenantId)))
        {
            throw new InvalidOperationException("A customer with this tenant ID already exists.");
        }

        var verification = await partnerCenterAdapter.GetCustomerByTenantAsync(normalizedTenantId, cancellationToken);
        var partnerCenterId = CustomerVerification.RequirePartnerCenterId(verification);

        var now = DateTimeOffset.UtcNow;
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Name = normalizedName,
            TenantId = normalizedTenantId,
            PartnerCenterId = partnerCenterId,
            PcLastVerifiedAt = now,
            Status = "active",
            AllowedModules = ["autopilot"],
            AutopilotPartnerCenterSyncEnabled = true,
            LicensesSyncEnabled = true,
            LicensesCommerceMode = "approval_required",
            CreatedAt = now,
            UpdatedAt = now
        };

        if (licenseBilling) customer.AllowedModules = [.. customer.AllowedModules, "costs"];
        if (azureBilling) customer.AllowedModules = [.. customer.AllowedModules, "azure-costs"];
        dbContext.Customers.Add(customer);
        await auditService.WriteAsync(
            customer.Id,
            actor.UserId,
            "customer.created",
            "customer",
            customer.Id,
            "success",
            new { customer.Name, customer.TenantId, customer.AllowedModules },
            cancellationToken);

        return new CustomerListItem
        {
            Id = customer.Id,
            Name = customer.Name,
            TenantId = customer.TenantId,
            Status = customer.Status,
            UserCount = 0,
            AllowedModules = customer.AllowedModules,
            AutopilotPartnerCenterSyncEnabled = customer.AutopilotPartnerCenterSyncEnabled,
            AutopilotPartnerCenterLastSyncedAt = null,
            AutopilotPartnerCenterDeviceCount = 0,
            AutopilotPartnerCenterSyncEligibleDeviceCount = 0,
            LicensesSyncEnabled = customer.LicensesSyncEnabled,
            LicensesLastSyncAttemptAt = customer.LicensesLastSyncAttemptAt,
            LicensesLastSyncSuccessAt = customer.LicensesLastSyncSuccessAt,
            LicensesLastSyncStatus = customer.LicensesLastSyncStatus,
            LicensesLastSyncError = customer.LicensesLastSyncError,
            LicensesCommerceMode = customer.LicensesCommerceMode
        };
    }

    public async Task<IReadOnlyCollection<CustomerListItem>> ListCustomersAsync(CancellationToken cancellationToken = default)
    {
        var syncLookup = await BuildSyncLookupAsync(cancellationToken);

        var customers = await CustomerRows().ToListAsync(cancellationToken);
        return customers.Select(customer => ApplySyncSummary(customer, syncLookup.GetValueOrDefault(customer.Id))).ToArray();
    }

    public async Task<CustomerListItem?> SelectedCustomerAsync(Guid? id, CancellationToken cancellationToken)
    {
        var row = await CustomerRows().FirstOrDefaultAsync(c => id == null || c.Id == id, cancellationToken);
        return row == null ? null : ApplySyncSummary(row, await BuildSyncSummaryAsync(row.Id, cancellationToken));
    }

    private IQueryable<CustomerListItem> CustomerRows() =>
        dbContext.Customers.AsNoTracking().OrderBy(customer => customer.Name).ThenBy(customer => customer.Id)
            .Select(customer => new CustomerListItem
            {
                Id = customer.Id,
                Name = customer.Name,
                TenantId = customer.TenantId,
                Status = customer.Status,
                UserCount = dbContext.Users.Count(user => user.CustomerId == customer.Id),
                AllowedModules = customer.AllowedModules,
                AutopilotPartnerCenterSyncEnabled = customer.AutopilotPartnerCenterSyncEnabled,
                LicensesSyncEnabled = customer.LicensesSyncEnabled,
                LicensesLastSyncAttemptAt = customer.LicensesLastSyncAttemptAt,
                LicensesLastSyncSuccessAt = customer.LicensesLastSyncSuccessAt,
                LicensesLastSyncStatus = customer.LicensesLastSyncStatus,
                LicensesLastSyncError = customer.LicensesLastSyncError,
                LicensesCommerceMode = customer.LicensesCommerceMode
            });

    public async Task<CustomerDetail?> GetCustomerAsync(Guid customerId, CancellationToken cancellationToken = default)
    {
        var customer = await dbContext.Customers
            .AsNoTracking()
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer is null)
        {
            return null;
        }

        var roleLookup = await dbContext.UserRoles
            .Where(role => role.CustomerId == customerId && CustomerRoles.All.Contains(role.Role))
            .GroupBy(role => role.UserId)
            .Select(group => new
            {
                UserId = group.Key,
                Role = group.OrderByDescending(item => item.AssignedAt).Select(item => item.Role).FirstOrDefault() ?? string.Empty
            })
            .ToDictionaryAsync(item => item.UserId, item => item.Role, cancellationToken);

        var updatesEnabled = await dbContext.NotificationSettings.Select(s => s.CustomerEnabled).SingleAsync(cancellationToken);
        // Read a guest transfer and its user key in one snapshot, including returns to guest sign-in.
        var rows = await (from u in dbContext.Users
                          join i in dbContext.CustomerIdentities on u.Id equals i.UserId into linked
                          from i in linked.DefaultIfEmpty()
                          where u.CustomerId == customerId
                          orderby u.DisplayName, u.Id
                          select new
                          {
                              u.Id, u.HomeTenantId, u.EntraOid, u.DisplayName, u.Email, u.ContactEmail, u.GuestSuspendedAt,
                              Identity = i == null ? null : new
                              {
                                  i.CustomerId, i.TenantId, i.ObjectId, i.GuestKey, i.GuestBlocked, i.GuestHomeTenant, i.Status, i.Role
                              }
                          }).ToListAsync(cancellationToken);

        var users = new List<CustomerProvisionedUser>();
        foreach (var row in rows)
        {
            var user = new CustomerProvisionedUser
            {
                UserId = row.Id, EntraOid = row.EntraOid, DisplayName = row.DisplayName, Email = row.Email,
                HasContactEmail = NotificationAddress.IsValid(row.ContactEmail), RequestUpdatesEnabled = updatesEnabled,
                Role = roleLookup.GetValueOrDefault(row.Id, string.Empty)
            };
            var identity = row.Identity;
            if (!Guid.TryParse(customer.TenantId, out var tenant) || tenant == Guid.Empty ||
                !Guid.TryParse(row.HomeTenantId, out var home) || home != tenant ||
                identity != null && (identity.CustomerId != customerId || identity.TenantId != tenant))
            {
                users.Add(new CustomerProvisionedUser { UserId = row.Id, DisplayName = "Unknown" });
                continue;
            }
            users.Add(user);
            if (identity == null || identity.GuestKey != null && !identity.GuestBlocked)
            {
                if (identity == null || identity.GuestKey == row.EntraOid && identity.GuestHomeTenant == row.HomeTenantId)
                {
                    user.AccountSource = "guest";
                    user.GuestSuspended = row.GuestSuspendedAt != null;
                }
            }
            else if (Guid.TryParse(row.EntraOid, out var oid) && oid == identity.ObjectId)
            {
                user.Role = identity.Role ?? string.Empty;
                user.AccountSource = "customer";
                user.ApprovalStatus = identity.Status.ToString();
            }
        }

        var syncSummary = await BuildSyncSummaryAsync(customerId, cancellationToken);

        return new CustomerDetail
        {
            Customer = ApplySyncSummary(BuildCustomerSummary(customer), syncSummary),
            Tags = customer.Tags,
            Users = users
        };
    }

    public Task<CustomerSummary?> SuspendCustomerAsync(Guid customerId, AuthenticatedUserContext actor, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(customerId, true, actor, cancellationToken);

    public Task<CustomerSummary?> ReactivateCustomerAsync(Guid customerId, AuthenticatedUserContext actor, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(customerId, false, actor, cancellationToken);

    /// <summary>Takes one status change at a time, so the answer and the audit event match what is stored.</summary>
    private async Task<CustomerSummary?> ChangeStatusAsync(Guid customerId, bool suspend, AuthenticatedUserContext actor, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {customerId} FOR NO KEY UPDATE", cancellationToken);
        var customer = await dbContext.Customers.SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);
        if (customer is null) return null;

        await dbContext.Entry(customer).ReloadAsync(cancellationToken);
        var status = suspend ? "suspended" : "active";
        if (customer.Status != status)
        {
            customer.Status = status;
            customer.UpdatedAt = DateTimeOffset.UtcNow;
            await auditService.WriteAsync(customer.Id, actor.UserId, suspend ? "customer.suspended" : "customer.reactivated", "customer", customer.Id, "success",
                new { customer.Name, customer.TenantId }, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return ApplySyncSummary(BuildCustomerSummary(customer), await BuildSyncSummaryAsync(customerId, cancellationToken));
    }

    public async Task<CustomerSummary?> SetAutopilotPartnerCenterSyncEnabledAsync(Guid customerId, bool enabled, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        var customer = await dbContext.Customers
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer is null)
        {
            return null;
        }

        customer.AutopilotPartnerCenterSyncEnabled = enabled;
        customer.UpdatedAt = DateTimeOffset.UtcNow;
        var syncSummary = await BuildSyncSummaryAsync(customerId, cancellationToken);
        await auditService.WriteAsync(
            customer.Id,
            actor.UserId,
            "customer.autopilot_partner_center_sync.updated",
            "customer",
            customer.Id,
            "success",
            new { enabled },
            cancellationToken);

        return ApplySyncSummary(BuildCustomerSummary(customer), syncSummary);
    }

    public async Task<CustomerSummary?> UpdateAllowedModulesAsync(Guid customerId, IReadOnlyCollection<string> allowedModules,
        AuthenticatedUserContext actor, CancellationToken cancellationToken = default, string[]? originalAllowedModules = null)
    {
        // Waits for a change by the customer, so the answer shows the choice that is stored.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {customerId} FOR NO KEY UPDATE", cancellationToken);
        var customer = await dbContext.Customers
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer is null)
        {
            return null;
        }
        await dbContext.Entry(customer).ReloadAsync(cancellationToken);

        // A stale customer list must not restore a billing permission another administrator withdrew.
        if (originalAllowedModules != null && !customer.AllowedModules.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(originalAllowedModules))
            throw new DbUpdateConcurrencyException();

        var normalized = allowedModules
            .Where(module => !string.IsNullOrWhiteSpace(module))
            .Select(module => module.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalized.Any(module => !AllowedModuleKeys.Contains(module, StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Unsupported module key.");
        }

        customer.AllowedModules = normalized;
        customer.UpdatedAt = DateTimeOffset.UtcNow;
        var syncSummary = await BuildSyncSummaryAsync(customerId, cancellationToken);
        await auditService.WriteAsync(
            customer.Id,
            actor.UserId,
            "customer.allowed_modules.updated",
            "customer",
            customer.Id,
            "success",
            new { customer.AllowedModules },
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return ApplySyncSummary(BuildCustomerSummary(customer), syncSummary);
    }

    public async Task<CustomerSummary?> UpdateLicensesSettingsAsync(Guid customerId, bool? syncEnabled, string? commerceMode, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        var customer = await dbContext.Customers
            .SingleOrDefaultAsync(entity => entity.Id == customerId, cancellationToken);

        if (customer is null)
        {
            return null;
        }

        if (syncEnabled.HasValue)
        {
            customer.LicensesSyncEnabled = syncEnabled.Value;
        }

        if (!string.IsNullOrWhiteSpace(commerceMode))
        {
            var normalized = commerceMode.Trim();
            if (normalized is not ("view_only" or "self_service" or "approval_required"))
            {
                throw new InvalidOperationException("Unsupported licenses commerce mode.");
            }

            customer.LicensesCommerceMode = normalized;
        }

        customer.UpdatedAt = DateTimeOffset.UtcNow;
        var syncSummary = await BuildSyncSummaryAsync(customerId, cancellationToken);
        await auditService.WriteAsync(
            customer.Id,
            actor.UserId,
            "licenses.commerce_mode.updated",
            "customer",
            customer.Id,
            "success",
            new
            {
                customer.LicensesSyncEnabled,
                customer.LicensesCommerceMode
            },
            cancellationToken);

        return ApplySyncSummary(BuildCustomerSummary(customer), syncSummary);
    }

    public async Task<CustomerProvisionedUser?> ChangeCustomerUserRoleAsync(Guid customerId, Guid userId, string role, AuthenticatedUserContext actor, CancellationToken cancellationToken = default)
    {
        role = CustomerRoles.All.FirstOrDefault(known => known.Equals(role, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Unsupported customer role.");

        var user = await dbContext.Users
            .SingleOrDefaultAsync(entity => entity.Id == userId && entity.CustomerId == customerId, cancellationToken);

        if (user is null)
        {
            return null;
        }

        var existingRoles = await dbContext.UserRoles
            .Where(entry => entry.UserId == userId && entry.CustomerId == customerId && CustomerRoles.All.Contains(entry.Role))
            .ToListAsync(cancellationToken);

        var previousRole = existingRoles
            .OrderByDescending(entry => entry.AssignedAt)
            .Select(entry => entry.Role)
            .FirstOrDefault() ?? string.Empty;

        if (existingRoles.Count > 0)
        {
            dbContext.UserRoles.RemoveRange(existingRoles);
        }

        dbContext.UserRoles.Add(new UserRole
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CustomerId = customerId,
            Role = role,
            AssignedAt = DateTimeOffset.UtcNow,
            AssignedBy = actor.UserId
        });

        await auditService.WriteAsync(
            customerId,
            actor.UserId,
            "user.role.changed",
            "user",
            userId,
            "success",
            new { previousRole, newRole = role },
            cancellationToken);

        return new CustomerProvisionedUser
        {
            UserId = user.Id,
            EntraOid = user.EntraOid,
            DisplayName = user.DisplayName,
            Email = user.Email,
            HasContactEmail = NotificationAddress.IsValid(user.ContactEmail),
            RequestUpdatesEnabled = await dbContext.NotificationSettings.Select(s => s.CustomerEnabled).SingleAsync(cancellationToken),
            Role = role
        };
    }

    private async Task<Dictionary<Guid, SyncSummary>> BuildSyncLookupAsync(CancellationToken cancellationToken, Guid? id = null)
    {
        var summaries = await dbContext.AutopilotPartnerCenterDevices
            .AsNoTracking()
            .Where(device => id == null || device.CustomerId == id)
            .GroupBy(device => device.CustomerId)
            .Select(group => new SyncSummary
            {
                CustomerId = group.Key,
                LastSyncedAt = group.Max(device => (DateTimeOffset?)device.SyncedAt),
                DeviceCount = group.Count(),
                SyncEligibleDeviceCount = group.Count(device =>
                    (device.HardwareHash != null && device.HardwareHash != "")
                    || (device.WindowsProductId != null && device.WindowsProductId != "")
                    || ((device.Serial != null && device.Serial != "")
                        && (device.Manufacturer != null && device.Manufacturer != "")
                        && (device.Model != null && device.Model != "")))
            })
            .ToDictionaryAsync(item => item.CustomerId, cancellationToken);

        // The inventory has no rows after an empty sync. Preserve the last success across later failures.
        const string completed = "autopilot.partner_center_sync.completed";
        const string failed = "autopilot.partner_center_sync.failed";
        var attempts = await dbContext.AuditEvents
            .Where(e => e.CustomerId != null && (id == null || e.CustomerId == id) &&
                (e.Action == completed && e.Result == "success" || e.Action == failed))
            .GroupBy(e => e.CustomerId!.Value)
            .Select(g => new
            {
                CustomerId = g.Key,
                LastSuccess = g.Max(e => e.Action == completed ? (DateTimeOffset?)e.CreatedAt : null),
                LastFailure = g.Max(e => e.Action == failed ? (DateTimeOffset?)e.CreatedAt : null)
            }).ToListAsync(cancellationToken);
        foreach (var attempt in attempts)
        {
            if (!summaries.TryGetValue(attempt.CustomerId, out var summary))
                summaries[attempt.CustomerId] = summary = new SyncSummary { CustomerId = attempt.CustomerId };
            if (summary.LastSyncedAt == null || attempt.LastSuccess > summary.LastSyncedAt)
                summary.LastSyncedAt = attempt.LastSuccess;
            summary.LastFailedAt = attempt.LastFailure;
        }
        return summaries;
    }

    private async Task<SyncSummary?> BuildSyncSummaryAsync(Guid customerId, CancellationToken cancellationToken) =>
        (await BuildSyncLookupAsync(cancellationToken, customerId)).GetValueOrDefault(customerId);

    private static CustomerListItem ApplySyncSummary(CustomerListItem customer, SyncSummary? summary)
    {
        return new CustomerListItem
        {
            Id = customer.Id,
            Name = customer.Name,
            TenantId = customer.TenantId,
            Status = customer.Status,
            UserCount = customer.UserCount,
            AllowedModules = customer.AllowedModules,
            AutopilotPartnerCenterSyncEnabled = customer.AutopilotPartnerCenterSyncEnabled,
            AutopilotPartnerCenterLastSyncedAt = summary?.LastSyncedAt,
            AutopilotPartnerCenterLastFailedAt = summary?.LastFailedAt,
            AutopilotPartnerCenterDeviceCount = summary?.DeviceCount ?? 0,
            AutopilotPartnerCenterSyncEligibleDeviceCount = summary?.SyncEligibleDeviceCount ?? 0,
            LicensesSyncEnabled = customer.LicensesSyncEnabled,
            LicensesLastSyncAttemptAt = customer.LicensesLastSyncAttemptAt,
            LicensesLastSyncSuccessAt = customer.LicensesLastSyncSuccessAt,
            LicensesLastSyncStatus = customer.LicensesLastSyncStatus,
            LicensesLastSyncError = customer.LicensesLastSyncError,
            LicensesCommerceMode = customer.LicensesCommerceMode
        };
    }

    private static CustomerSummary ApplySyncSummary(CustomerSummary customer, SyncSummary? summary)
    {
        return new CustomerSummary
        {
            Id = customer.Id,
            Name = customer.Name,
            TenantId = customer.TenantId,
            Status = customer.Status,
            AllowedModules = customer.AllowedModules,
            DisabledModules = customer.DisabledModules,
            AutopilotPartnerCenterSyncEnabled = customer.AutopilotPartnerCenterSyncEnabled,
            AutopilotPartnerCenterLastSyncedAt = summary?.LastSyncedAt,
            AutopilotPartnerCenterLastFailedAt = summary?.LastFailedAt,
            AutopilotPartnerCenterDeviceCount = summary?.DeviceCount ?? 0,
            AutopilotPartnerCenterSyncEligibleDeviceCount = summary?.SyncEligibleDeviceCount ?? 0,
            LicensesSyncEnabled = customer.LicensesSyncEnabled,
            LicensesLastSyncAttemptAt = customer.LicensesLastSyncAttemptAt,
            LicensesLastSyncSuccessAt = customer.LicensesLastSyncSuccessAt,
            LicensesLastSyncStatus = customer.LicensesLastSyncStatus,
            LicensesLastSyncError = customer.LicensesLastSyncError,
            LicensesCommerceMode = customer.LicensesCommerceMode
        };
    }

    private static CustomerSummary BuildCustomerSummary(Customer customer) => new()
    {
        Id = customer.Id,
        Name = customer.Name,
        TenantId = customer.TenantId,
        Status = customer.Status,
        AllowedModules = customer.AllowedModules,
        DisabledModules = PermittedModules(customer).Intersect(customer.DisabledModules, StringComparer.OrdinalIgnoreCase).ToArray(),
        AutopilotPartnerCenterSyncEnabled = customer.AutopilotPartnerCenterSyncEnabled,
        LicensesSyncEnabled = customer.LicensesSyncEnabled,
        LicensesLastSyncAttemptAt = customer.LicensesLastSyncAttemptAt,
        LicensesLastSyncSuccessAt = customer.LicensesLastSyncSuccessAt,
        LicensesLastSyncStatus = customer.LicensesLastSyncStatus,
        LicensesLastSyncError = customer.LicensesLastSyncError,
        LicensesCommerceMode = customer.LicensesCommerceMode
    };

    private sealed class SyncSummary
    {
        public Guid CustomerId { get; init; }
        public DateTimeOffset? LastSyncedAt { get; set; }
        public DateTimeOffset? LastFailedAt { get; set; }
        public int DeviceCount { get; init; }
        public int SyncEligibleDeviceCount { get; init; }
    }
}

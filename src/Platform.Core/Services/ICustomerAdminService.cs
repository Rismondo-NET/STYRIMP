using Platform.Core.Models;

namespace Platform.Core.Services;

public interface ICustomerAdminService
{
    Task<IReadOnlyCollection<CustomerListItem>> ListCustomersAsync(CancellationToken cancellationToken = default);
    Task<CustomerListItem?> SelectedCustomerAsync(Guid? id, CancellationToken cancellationToken);
    Task<CustomerDetail?> GetCustomerAsync(Guid customerId, CancellationToken cancellationToken = default);
    Task<CustomerSummary?> SuspendCustomerAsync(Guid customerId, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<CustomerSummary?> ReactivateCustomerAsync(Guid customerId, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<CustomerSummary?> SetAutopilotPartnerCenterSyncEnabledAsync(Guid customerId, bool enabled, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<CustomerSummary?> UpdateAllowedModulesAsync(Guid customerId, IReadOnlyCollection<string> allowedModules,
        AuthenticatedUserContext actor, CancellationToken cancellationToken = default, string[]? originalAllowedModules = null);
    Task<CustomerSummary?> UpdateLicensesSettingsAsync(Guid customerId, bool? syncEnabled, string? commerceMode, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
    Task<CustomerProvisionedUser?> ChangeCustomerUserRoleAsync(Guid customerId, Guid userId, string role, AuthenticatedUserContext actor, CancellationToken cancellationToken = default);
}

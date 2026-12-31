using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;
using Platform.Core.Modules.M365;

namespace Platform.API.Services;

internal sealed record PreviewCheck(string Code, string Status, string Message);

// Only the explanations belong in the drawer. Never serialize the directory snapshot or its identifiers.
internal sealed record ChangeRequestPreview(string Impact, List<PreviewCheck> Checks, string ManualStep, DateTimeOffset? SyncedAt)
{
    internal static async Task<ChangeRequestPreview> BuildAsync(PlatformDbContext db, Customer customer, ChangeRequest row,
        IM365Provider? provider, CancellationToken token)
    {
        var checks = new List<PreviewCheck>();
        DateTimeOffset? syncedAt = null;
        if (row.Kind is "assign_license" or "remove_license")
        {
            var product = (await LicenseCommerceService.ChangeProductsAsync(db, customer.Id, token))
                .SingleOrDefault(p => p.ProductId == row.ProductId);
            syncedAt = product?.SyncedAt;
            if (customer.LicensesLastSyncStatus == "failed")
                checks.Add(new("subscription", "unknown", "The last license sync failed. Retry the sync or check the subscription in Partner Center."));
            else if (product == null)
                checks.Add(new("subscription", "unknown", "No usable seat count for this product. Sync licenses and check the subscription."));
            else if (customer.LicensesLastSyncStatus != "success" || customer.LicensesLastSyncSuccessAt != product.SyncedAt ||
                !RenewalWorkflow.Fresh(product.SyncedAt, DateTimeOffset.UtcNow))
                checks.Add(new("subscription", "unknown", "The saved inventory may be out of date. Sync licenses and check again."));
            else
                checks.Add(new("subscription", "passed", $"The saved inventory shows {product.OwnedSeats} purchased {(product.OwnedSeats == 1 ? "seat" : "seats")} on active subscriptions."));

            // Partner Center product:sku does not establish a Microsoft 365 SKU or a direct assignment.
            if (row.Kind == "remove_license")
            {
                checks.Add(new("assignment", "unknown", "Verify that the user has this license directly and check for group assignments."));
                return new("The user could lose access to services and data. Removing the license would leave the purchased quantity unchanged.",
                    checks, "Review mailbox and file access with the customer before removing the license.", syncedAt);
            }
        }

        var snapshot = provider == null ? null : await ReadAsync(db, customer, row, provider, token);
        var fault = snapshot?.Refusals.FirstOrDefault(r => r.Code is "tenant_mismatch" or "read_unusable" or
            "provider_timeout" or "provider_throttled" or "provider_forbidden" or "consent_missing" or "tenant_invalid");
        if (fault != null)
        {
            checks.Add(new("directory", "unknown", fault.Message));
            snapshot = null;
        }

        // A missing refusal is never proof of success. Require the corresponding positive evidence too.
        string? Fact(string key) => snapshot?.Facts.GetValueOrDefault(key);
        void Check(string code, bool passed, string success, string manual, params string[] failures)
        {
            var refusal = snapshot?.Refusals.FirstOrDefault(r => failures.Contains(r.Code));
            checks.Add(refusal != null ? new(code, "failed", refusal.Message) :
                passed ? new(code, "passed", success) : new(code, "unknown", manual));
        }

        if (row.Kind == "create_user")
        {
            checks.Add(AccountRequestPolicy.Reserved(row.SubjectAddress)
                ? new("reserved", "failed", "This name is reserved. Choose another address.")
                : new("reserved", "passed", "The name before @ is outside STYRIMP’s reserved list."));
            Check("domain", Fact("domain_verified") == "yes", "The customer has verified this domain.",
                "Verify that the domain belongs to this customer and accepts the address.", "domain_not_verified");
            Check("address", Fact("address_use") == "Free", "The address is unused.",
                "Check for the address on users, groups, contacts and aliases.", "address_in_use");
            return new("The new account would have no license. The person could sign in after receiving the initial password.",
                checks, "Arrange a secure password handover separately. Keep passwords out of the request.", null);
        }

        Check("account", Fact("account_enabled") == "yes", "The account exists and sign-in is enabled.",
            "Confirm that the account exists in this tenant and sign-in is enabled.", "user_not_found", "already_disabled", "account_disabled");
        if (row.Kind == "disable_user")
        {
            Check("cloud", Fact("synced") == "no", "The account is managed in the cloud.",
                "Check whether an on-premises directory manages the account.", "synced_from_onprem");
            Check("roles", Fact("roles") == "[]" && Fact("role_groups") == "[]", "No direct directory roles or role-assignable groups.",
                "Check directory roles and membership of groups that can grant roles.", "has_directory_role", "in_role_assignable_group");
            Check("author", Fact("author_is_target") == "no", "The request is for someone other than its author.",
                "Confirm that the person who sent the request would keep access.", "author_is_target");
            Check("administrator", Fact("last_administrator") == "no", "The account is not the last approved STYRIMP administrator.",
                "Verify that another approved STYRIMP administrator would retain access.", "last_administrator");
            return new("New sign-ins would stop. Open sessions may continue for a while. The mailbox, files and licenses would stay in place.",
                checks, "Confirm with the customer that this is neither an emergency account nor a partner account.", null);
        }

        Check("member", Fact("user_type") == "Member", "The user is a directory member.",
            "Verify that the user is a member of this directory.", "user_is_guest");
        Check("location", Fact("usage_location") is { Length: 2 }, "The user has a usage location.",
            "Check the user’s usage location in Microsoft 365.", "usage_location_missing");
        checks.Add(new("assignment", "unknown", "Check whether the user already has this license directly or through a group."));
        checks.Add(new("free_seat", "unknown", "Check that this license is active and has a free seat. Purchased seats include seats already in use."));
        return new("The user would receive one existing license. The purchased quantity would stay the same.",
            checks, "Match the product in Microsoft 365 and confirm the account is eligible. Do not buy seats.", syncedAt);
    }

    private static async Task<M365PreviewSnapshot?> ReadAsync(PlatformDbContext db, Customer customer, ChangeRequest row,
        IM365Provider provider, CancellationToken token)
    {
        if (!Guid.TryParse(customer.TenantId, out var tenant) || tenant == Guid.Empty ||
            (await db.Customers.Where(c => c.Id != customer.Id).Select(c => c.TenantId).ToListAsync(token))
                .Any(id => Guid.TryParse(id, out var other) && other == tenant)) return null;

        Guid? author = null;
        Guid[]? admins = null;
        if (row.Kind == "disable_user")
        {
            author = await db.CustomerIdentities.Where(i => i.CustomerId == customer.Id && i.TenantId == tenant &&
                i.UserId == row.CreatedByUserId && db.Users.Any(u => u.Id == i.UserId && u.CustomerId == customer.Id &&
                    u.HomeTenantId == tenant.ToString() && u.EntraOid == i.ObjectId.ToString()))
                .Select(i => (Guid?)i.ObjectId).SingleOrDefaultAsync(token);
            admins = await db.CustomerIdentities.Where(i => i.CustomerId == customer.Id && i.TenantId == tenant &&
                i.Status == IdentityState.Approved && i.Role == CustomerRoles.Admin).Select(i => i.ObjectId).ToArrayAsync(token);
        }
        return await new M365PreviewService(provider).PreviewAsync(new(customer.Id, customer.TenantId, row.Kind,
            row.SubjectAddress, AuthorObjectId: author, ApprovedAdminObjectIds: admins, DisplayName: row.SubjectName), token);
    }
}

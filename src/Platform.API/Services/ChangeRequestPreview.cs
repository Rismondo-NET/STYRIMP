using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.CustomerIdentity;
using Platform.Core.Modules.Customers;

namespace Platform.API.Services;

internal static class ChangeRequestPreview
{
    internal sealed record Seats(string Inventory, long? PurchasedSeats = null, DateTimeOffset? SyncedAt = null);
    internal sealed record Matches(bool MatchesAuthor, string? Administrator,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AuthorAddressMissing = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AdministratorAddressMissing = false);

    internal static async Task<Seats> SeatsAsync(PlatformDbContext db, Customer customer, ChangeRequest row, CancellationToken token)
    {
        if (customer.LicensesLastSyncStatus == "failed") return new("failed");
        if (customer.LicensesLastSyncSuccessAt is not { } sync) return new("missing");
        if (customer.LicensesLastSyncStatus != "success" || !RenewalWorkflow.Fresh(sync, DateTimeOffset.UtcNow))
            return new("stale");

        var product = (await LicenseCommerceService.ChangeProductsAsync(db, customer.Id, token))
            .SingleOrDefault(p => p.ProductId == row.ProductId);
        if (product == null) return new("missing");
        if (product.SyncedAt != sync || product.MixedSyncTimes) return new("stale");
        return new("current", product.OwnedSeats, sync);
    }

    internal static async Task<Matches> MatchesAsync(PlatformDbContext db, Customer customer, ChangeRequest row, CancellationToken token)
    {
        // Scope by the stored identity before comparing addresses. An address match is only a warning.
        if (!Guid.TryParse(customer.TenantId, out var tenant) || tenant == Guid.Empty) return new(false, null);
        var people = await (from i in db.CustomerIdentities
                            join u in db.Users on i.UserId equals u.Id
                            where i.CustomerId == customer.Id && i.TenantId == tenant && u.CustomerId == customer.Id &&
                                u.HomeTenantId == tenant.ToString() && u.EntraOid == i.ObjectId.ToString() &&
                                (u.Id == row.CreatedByUserId || i.Status == IdentityState.Approved && i.Role == CustomerRoles.Admin)
                            select new
                            {
                                Author = u.Id == row.CreatedByUserId,
                                Administrator = i.Status == IdentityState.Approved && i.Role == CustomerRoles.Admin,
                                i.Email, u.ContactEmail, UserEmail = u.Email
                            }).ToListAsync(token);
        bool Match(string? address) => string.Equals(address?.Trim(), row.SubjectAddress, StringComparison.OrdinalIgnoreCase);
        var matches = people.Where(p => Match(p.Email) || Match(p.ContactEmail) || Match(p.UserEmail)).ToArray();
        var missing = people.Where(p => string.IsNullOrWhiteSpace(p.Email) && string.IsNullOrWhiteSpace(p.ContactEmail)
            && string.IsNullOrWhiteSpace(p.UserEmail)).ToArray();
        return new(matches.Any(p => p.Author), !matches.Any(p => p.Administrator) ? null :
            people.Count(p => p.Administrator) == 1 ? "last" : "oneOfMany",
            missing.Any(p => p.Author), missing.Any(p => p.Administrator));
    }
}

using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Services;

namespace Platform.Core.Modules.Customers;

public sealed partial class LicenseCommerceService(
    PlatformDbContext dbContext,
    Lazy<IPartnerCenterAdapter> partnerCenterAdapter,
    IAuditService auditService,
    AzureInventoryService azureInventory,
    ILicenseOfferChecker offerChecker,
    InventoryRefresh refresh,
    Microsoft.Extensions.Logging.ILogger<LicenseCommerceService> logger,
    TimeProvider? clock = null) : ILicenseCommerceService
{
    public async Task<IReadOnlyCollection<LicenseSubscriptionSummaryItem>> ListSubscriptionsAsync(Guid customerId, bool canOpenAzure, bool staff, CancellationToken cancellationToken = default)
    {
        var rows = await LicenseRequestPolicy.VisibleSubscriptions(dbContext.LicenseSubscriptions, canOpenAzure)
            .AsNoTracking()
            .Where(item => item.CustomerId == customerId)
            .OrderByDescending(item => item.LastSeenAt)
            .ThenBy(item => item.FriendlyName)
            .ToListAsync(cancellationToken);
        return await SubscriptionSummariesAsync(customerId, rows, cancellationToken, staff);
    }

    private IQueryable<LicenseCommerceAction> OpenLicenseRequests(Guid customerId) =>
        LicenseRequestPolicy.AzureRequests(dbContext.LicenseCommerceActions, false).Where(a =>
            a.CustomerId == customerId && a.PartnerCenterSubscriptionId != null &&
            a.Status != "executed" && a.Status != "cancelled" && a.Status != "rejected" && a.Status != "failed");

    private const string CustomerRenewalIssue = "Ask your partner to check this subscription.";

    private async Task<LicenseSubscriptionSummaryItem[]> SubscriptionSummariesAsync(Guid customerId,
        IEnumerable<LicenseSubscription> items, CancellationToken token, bool staff, bool planner = false)
    {
        planner = staff && planner;
        var customer = await dbContext.Customers.Where(c => c.Id == customerId)
            .Select(c => new { c.Status, c.PartnerCenterId, c.TenantId, c.LicensesLastSyncSuccessAt, c.LicensesCommerceMode }).SingleAsync(token);
        var open = (await OpenLicenseRequests(customerId).Select(a => new { a.PartnerCenterSubscriptionId, a.Id, a.CreatedAt })
            .ToListAsync(token)).ToLookup(a => a.PartnerCenterSubscriptionId!, PartnerCenterAdapter.SubscriptionIdComparer.Instance);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var history = planner ? await LastMonthAsync(customerId, now, token) : null;
        return items.Select(item =>
        {
            var requests = open[item.PartnerCenterSubscriptionId];
            var option = RenewalWorkflow.Option(item, customer.LicensesLastSyncSuccessAt, now, requests.Any(), customer.LicensesCommerceMode);
            RenewalPlan? plan = null;
            if (planner || option.Possible || option.CancellationPossible)
            {
                var (stale, issue) = CheckRenewal(item, customer.LicensesLastSyncSuccessAt, now, customer.PartnerCenterId, customer.TenantId);
                var active = customer.Status == "active";
                if (!active) issue = requests.Any() ? "Open request · Customer suspended" : "Requests are unavailable for a suspended customer.";
                if (issue != null && (option.Possible || option.CancellationPossible))
                    option = new(false, option.Date, staff ? issue : CustomerRenewalIssue);
                if (planner)
                    plan = new(history?.GetValueOrDefault(item.PartnerCenterSubscriptionId),
                        active ? requests.MaxBy(a => (a.CreatedAt, a.Id))?.Id : null, stale, issue, customer.LicensesLastSyncSuccessAt);
            }
            return SubscriptionSummary(item, option, plan, staff ? EndOfTermStored.Read(item).View(item, now) : null);
        }).ToArray();
    }

    private static LicenseSubscriptionSummaryItem SubscriptionSummary(LicenseSubscription item, RenewalOption option, RenewalPlan? plan,
        EndOfTermView? endOfTerm)
    {
        var dates = SubscriptionDates.Read(item.RawPayload, item.CommitmentEndAt);
        return new LicenseSubscriptionSummaryItem
        {
            RenewalPlan = plan,
            EndOfTerm = endOfTerm,
            RenewalRequest = option,
            TermEnd = dates.TermEnd,
            NoEndDate = dates.NoEndDate,
            CancellationAllowedUntilDate = dates.CancellationAllowedUntilDate,
            Id = item.Id,
            PartnerCenterSubscriptionId = item.PartnerCenterSubscriptionId,
            FriendlyName = item.FriendlyName,
            SkuPartNumber = item.SkuPartNumber,
            OfferId = item.OfferId,
            Quantity = item.Quantity,
            Status = item.Status,
            TermDuration = item.TermDuration,
            BillingCycle = item.BillingCycle,
            AutoRenewEnabled = item.AutoRenewEnabled,
            IsAzurePlan = item.IsAzurePlan,
            IsUsageBased = LicenseRequestPolicy.IsUsageBased(item),
            LastSeenAt = item.LastSeenAt
        };
    }

    public async Task<CustomerLicenseSubscriptionsSummary> SyncSubscriptionsAsync(Guid customerId, AuthenticatedUserContext? actor, CancellationToken cancellationToken = default, string trigger = "scheduled")
    {
        using var writer = actor != null ? await refresh.LockAsync(customerId, false, true, cancellationToken) : null;
        var customer = await dbContext.Customers.SingleOrDefaultAsync(item => item.Id == customerId, cancellationToken)
            ?? throw new KeyNotFoundException();
        if (actor != null) trigger = "manual";
        var scheduled = trigger == "scheduled";
        bool Eligible() => customer.Status == "active" && (actor != null || (customer.LicensesSyncEnabled && customer.AllowedModules.Contains("licenses")));

        // Recheck each customer when its turn arrives, and again under the lock before storing a result.
        if (!Eligible()) return new CustomerLicenseSubscriptionsSummary { Outcome = "disabled" };
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % 10)); // Use PostgreSQL precision in the request metadata too.
        // An attempt dated further ahead than clocks drift did not start after this one and must not block it.
        bool StartedLater() => customer.LicensesLastSyncAttemptAt > now &&
            customer.LicensesLastSyncAttemptAt <= DateTimeOffset.UtcNow.AddMinutes(5);

        IReadOnlyCollection<PartnerCenterSubscriptionResult> subscriptions;
        HashSet<string> returnedIds;
        try
        {
            subscriptions = await partnerCenterAdapter.Value.GetSubscriptionsAsync(customer.PartnerCenterId, cancellationToken);
            returnedIds = PartnerCenterAdapter.SubscriptionIds(subscriptions);
        }
        catch (Exception ex) when (PartnerCenterFailure.Is(ex, cancellationToken))
        {
            refresh.Record(customerId, false, false, ex);
            await using var failure = await LockCustomerAsync(customer, cancellationToken);
            if (!Eligible() || StartedLater())
            {
                throw;
            }

            customer.LicensesLastSyncAttemptAt = now;
            customer.LicensesLastSyncStatus = "failed";
            customer.LicensesLastSyncError = "Partner Center could not be read. The stored subscriptions can be out of date.";
            customer.UpdatedAt = now;
            if (!await InventoryRefresh.ShouldAuditAsync(dbContext, customerId, "licenses.sync", false, false, trigger, cancellationToken))
                await dbContext.SaveChangesAsync(cancellationToken);
            else await auditService.WriteAsync(customer.Id, actor?.UserId, "licenses.sync.failed", "customer", customer.Id, "failed", new
            {
                scheduled, trigger, message = customer.LicensesLastSyncError
            }, cancellationToken);
            await failure.CommitAsync(cancellationToken);

            throw;
        }

        var readAt = (clock ?? TimeProvider.System).GetUtcNow();
        await using var transaction = await LockCustomerAsync(customer, cancellationToken);
        if (!Eligible()) return new CustomerLicenseSubscriptionsSummary { Outcome = "disabled" };
        if (StartedLater())
        {
            // A sync that started later has finished. This answer is older and must not replace it.
            if (actor != null) await auditService.WriteAsync(customer.Id, actor.UserId, "licenses.sync.skipped", "customer", customer.Id, "success", new
            {
                reason = "superseded",
                message = "A newer license sync finished first."
            }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return await BuildSummaryAsync(customerId, "superseded", cancellationToken);
        }

        customer.LicensesLastSyncAttemptAt = now;
        // Two stored spellings of one GUID can exist from an earlier version. The one seen last continues.
        var rows = await dbContext.LicenseSubscriptions
            .Where(item => item.CustomerId == customerId)
            .OrderBy(item => item.LastSeenAt).ThenBy(item => item.Id).ToListAsync(cancellationToken);
        var existing = new Dictionary<string, LicenseSubscription>(PartnerCenterAdapter.SubscriptionIdComparer.Instance);
        foreach (var row in rows) existing[row.PartnerCenterSubscriptionId] = row;

        foreach (var stored in rows.Where(item => item.CommitmentEndAt == null))
            stored.CommitmentEndAt = SubscriptionDates.StoredEnd(stored.RawPayload);

        var changed = false;
        foreach (var remote in subscriptions)
        {
            if (!existing.TryGetValue(remote.Id, out var entity))
            {
                changed = true;
                entity = new LicenseSubscription
                {
                    Id = Guid.NewGuid(),
                    CustomerId = customerId,
                    PartnerCenterSubscriptionId = remote.Id,
                    CreatedAt = now
                };
                dbContext.LicenseSubscriptions.Add(entity);
                existing[remote.Id] = entity;
            }

            var end = SubscriptionDates.StoredEnd(remote.RawPayload, entity.CommitmentEndAt);
            changed |= entity.FriendlyName != remote.FriendlyName || entity.Quantity != remote.Quantity ||
                entity.Status != remote.Status || entity.TermDuration != remote.TermDuration ||
                entity.BillingCycle != remote.BillingCycle || entity.AutoRenewEnabled != remote.AutoRenewEnabled ||
                entity.CommitmentEndAt != end || entity.SkuId != remote.SkuId || entity.OfferId != remote.OfferId || entity.SkuPartNumber != remote.SkuPartNumber || entity.IsAzurePlan != remote.IsAzurePlan;
            entity.SkuId = remote.SkuId;
            entity.SkuPartNumber = remote.SkuPartNumber;
            entity.OfferId = remote.OfferId;
            entity.FriendlyName = remote.FriendlyName;
            entity.Quantity = remote.Quantity;
            entity.Status = remote.Status;
            entity.TermDuration = remote.TermDuration;
            entity.BillingCycle = remote.BillingCycle;
            entity.AutoRenewEnabled = remote.AutoRenewEnabled;
            entity.IsAzurePlan = remote.IsAzurePlan;
            entity.CommitmentEndAt = end;
            entity.RawPayload = remote.RawPayload;
            entity.LastSeenAt = now;
            entity.UpdatedAt = now;
        }

        // The answer is complete, so a stored subscription that is not in it is no longer current.
        var missing = rows
            .Where(item => (existing[item.PartnerCenterSubscriptionId] != item || !returnedIds.Contains(item.PartnerCenterSubscriptionId)) &&
                !LicenseRequestPolicy.IsNoLongerListed(item.Status))
            .ToArray();
        foreach (var entity in missing)
        {
            entity.Status = LicenseRequestPolicy.NotReturnedStatus;
            entity.UpdatedAt = now;
        }

        var previousSync = customer.LicensesLastSyncSuccessAt;
        customer.LicensesLastSyncSuccessAt = now;
        customer.LicensesLastSyncStatus = "success";
        var previousNote = customer.LicensesLastSyncError;
        customer.LicensesLastSyncError = null;
        customer.UpdatedAt = now;
        // Attach the first reading of the month to the existing sync event instead of auditing every refresh.
        var firstSeatRead = await RecordSeatsAsync(customer, readAt, subscriptions.Select(s => existing[s.Id]), transaction, cancellationToken);
        if (!firstSeatRead && previousNote == customer.LicensesLastSyncError && !await InventoryRefresh.ShouldAuditAsync(dbContext, customerId, "licenses.sync", true, changed || missing.Length > 0, trigger, cancellationToken))
            await dbContext.SaveChangesAsync(cancellationToken);
        else await auditService.WriteAsync(customer.Id, actor?.UserId, "licenses.sync.completed", "customer", customer.Id, "success", new
        {
            scheduled, trigger, subscriptionCount = subscriptions.Count,
            firstSeatRead, seatHistoryNote = customer.LicensesLastSyncError,
            notReturnedCount = missing.Length,
            azurePlanCount = subscriptions.Count(item => item.IsAzurePlan)
        }, cancellationToken);
        await RecordChangesAsync(customer, rows, previousSync, now, transaction, cancellationToken);
        // The customer lock excludes concurrent renewal decisions. Capture drift even if the
        // next successful inventory returns to the original values before the hourly job.
        var renewals = await RenewalWorkflow.Open(dbContext).Where(a => a.CustomerId == customerId && a.RenewalReviewAt == null)
            .ToListAsync(cancellationToken);
        foreach (var action in renewals)
        {
            existing.TryGetValue(action.PartnerCenterSubscriptionId!, out var item);
            await RenewalWorkflow.ReviewAsync(action, RenewalWorkflow.Difference(action, item, now, now), now, auditService, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);

        refresh.Record(customerId, false, true);
        return await BuildSummaryAsync(customerId, "synced", cancellationToken);
    }

    /// <summary>Lets one sync at a time store its result for a customer, and reads what the others have stored.</summary>
    private async Task<IDbContextTransaction> LockCustomerAsync(Customer customer, CancellationToken cancellationToken)
    {
        var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await dbContext.Database.ExecuteSqlAsync($"SELECT 1 FROM customers WHERE id = {customer.Id} FOR NO KEY UPDATE", cancellationToken);
            await dbContext.Entry(customer).ReloadAsync(cancellationToken);
            return transaction;
        }
        catch
        {
            // The scheduled sync reuses this context for the next customer.
            await transaction.DisposeAsync();
            throw;
        }
    }

    public async Task<IReadOnlyCollection<LicenseCatalogProductSummary>> ListCatalogProductsAsync(
        string country,
        string targetView,
        string? targetSegment = null,
        string? search = null,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        var normalizedCountry = NormalizeCountry(country);
        var normalizedTargetView = NormalizeCatalogValue(targetView, "targetView");
        var normalizedTargetSegment = string.IsNullOrWhiteSpace(targetSegment) ? null : NormalizeCatalogValue(targetSegment, "targetSegment");
        var safeTake = Math.Clamp(take, 1, 100);

        var products = await partnerCenterAdapter.Value.GetCatalogProductsAsync(normalizedCountry, normalizedTargetView, normalizedTargetSegment, cancellationToken);
        var query = products.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var needle = search.Trim();
            query = query.Where(item =>
                item.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || (item.Title?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                || (item.ProductTypeId?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        return query
            .OrderBy(item => item.Title ?? item.Id, StringComparer.OrdinalIgnoreCase)
            .Take(safeTake)
            .Select(item => new LicenseCatalogProductSummary
            {
                Id = item.Id,
                Title = item.Title,
                ProductTypeId = item.ProductTypeId,
                ProductTypeDisplayName = item.ProductTypeDisplayName,
                PublisherName = item.PublisherName
            })
            .ToList();
    }

    public async Task<IReadOnlyCollection<LicenseCatalogSkuSummary>> ListCatalogSkusAsync(string productId, string country, CancellationToken cancellationToken = default)
    {
        var normalizedProductId = NormalizeCatalogValue(productId, "productId");
        var normalizedCountry = NormalizeCountry(country);
        var skus = await partnerCenterAdapter.Value.GetCatalogSkusAsync(normalizedProductId, normalizedCountry, cancellationToken);

        return skus
            .OrderBy(item => item.Title ?? item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(item => new LicenseCatalogSkuSummary
            {
                Id = item.Id,
                ProductId = string.IsNullOrWhiteSpace(item.ProductId) ? normalizedProductId : item.ProductId,
                Title = item.Title,
                MinimumQuantity = item.MinimumQuantity,
                MaximumQuantity = item.MaximumQuantity
            })
            .ToList();
    }

    public async Task<IReadOnlyCollection<LicenseCatalogAvailabilitySummary>> ListCatalogAvailabilitiesAsync(string productId, string skuId, string country, CancellationToken cancellationToken = default)
    {
        var normalizedProductId = NormalizeCatalogValue(productId, "productId");
        var normalizedSkuId = NormalizeCatalogValue(skuId, "skuId");
        var normalizedCountry = NormalizeCountry(country);
        var availabilities = await partnerCenterAdapter.Value.GetCatalogAvailabilitiesAsync(normalizedProductId, normalizedSkuId, normalizedCountry, cancellationToken);

        return availabilities
            .OrderByDescending(item => item.IsPurchasable ?? false)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(item => new LicenseCatalogAvailabilitySummary
            {
                Id = item.Id,
                ProductId = item.ProductId,
                SkuId = item.SkuId,
                CatalogItemId = item.CatalogItemId,
                Segment = item.Segment,
                Country = item.Country,
                CurrencyCode = item.CurrencyCode,
                IsPurchasable = item.IsPurchasable,
                IsRenewable = item.IsRenewable,
                Terms = item.Terms.Select(term => new LicenseCatalogTermSummary
                {
                    Id = term.Id,
                    Duration = term.Duration,
                    BillingCycle = term.BillingCycle,
                    Description = term.Description
                }).ToList()
            })
            .ToList();
    }

    public async Task<LicenseSubscriptionsExportResult> ExportSubscriptionsCsvAsync(AuthenticatedUserContext actor, Guid? customerId, string? status, string? search, string? renewal, CancellationToken cancellationToken = default)
    {
        var fileScope = "all-customers";
        if (customerId is Guid id)
        {
            var name = await dbContext.Customers.Where(c => c.Id == id).Select(c => c.Name).SingleOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException();
            var slug = new string(name.Take(80).Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
            fileScope = slug.Length > 0 ? slug : id.ToString("N");
        }

        var rows = await dbContext.LicenseSubscriptions
            .AsNoTracking()
            .Where(s => customerId == null || s.CustomerId == customerId)
            .Join(
                dbContext.Customers.AsNoTracking(),
                subscription => subscription.CustomerId,
                customer => customer.Id,
                (subscription, customer) => new
                {
                    CustomerId = customer.Id,
                    CustomerName = customer.Name,
                    customer.TenantId,
                    subscription.PartnerCenterSubscriptionId,
                    subscription.FriendlyName,
                    subscription.Quantity,
                    subscription.Status,
                    subscription.BillingCycle,
                    subscription.TermDuration,
                    subscription.AutoRenewEnabled,
                    subscription.CommitmentEndAt, subscription.RawPayload,
                    subscription.SkuPartNumber,
                    subscription.OfferId,
                    subscription.IsAzurePlan,
                    subscription.LastSeenAt,
                    Synced = customer.LicensesLastSyncSuccessAt
                })
            .OrderBy(item => item.CustomerName)
            .ThenBy(item => item.FriendlyName)
            .ToListAsync(cancellationToken);

        var builder = new StringBuilder();
        builder.AppendLine("customer_name,tenant_id,subscription_id,product_offer_name,quantity,status,billing_cycle,term_duration,auto_renew,commitment_end_date,is_azure_plan,last_synced,cancellation_allowed_until_date");

        var needle = search?.Trim();
        var exportedAt = DateTimeOffset.UtcNow;
        var today = SubscriptionDates.LocalDate(exportedAt);
        var exported = 0;
        var customers = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (status is "deleted" ? !LicenseRequestPolicy.IsNoLongerListed(row.Status)
                : status is "active" or "suspended" && !string.Equals(row.Status?.Trim(), status, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(needle) &&
                !$"{row.FriendlyName} {row.SkuPartNumber} {row.OfferId}".Contains(needle, StringComparison.OrdinalIgnoreCase))
                continue;
            // Only active subscriptions that the last complete sync saw, of a customer whose sync is recent, have a window that can be read as
            // open. The same rule as the list and Overview, and the dates of anything else are not read.
            if (renewal == ReturnWindows.Filter && (!ReturnWindows.Counts(row.Status) || !ReturnWindows.Fresh(row.Synced, exportedAt) || row.LastSeenAt != row.Synced))
                continue;
            var dates = SubscriptionDates.Read(row.RawPayload, row.CommitmentEndAt);
            if (renewal == ReturnWindows.Filter)
            {
                if (!ReturnWindows.IsOpen(dates.CancellationAllowedUntilDate, exportedAt)) continue;
            }
            else if (renewal != null && (row.IsAzurePlan || !string.Equals(row.Status?.Trim(), "active", StringComparison.OrdinalIgnoreCase) ||
                !dates.Matches(renewal, row.AutoRenewEnabled, row.TermDuration, today))) continue;
            customers.Add(row.CustomerId);
            exported++;
            builder.Append(EscapeCsv(row.CustomerName)).Append(',')
                .Append(EscapeCsv(row.TenantId)).Append(',')
                .Append(EscapeCsv(row.PartnerCenterSubscriptionId)).Append(',')
                .Append(EscapeCsv(row.FriendlyName)).Append(',')
                .Append(row.Quantity?.ToString() ?? string.Empty).Append(',')
                .Append(EscapeCsv(row.Status)).Append(',')
                .Append(EscapeCsv(row.BillingCycle)).Append(',')
                .Append(EscapeCsv(row.TermDuration)).Append(',')
                .Append(EscapeCsv(row.AutoRenewEnabled.HasValue ? (row.AutoRenewEnabled.Value ? "Yes" : "No") : null)).Append(',')
                .Append(dates.TermEnd?.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                .Append(row.IsAzurePlan ? "Yes" : "No").Append(',')
                .Append(row.LastSeenAt.ToString("O")).Append(',')
                .Append(dates.CancellationAllowedUntilDate?.UtcDateTime.ToString("O"))
                .AppendLine();
        }

        await auditService.WriteAsync(customerId, actor.UserId, "licenses.exported", "license_subscription", null, "success", new
        {
            customerCount = customers.Count,
            subscriptionCount = exported
        }, cancellationToken);

        return new LicenseSubscriptionsExportResult
        {
            FileName = $"licenses-{fileScope}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.csv",
            Content = Encoding.UTF8.GetBytes(builder.ToString())
        };
    }

    private static string NormalizeCountry(string country)
    {
        var normalized = (country ?? string.Empty).Trim().ToUpperInvariant();
        if (normalized.Length != 2 || normalized.Any(ch => ch < 'A' || ch > 'Z'))
        {
            throw new InvalidOperationException("Catalog country must be a two-letter ISO country code.");
        }

        return normalized;
    }

    private static string NormalizeCatalogValue(string value, string fieldName)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > 80 || normalized.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')))
        {
            throw new InvalidOperationException($"Catalog {fieldName} is invalid.");
        }

        return normalized;
    }

    public static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // CSV quoting alone does not stop spreadsheets from evaluating formulas.
        var first = value.AsSpan().TrimStart();
        if (value[0] is '\t' or '\r' or '\n' || (!first.IsEmpty && first[0] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠'))
            value = "'" + value;

        if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\n') && !value.Contains('\r'))
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private async Task<CustomerLicenseSubscriptionsSummary> BuildSummaryAsync(Guid customerId, string outcome, CancellationToken cancellationToken)
    {
        var items = await dbContext.LicenseSubscriptions
            .AsNoTracking()
            .Where(item => item.CustomerId == customerId)
            .ToListAsync(cancellationToken);

        var current = items.Where(item => !LicenseRequestPolicy.IsNoLongerListed(item.Status)).ToArray();

        return new CustomerLicenseSubscriptionsSummary
        {
            Outcome = outcome,
            TotalSubscriptions = current.Length,
            AzurePlanCount = current.Count(item => item.IsAzurePlan),
            LastSeenAt = items.Count == 0 ? null : items.Max(item => item.LastSeenAt)
        };
    }
}

using System.Data;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Models;

namespace Platform.Core.Modules.Customers;

public sealed record RequestScope(Guid CustomerId, bool AdminRoute, bool Partner, bool Licenses, bool Azure, bool AzureOnly);
public sealed record RequestFilter(string Status, string Type, string Search, string Sort, bool Descending, RequestScope? Scope);
public sealed record RequestPosition(Guid Id, string Key);
public sealed record RequestPage(LicenseCommerceActionSummary[] Items, Dictionary<string, int> Counts,
    RequestPosition? Next, LicenseCommerceActionSummary? Linked, string[] Types, bool HasActions, RequestStanding Standing);
/// <summary>Open requests without search and type filter, for the page header.</summary>
public sealed record RequestStanding(int Waiting, int Approved);

public sealed partial class LicenseCommerceService
{
    private sealed record IndexRow(Guid Id, string Category, string SortKey, bool Own);
    private const int PageSize = 50;
    public const int RequestExportLimit = 10000;
    public static readonly IReadOnlyList<string> RequestColumns = ["request", "customer", "status", "quantity", "creator", "updated", "created", "actions", "renewalDate"];

    // Only the ordered keys cross the database boundary before the page is known.
    // Fixed-width UTC and shifted integer keys keep chronological and signed numeric order.
    private IQueryable<IndexRow> RequestIndex(AuthenticatedUserContext actor, RequestFilter filter)
    {
        if (!LicenseRequestPolicy.IsAdmin(actor) && (filter.Scope is not { AdminRoute: false } scope || actor.Customer?.Id != scope.CustomerId))
            throw new LicenseRequestRejectedException("Only a partner administrator can view all requests.", true);
        var index = dbContext.Database.SqlQuery<IndexRow>($"""
            SELECT id AS "Id", category AS "Category", created_by_user_id IS NOT DISTINCT FROM {actor.UserId} AS "Own",
                CASE {filter.Sort}
                  WHEN 'customer' THEN lower(customer)
                  WHEN 'request' THEN lower(title)
                  WHEN 'creator' THEN lower(creator)
                  WHEN 'quantity' THEN lpad((coalesce(requested_quantity, requested_seat_delta, -2147483648)::bigint + 2147483648)::text, 10, '0')
                  WHEN 'renewalDate' THEN coalesce(to_char(renewal_date, 'YYYYMMDD'), '')
                  WHEN 'created' THEN to_char(created_at AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISSUS')
                  WHEN 'updated' THEN to_char(updated_at AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISSUS')
                  ELSE CASE category WHEN 'approved' THEN {(actor.IsPartnerUser ? "Approved, to order" : "Awaiting order")} WHEN 'pending_approval' THEN 'Waiting for approval'
                    WHEN 'executed' THEN 'Completed' WHEN 'cancelled' THEN 'Withdrawn' WHEN 'executing' THEN {(actor.IsPartnerUser ? "In progress" : "Awaiting an update")}
                    WHEN 'failed' THEN 'Failed' WHEN 'rejected' THEN 'Rejected' ELSE 'Unknown' END
                END AS "SortKey"
            FROM (
                SELECT a.*, CASE WHEN {filter.Scope == null} THEN c.name END AS customer,
                    CASE WHEN NOT {actor.IsPartnerUser} AND u.id IS NOT NULL AND u.customer_id IS DISTINCT FROM a.customer_id
                         THEN 'Your partner' ELSE coalesce(nullif(u.display_name, ''), nullif(u.email, ''), 'Not recorded') END AS creator,
                    CASE WHEN a.status = ANY({LicenseRequestPolicy.WaitingStates.ToArray()}) THEN 'pending_approval' WHEN a.status = 'renewal_approved' THEN 'approved' ELSE a.status END AS category,
                    CASE WHEN a.action_type = 'azure_plan_create' THEN 'Azure plan'
                         WHEN a.action_type = 'azure_subscription_create' OR a.metadata->>'azureSubscription' = 'true'
                           THEN coalesce(a.target_azure_subscription_name, a.partner_center_subscription_id, 'Azure subscription')
                         ELSE coalesce(nullif(btrim(a.metadata->>'productTitle'), ''), nullif(btrim(s.friendly_name), ''),
                             a.target_sku_id, a.target_offer_id, a.partner_center_subscription_id, 'Subscription') END AS title,
                    CASE a.action_type WHEN 'buy' THEN 'New licenses' WHEN 'change_quantity' THEN 'Change seat count'
                         WHEN 'suspend' THEN 'Suspend subscription' WHEN 'cancel' THEN 'Cancel subscription'
                         WHEN 'reactivate' THEN 'Reactivate subscription' WHEN 'azure_plan_create' THEN 'New Azure plan'
                         WHEN 'azure_subscription_create' THEN 'New Azure subscription' ELSE 'Subscription request' END AS kind
                FROM license_commerce_actions a JOIN customers c ON c.id = a.customer_id AND c.status = 'active'
                LEFT JOIN license_subscriptions s ON s.customer_id = a.customer_id
                    AND s.partner_center_subscription_id = a.partner_center_subscription_id
                    AND ({actor.CanOpenAzure} OR (NOT s.is_azure_plan AND
                        (s.raw_payload IS NULL OR NOT s.raw_payload @> {AzureInventoryService.PlanType}::jsonb)))
                    AND a.action_type IN ('change_quantity', 'suspend', 'reactivate', 'cancel')
                LEFT JOIN users u ON u.id = a.created_by_user_id
                WHERE ({filter.Scope == null} OR a.customer_id = {filter.Scope?.CustomerId ?? Guid.Empty})
                    AND ({filter.Type} = '' OR a.action_type = {filter.Type})
            ) r
            WHERE {filter.Search} = '' OR ({actor.IsPartnerUser} AND id::text = lower({filter.Search}))
                OR strpos(lower(concat_ws(' ', customer, title, kind, creator, partner_center_subscription_id,
                target_offer_id, target_sku_id, confirmation_note, metadata->'decisions'->-1->>'note')), lower({filter.Search})) > 0
            """);
        if (filter.Scope is not { } target) return index;
        if (actor.CanOpenAzure && !target.AzureOnly) return index;
        var visible = ScopedActions(target, actor).Select(a => a.Id);
        return index.Where(r => visible.Contains(r.Id));
    }

    private IQueryable<Entities.LicenseCommerceAction> ScopedActions(RequestScope target, AuthenticatedUserContext actor) =>
        LicenseRequestPolicy.VisibleRequests(dbContext.LicenseCommerceActions, actor.CanOpenAzure, target.AzureOnly)
            .Where(a => a.CustomerId == target.CustomerId);

    private static IQueryable<IndexRow> Ordered(IQueryable<IndexRow> query, RequestFilter filter, RequestPosition? after)
    {
        query = filter.Status switch
        {
            "all" => query,
            "open" => query.Where(r => r.Category == "pending_approval" || r.Category == "approved" || r.Category == "executing"),
            _ => query.Where(r => r.Category == filter.Status)
        };
        if (after != null)
            query = query.Where(r => (filter.Descending ? r.SortKey.CompareTo(after.Key) < 0 : r.SortKey.CompareTo(after.Key) > 0)
                || (r.SortKey == after.Key && r.Id.CompareTo(after.Id) > 0));
        return (filter.Descending ? query.OrderByDescending(r => r.SortKey) : query.OrderBy(r => r.SortKey)).ThenBy(r => r.Id);
    }

    private async Task<Dictionary<Guid, LicenseCommerceActionSummary>> ReadRequestsAsync(AuthenticatedUserContext actor,
        RequestScope? scope, Guid[] ids, CancellationToken token)
    {
        if (scope != null)
        {
            // Apply the same visibility and projection to the linked row, even outside the current filter.
            var scoped = await ReadActionsAsync(scope.CustomerId, actor, scope.AzureOnly, ids, token);
            return scoped.ToDictionary(r => r.Id);
        }
        var rows = await (from action in dbContext.LicenseCommerceActions.AsNoTracking()
                          join customer in dbContext.Customers on action.CustomerId equals customer.Id
                          where customer.Status == "active" && ids.Contains(action.Id)
                          select new
                          {
                              action, customer.Name, customer.LicensesLastSyncSuccessAt, customer.AllowedModules,
                              title = dbContext.LicenseSubscriptions.Where(s => s.CustomerId == action.CustomerId &&
                                  s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId).Select(s => s.FriendlyName).FirstOrDefault(),
                              creator = dbContext.Users.Where(u => u.Id == action.CreatedByUserId)
                                  .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).FirstOrDefault()
                          }).ToListAsync(token);
        var checks = await RequestChecksAsync(rows.Select(r => r.action), actor, token);
        var summaries = rows.ToDictionary(r => r.action.Id, r =>
        {
            var item = ToSummary<PartnerRequestSummary>(r.action, actor, r.creator, r.AllowedModules, r.title,
                !checks.Unconfirmed.Contains(r.action.Id), r.LicensesLastSyncSuccessAt, checks.ConfirmCancellation.Contains(r.action.Id),
                checks.Visible.GetValueOrDefault(r.action.Id));
            item.CustomerName = r.Name;
            return (LicenseCommerceActionSummary)item;
        });
        await AddSeatEvidenceAsync(rows.Select(r => (r.action, summaries[r.action.Id])), actor, token);
        return summaries;
    }

    public async Task<RequestPage> PageRequestsAsync(AuthenticatedUserContext actor, RequestFilter filter,
        RequestPosition? after, Guid? requestId, CancellationToken token)
    {
        var index = RequestIndex(actor, filter);
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var groups = await index.GroupBy(r => r.Category).Select(g => new { g.Key, Count = g.Count(), Own = g.Any(r => r.Own) }).ToListAsync(token);
        var counts = new Dictionary<string, int> { ["all"] = groups.Sum(g => g.Count) };
        foreach (var key in new[] { "pending_approval", "approved", "executed", "rejected", "cancelled", "failed" })
            counts[key] = groups.FirstOrDefault(g => g.Key == key)?.Count ?? 0;
        counts["open"] = counts["pending_approval"] + counts["approved"] + (groups.FirstOrDefault(g => g.Key == "executing")?.Count ?? 0);
        var visible = filter.Scope is { } target ? ScopedActions(target, actor)
            : dbContext.LicenseCommerceActions.Where(a => dbContext.Customers.Any(c => c.Id == a.CustomerId && c.Status == "active"));
        var standing = filter is { Search: "", Type: "" } ? new RequestStanding(counts["pending_approval"], counts["approved"])
            : new(await visible.CountAsync(a => LicenseRequestPolicy.WaitingStates.Contains(a.Status), token),
                await visible.CountAsync(a => a.Status == "approved" || a.Status == "renewal_approved", token));
        // The default action column and type menu must also account for later pages.
        var types = filter.Scope == null ? [] : await ScopedActions(filter.Scope, actor)
            .Select(a => a.ActionType).Distinct().Order().ToArrayAsync(token);
        var waiting = groups.FirstOrDefault(g => g.Key == "pending_approval");
        var hasActions = LicenseRequestPolicy.IsAdmin(actor)
            ? (filter.Status is "all" or "open" or "approved" or "pending_approval") && counts[filter.Status] > 0 &&
              counts["open"] > 0
            : (filter.Status is "all" or "open" or "pending_approval") && waiting != null &&
              CustomerRoles.CanRequestLicenses(actor.Roles) && (waiting.Own || actor.Roles.Contains(CustomerRoles.Admin));
        var keys = await Ordered(index, filter, after).Take(PageSize + 1).ToListAsync(token);
        var ids = keys.Take(PageSize).Select(k => k.Id).ToArray();
        var rows = await ReadRequestsAsync(actor, filter.Scope, requestId is Guid id ? [.. ids, id] : ids, token);
        // The frontend keeps the first page's column selection while appending rows.
        if (!hasActions && filter.Scope is { AzureOnly: false } && LicenseRequestPolicy.IsAdmin(actor) &&
            filter.Status is "all" or "executed" && counts["executed"] > 0)
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var oldest = now - LicenseRequestPolicy.ReopenWindow;
            var today = SubscriptionDates.LocalDate(now);
            var matches = index.Where(r => r.Category == "executed").Select(r => r.Id);
            hasActions = await LicenseRequestPolicy.AzureRequests(visible, false).AnyAsync(a =>
                matches.Contains(a.Id) && a.ExecutedAt >= oldest && a.ExecutedAt <= now &&
                (a.RenewalDate == null || a.RenewalDate > today) &&
                (a.RequestedSeatDelta == null || a.Metadata != null && EF.Functions.JsonExists(a.Metadata, "expectedTotal") &&
                    !EF.Functions.JsonContains(a.Metadata, """{"expectedTotal":null}""")) &&
                (a.Metadata == null || !EF.Functions.JsonContains(a.Metadata, """{"verification":{"state":"confirmed"}}""")) &&
                dbContext.Customers.Any(c => c.Id == a.CustomerId && c.AllowedModules.Contains("licenses")), token);
        }
        await tx.CommitAsync(token);
        var next = keys.Count > PageSize ? new RequestPosition(ids[^1], keys[PageSize - 1].SortKey) : null;
        return new(ids.Select(id => rows[id]).ToArray(), counts, next, requestId.HasValue ? rows.GetValueOrDefault(requestId.Value) : null, types, hasActions, standing);
    }

    public async Task<byte[]> ExportRequestsAsync(AuthenticatedUserContext actor, RequestFilter filter, string[] columns, CancellationToken token)
    {
        if (!LicenseRequestPolicy.IsAdmin(actor))
            throw new LicenseRequestRejectedException("Only a partner administrator can export requests.", true);
        var query = Ordered(RequestIndex(actor, filter), filter, null);
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var ids = await query.Take(RequestExportLimit + 1).Select(r => r.Id).ToArrayAsync(token);
        if (ids.Length > RequestExportLimit)
            throw new LicenseRequestRejectedException("Export is limited to 10,000 requests. Narrow the filters and try again.");
        if (!columns.Contains("renewalDate") && await dbContext.LicenseCommerceActions.AnyAsync(a =>
            ids.Contains(a.Id) && a.RenewalDate != null, token)) columns = [.. columns, "renewalDate"];
        var csv = new StringBuilder().AppendLine(string.Join(',', columns));
        foreach (var batch in ids.Chunk(500))
        {
            var rows = await ReadRequestsAsync(actor, filter.Scope, batch, token);
            foreach (var id in batch)
                csv.AppendLine(string.Join(',', columns.Select(key => EscapeCsv(RequestCell(rows[id], key)))));
        }
        await auditService.WriteAsync(filter.Scope?.CustomerId, actor.UserId, "licenses.requests.exported", "license_commerce_action", null, "success",
            new { columns, count = ids.Length, filter.Status, filter.Type, searched = filter.Search.Length > 0 }, token);
        await tx.CommitAsync(token);
        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static string? RequestCell(LicenseCommerceActionSummary row, string key) => key switch
    {
        "customer" when row is PartnerRequestSummary partner => partner.CustomerName,
        "request" when row.ActionType == "azure_plan_create" => "Azure plan",
        "request" when row.AzureSubscription || row.ActionType == "azure_subscription_create" =>
            row.TargetAzureSubscriptionName ?? row.PartnerCenterSubscriptionId ?? "Azure subscription",
        "request" => row.ProductTitle ?? row.TargetSkuId ?? row.TargetOfferId ?? row.PartnerCenterSubscriptionId ?? "Subscription",
        "creator" => string.IsNullOrEmpty(row.CreatedByDisplayName) ? row.CreatedByEmail ?? "Not recorded" : row.CreatedByDisplayName,
        "quantity" => (row.RequestedQuantity ?? row.RequestedSeatDelta)?.ToString(),
        "renewalDate" => row.Renewal?.Date.ToString("yyyy-MM-dd"),
        "status" when row.Renewal != null => row.Status,
        "status" => LicenseRequestPolicy.WaitingStates.Contains(row.Status) ? "pending_approval" : row.Status,
        "created" => row.CreatedAt.ToString("O"),
        "updated" => row.UpdatedAt.ToString("O"),
        "actions" when row.CanReopen => "Reopen request",
        "actions" when row.AlreadyVisible != null && row.CanComplete => "Mark completed",
        "actions" when row.Renewal != null && row.CanComplete => "Check schedule in Partner Center",
        "actions" when row.CanReportIncomplete => row.CanComplete ? "Order or report why it could not be completed" : "Could not complete",
        "actions" => row.CanDecide ? row.Renewal?.State is "needs_review" or "unconfirmed" ? "Reject" : "Approve or reject" : row.CanComplete ? "Order" : row.CanCancel ? "Withdraw" : "",
        _ => throw new ArgumentException("Unknown column.")
    };
}

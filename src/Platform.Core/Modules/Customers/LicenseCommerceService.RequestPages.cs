using System.Data;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Models;

namespace Platform.Core.Modules.Customers;

public sealed record RequestFilter(string Status, string Type, string Search, string Sort, bool Descending);
public sealed record RequestPosition(Guid Id, string Key);
public sealed record PartnerRequestPage(PartnerRequestSummary[] Items, Dictionary<string, int> Counts,
    RequestPosition? Next, PartnerRequestSummary? Linked);

public sealed partial class LicenseCommerceService
{
    private sealed record IndexRow(Guid Id, string Category, string SortKey);
    private const int PageSize = 50;
    public const int RequestExportLimit = 10000;
    public static readonly IReadOnlyList<string> RequestColumns = ["request", "customer", "status", "quantity", "creator", "updated", "created", "actions"];

    // Only the ordered keys cross the database boundary before the page is known.
    // Fixed-width UTC and shifted integer keys keep chronological and signed numeric order.
    private IQueryable<IndexRow> RequestIndex(AuthenticatedUserContext actor, RequestFilter filter)
    {
        if (!LicenseRequestPolicy.IsAdmin(actor))
            throw new LicenseRequestRejectedException("Only a partner administrator can view all requests.", true);
        return dbContext.Database.SqlQuery<IndexRow>($"""
            SELECT id AS "Id", category AS "Category",
                CASE {filter.Sort}
                  WHEN 'customer' THEN lower(customer)
                  WHEN 'request' THEN lower(title)
                  WHEN 'creator' THEN lower(creator)
                  WHEN 'quantity' THEN lpad((coalesce(requested_quantity, requested_seat_delta, -2147483648)::bigint + 2147483648)::text, 10, '0')
                  WHEN 'created' THEN to_char(created_at AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISSUS')
                  WHEN 'updated' THEN to_char(updated_at AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISSUS')
                  ELSE CASE category WHEN 'approved' THEN 'Approved, to order' WHEN 'pending_approval' THEN 'Waiting for approval'
                    WHEN 'executed' THEN 'Completed' WHEN 'cancelled' THEN 'Withdrawn' WHEN 'executing' THEN 'In progress'
                    WHEN 'failed' THEN 'Failed' WHEN 'rejected' THEN 'Rejected' ELSE 'Unknown' END
                END AS "SortKey"
            FROM (
                SELECT a.*, c.name AS customer, coalesce(nullif(u.display_name, ''), nullif(u.email, ''), 'Not recorded') AS creator,
                    CASE WHEN a.status = ANY({LicenseRequestPolicy.WaitingStates.ToArray()}) THEN 'pending_approval' ELSE a.status END AS category,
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
                    AND a.action_type IN ('change_quantity', 'suspend', 'reactivate', 'cancel')
                LEFT JOIN users u ON u.id = a.created_by_user_id
                WHERE ({filter.Type} = '' OR a.action_type = {filter.Type})
            ) r
            WHERE {filter.Search} = '' OR strpos(lower(concat_ws(' ', customer, title, kind, creator, partner_center_subscription_id,
                target_offer_id, target_sku_id, confirmation_note, metadata->'decisions'->-1->>'note')), lower({filter.Search})) > 0
            """);
    }

    private static IQueryable<IndexRow> Ordered(IQueryable<IndexRow> query, RequestFilter filter, RequestPosition? after)
    {
        query = filter.Status switch
        {
            "all" => query,
            "open" => query.Where(r => r.Category == "pending_approval" || r.Category == "approved"),
            _ => query.Where(r => r.Category == filter.Status)
        };
        if (after != null)
            query = query.Where(r => (filter.Descending ? r.SortKey.CompareTo(after.Key) < 0 : r.SortKey.CompareTo(after.Key) > 0)
                || (r.SortKey == after.Key && r.Id.CompareTo(after.Id) > 0));
        return (filter.Descending ? query.OrderByDescending(r => r.SortKey) : query.OrderBy(r => r.SortKey)).ThenBy(r => r.Id);
    }

    private async Task<Dictionary<Guid, PartnerRequestSummary>> ReadRequestsAsync(AuthenticatedUserContext actor, Guid[] ids, CancellationToken token)
    {
        var rows = await (from action in dbContext.LicenseCommerceActions.AsNoTracking()
                          join customer in dbContext.Customers on action.CustomerId equals customer.Id
                          where customer.Status == "active" && ids.Contains(action.Id)
                          select new
                          {
                              action, customer.Name,
                              title = dbContext.LicenseSubscriptions.Where(s => s.CustomerId == action.CustomerId &&
                                  s.PartnerCenterSubscriptionId == action.PartnerCenterSubscriptionId).Select(s => s.FriendlyName).FirstOrDefault(),
                              creator = dbContext.Users.Where(u => u.Id == action.CreatedByUserId)
                                  .Select(u => new Creator(u.DisplayName, u.Email, u.CustomerId)).FirstOrDefault()
                          }).ToListAsync(token);
        return rows.ToDictionary(r => r.action.Id, r =>
        {
            var item = ToSummary<PartnerRequestSummary>(r.action, actor, r.creator, r.title);
            item.CustomerName = r.Name;
            return item;
        });
    }

    public async Task<PartnerRequestPage> PageRequestsAsync(AuthenticatedUserContext actor, RequestFilter filter,
        RequestPosition? after, Guid? requestId, CancellationToken token)
    {
        var index = RequestIndex(actor, filter);
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var groups = await index.GroupBy(r => r.Category).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(token);
        var counts = new Dictionary<string, int> { ["all"] = groups.Sum(g => g.Count) };
        foreach (var key in new[] { "pending_approval", "approved", "executed", "rejected", "cancelled", "failed" })
            counts[key] = groups.FirstOrDefault(g => g.Key == key)?.Count ?? 0;
        counts["open"] = counts["pending_approval"] + counts["approved"];
        var keys = await Ordered(index, filter, after).Take(PageSize + 1).ToListAsync(token);
        var ids = keys.Take(PageSize).Select(k => k.Id).ToArray();
        var rows = await ReadRequestsAsync(actor, requestId is Guid id ? [.. ids, id] : ids, token);
        await tx.CommitAsync(token);
        var next = keys.Count > PageSize ? new RequestPosition(ids[^1], keys[PageSize - 1].SortKey) : null;
        return new(ids.Select(id => rows[id]).ToArray(), counts, next, requestId.HasValue ? rows.GetValueOrDefault(requestId.Value) : null);
    }

    public async Task<byte[]> ExportRequestsAsync(AuthenticatedUserContext actor, RequestFilter filter, string[] columns, CancellationToken token)
    {
        var query = Ordered(RequestIndex(actor, filter), filter, null);
        await using var tx = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var ids = await query.Take(RequestExportLimit + 1).Select(r => r.Id).ToArrayAsync(token);
        if (ids.Length > RequestExportLimit)
            throw new LicenseRequestRejectedException("Export is limited to 10,000 requests. Narrow the filters and try again.");
        var csv = new StringBuilder().AppendLine(string.Join(',', columns));
        foreach (var batch in ids.Chunk(500))
        {
            var rows = await ReadRequestsAsync(actor, batch, token);
            foreach (var id in batch)
                csv.AppendLine(string.Join(',', columns.Select(key => EscapeCsv(RequestCell(rows[id], key)))));
        }
        await auditService.WriteAsync(null, actor.UserId, "licenses.requests.exported", "license_commerce_action", null, "success",
            new { columns, count = ids.Length, filter.Status, filter.Type, searched = filter.Search.Length > 0 }, token);
        await tx.CommitAsync(token);
        return Encoding.UTF8.GetBytes(csv.ToString());
    }

    private static string? RequestCell(PartnerRequestSummary row, string key) => key switch
    {
        "customer" => row.CustomerName,
        "request" when row.ActionType == "azure_plan_create" => "Azure plan",
        "request" when row.AzureSubscription || row.ActionType == "azure_subscription_create" =>
            row.TargetAzureSubscriptionName ?? row.PartnerCenterSubscriptionId ?? "Azure subscription",
        "request" => row.ProductTitle ?? row.TargetSkuId ?? row.TargetOfferId ?? row.PartnerCenterSubscriptionId ?? "Subscription",
        "creator" => string.IsNullOrEmpty(row.CreatedByDisplayName) ? row.CreatedByEmail ?? "Not recorded" : row.CreatedByDisplayName,
        "quantity" => (row.RequestedQuantity ?? row.RequestedSeatDelta)?.ToString(),
        "status" => LicenseRequestPolicy.WaitingStates.Contains(row.Status) ? "pending_approval" : row.Status,
        "created" => row.CreatedAt.ToString("O"),
        "updated" => row.UpdatedAt.ToString("O"),
        "actions" => row.CanDecide ? "Approve or reject" : row.CanComplete ? "Order" : row.CanCancel ? "Withdraw" : "",
        _ => throw new ArgumentException("Unknown column.")
    };
}

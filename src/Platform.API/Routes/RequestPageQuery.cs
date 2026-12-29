using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal sealed record RequestPageQuery(RequestFilter Filter, Guid? RequestId, RequestPosition? After, string[] Columns)
{
    private const string List = "partner-request-page";
    public string? Cursor(RequestPosition? position) => PageCursor.Write(List, Filter, position);

    public static RequestPageQuery Parse(IQueryCollection query, bool export, RequestScope? scope)
    {
        if (query.Any(p => p.Value.Count != 1 || p.Value.ToString().Any(char.IsControl) || p.Value.ToString().Length > (p.Key == "cursor" ? 4096 : 256)
            || !(p.Key is "status" or "type" or "search" or "sort" or "direction"
                || (export ? p.Key == "columns" : p.Key is "cursor" or "requestId"))))
            throw new LicenseRequestRejectedException("Check the filters and use a search of up to 256 characters.");

        var status = query["status"].FirstOrDefault() ?? "open";
        var type = query["type"].ToString();
        var sort = query["sort"].FirstOrDefault() ?? "updated";
        var direction = query["direction"].FirstOrDefault() ?? "desc";
        var search = query["search"].ToString();
        if (status is not ("open" or "all" or "pending_approval" or "approved" or "executed" or "rejected" or "cancelled" or "failed")
            || type is not ("" or "buy" or "change_quantity" or "suspend" or "cancel" or "reactivate" or "azure_plan_create" or "azure_subscription_create")
            || !LicenseCommerceService.RequestColumns.Contains(sort) || sort == "actions" || direction is not ("asc" or "desc")
            || (scope != null && sort == "customer"))
            throw new LicenseRequestRejectedException("Choose a supported request status, type and sort order and check the search text.");

        var filter = new RequestFilter(status, type, search.Trim(), sort, direction == "desc", scope);
        Guid? requestId = null;
        if (query.TryGetValue("requestId", out var value))
        {
            if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
                throw new LicenseRequestRejectedException("Check the request ID and try again.");
            requestId = id;
        }
        RequestPosition? after = null;
        if (query.TryGetValue("cursor", out var cursor) && !PageCursor.TryRead(List, filter, cursor.ToString(), out after))
            throw new LicenseRequestRejectedException("This page link is invalid or expired. Reload the list and try again.");
        var columns = export ? query["columns"].ToString().Split(',') : [];
        if (columns.Distinct().Count() != columns.Length || columns.Any(c => !LicenseCommerceService.RequestColumns.Contains(c) || (scope != null && c == "customer")))
            throw new LicenseRequestRejectedException("Choose each export column once.");
        return new(filter, requestId, after, columns);
    }
}

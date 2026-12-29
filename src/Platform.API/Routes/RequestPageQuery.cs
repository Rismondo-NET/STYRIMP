using Microsoft.AspNetCore.DataProtection;
using Platform.Core.Modules.Customers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Platform.API.Routes;

internal sealed record RequestPageQuery(RequestFilter Filter, Guid? RequestId, RequestPosition? After, string[] Columns)
{
    // A restart expires in-flight cursors. The cursor conceals the sort value and binds it to the query.
    private static readonly IDataProtectionProvider Keys = new EphemeralDataProtectionProvider();
    private static IDataProtector Protector(RequestFilter filter) =>
        Keys.CreateProtector("partner-request-page", JsonSerializer.Serialize(filter));

    public string? Cursor(RequestPosition? position) =>
        position == null ? null : Protector(Filter).Protect(JsonSerializer.Serialize(position));

    public static RequestPageQuery Parse(IQueryCollection query, bool export)
    {
        if (query.Any(p => p.Value.Count != 1 || p.Value.ToString().Length > (p.Key == "cursor" ? 4096 : 256)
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
            || search.Any(char.IsControl))
            throw new LicenseRequestRejectedException("Choose a supported request status, type and sort order and check the search text.");

        var filter = new RequestFilter(status, type, search.Trim(), sort, direction == "desc");
        Guid? requestId = null;
        if (query.TryGetValue("requestId", out var value))
        {
            if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
                throw new LicenseRequestRejectedException("Check the request ID and try again.");
            requestId = id;
        }
        RequestPosition? after = null;
        if (query.TryGetValue("cursor", out var cursor))
        {
            try
            {
                after = JsonSerializer.Deserialize<RequestPosition>(Protector(filter).Unprotect(cursor.ToString()));
                if (after == null) throw new CryptographicException();
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
            {
                throw new LicenseRequestRejectedException("This page link is invalid or expired. Reload the list and try again.");
            }
        }
        var columns = export ? query["columns"].ToString().Split(',') : [];
        if (columns.Distinct().Count() != columns.Length || columns.Any(c => !LicenseCommerceService.RequestColumns.Contains(c)))
            throw new LicenseRequestRejectedException("Choose each export column once.");
        return new(filter, requestId, after, columns);
    }
}

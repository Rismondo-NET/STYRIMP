using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static partial class CustomerListRoutes
{
    private const int ExportLimit = 10000;

    private static readonly (string Key, string Label)[] ExportColumns =
    [
        ("customer", "Customer"), ("status", "Status"), ("access", "Portal access"), ("devices", "Devices"),
        ("markup", "License markup"), ("azureMarkup", "Azure markup"), ("ordering", "Ordering"),
        ("deviceSync", "Device sync"), ("licenseSync", "License sync"), ("tenant", "Tenant ID"), ("tags", "Tags"),
    ];

    private static readonly (string Key, string Label)[] PortalModules =
    [
        ("autopilot", "Devices"), ("licenses", "Licenses"), ("azure", "Azure"), ("costs", "License billing"), ("invoices", "Invoices"),
        ("azure-costs", "Azure billing"), ("prices", "Store prices"), ("change-requests", "Change requests"),
    ];

    private static void MapExport(IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        // Partner administrators only. One audited CSV of all customers that match, with the columns chosen in the table.
        app.MapGet(Root + "/export", async Task<IResult> (HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var actor = http.GetRequiredResolvedRequestContext();
            if (!actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "You do not have permission to export these customers.");
            var q = http.Request.Query;
            IResult Invalid() => jsonMessage(400, "Check the customer filters and export columns, then try again.");
            var search = q["search"].ToString().Trim();
            var status = q["status"].ToString();
            var ordering = q["ordering"].ToString();
            var sync = q["sync"].ToString();
            var module = q["module"].ToString();
            if (!Valid(q, "search", "status", "ordering", "sync", "module", "tags", "untagged", "columns")
                || !TryTags(q, out var tags, out var untagged)
                || status is not ("" or "active" or "suspended")
                || ordering is not ("" or "approval_required" or "view_only" or "self_service")
                || sync is not ("" or "failed" or "off")
                || module is not ("" or "autopilot" or "licenses" or "azure" or "costs" or "azure-costs" or "invoices" or "prices" or "change-requests")) return Invalid();
            var keys = q["columns"].ToString().Split(',');
            if (keys.Length > ExportColumns.Length || keys.Distinct().Count() != keys.Length || keys[0] != "customer"
                || keys.Any(key => !ExportColumns.Any(column => column.Key == key))) return Invalid();

            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var rows = Inventory(db, search, ordering, sync, module, "customer", await SpellingsAsync(db, tags, search, token), untagged);
            if (status != "") rows = rows.Where(c => c.Status == status);
            var items = await rows.OrderBy(c => c.SortKey == null).ThenBy(c => c.SortKey).ThenBy(c => c.Id)
                .Take(ExportLimit + 1).ToListAsync(token);
            if (items.Count > ExportLimit)
                return jsonMessage(400, "Export is limited to 10,000 customers. Narrow the filters and try again.");
            var csv = new StringBuilder().AppendLine(string.Join(',', keys.Select(key => ExportColumns.First(c => c.Key == key).Label)));
            foreach (var row in items)
                csv.AppendLine(string.Join(',', keys.Select(key => LicenseCommerceService.EscapeCsv(Cell(row, key)))));
            await audit.WriteAsync(null, actor.UserId, "customers.exported", "customer", null, "success",
                new { columns = keys, count = items.Count, status, searched = search.Length > 0, filteredByTag = tags.Length > 0 || untagged }, token);
            await tx.CommitAsync(token);
            return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "customers.csv");
        }).RequireAuthorization();
    }

    private static string? Cell(Row row, string key) => key switch
    {
        "customer" => row.Name,
        "status" => row.Status,
        "access" => string.Join(", ", PortalModules.Where(m => row.AllowedModules.Contains(m.Key, StringComparer.OrdinalIgnoreCase)).Select(m => m.Label)),
        "devices" => row.AutopilotPartnerCenterDeviceCount.ToString(CultureInfo.InvariantCulture),
        "markup" => Percent(row.EffectiveMarkup),
        "azureMarkup" => Percent(row.EffectiveAzureMarkup),
        "ordering" => row.LicensesCommerceMode,
        "deviceSync" => Sync(row.AutopilotPartnerCenterLastSyncedAt, row.AutopilotPartnerCenterSyncEnabled, row.DeviceFailed),
        "licenseSync" => Sync(row.LicensesLastSyncSuccessAt, row.LicensesSyncEnabled,
            row.LicensesLastSyncStatus?.Trim().ToLowerInvariant() is "failed" or "error"),
        "tenant" => row.TenantId,
        "tags" => string.Join("; ", row.Tags),
        _ => throw new ArgumentException("Unknown column.")
    };

    private static string? Percent(decimal? value) => value?.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Sync(DateTimeOffset? at, bool enabled, bool failed) =>
        string.Join(" · ", new[] { at?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), failed ? "Last sync failed" : null,
            enabled ? null : "Auto-sync off" }.Where(part => part != null));
}

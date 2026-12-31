using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

internal static class CustomerReportRoutes
{
    // Only these fields can reach the handout. Never serialize entities, audit details or partner estimates.
    private sealed record Report(string Customer, string Month, DateTimeOffset AsOf, Seats? Seats,
        Inventory? Licenses, Request[]? Requests, Devices? Devices, Azure? Azure);
    private sealed record Seats(DateTimeOffset? BeforeAt, DateTimeOffset? ReadAt, Seat[] Items,
        bool BeforeUnreadable, bool Unreadable);
    private sealed record Seat(string Name, long? Before, long? After, long? Change);
    private sealed record Inventory(DateTimeOffset? ReadAt, bool SyncFailed, bool ShowPrices, DateOnly? ListMonth,
        License[] Items, bool Stale);
    private sealed record License(string Name, int? Quantity, string Cycle, DateOnly? Renewal, bool RenewalUnknown,
        string? Currency, decimal? SellingPrice, DateOnly? TermEnd, bool NoEndDate, bool? AutoRenew);
    private sealed record Request(DateTimeOffset CreatedAt, string Kind, string Outcome, string? Product,
        int? Quantity = null, int? SeatDelta = null, DateOnly? RenewalDate = null, DateTimeOffset? CompletedAt = null);
    private sealed record Devices(DateTimeOffset? ReadAt, int? Count, Activity[] Changes, bool Incomplete,
        bool SyncFailed, bool Stale);
    private sealed record Activity(string Kind, long Count, bool Incomplete);
    private sealed record Azure(DateTimeOffset? ReadAt, DateOnly? DataThrough, string? Currency, decimal? Amount, bool Stale);

    internal static void MapCustomerReportRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        app.MapGet("/api/v1/admin/customers/{customerId:guid}/service-report", async (Guid customerId,
            string? month, HttpContext http, PlatformDbContext db, EstimateService estimates, ILicenseCommerceService orders,
            ICustomerAdminService customers, CancellationToken token) =>
        {
            var actor = http.GetRequiredResolvedRequestContext();
            if (!actor.IsPartnerUser || !actor.Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return jsonMessage(403, "Only partner administrators can preview service reports.");

            var now = DateTimeOffset.UtcNow;
            var today = SubscriptionDates.LocalDate(now);
            if (!DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var start) || start.Year < 2 || start > today || http.Request.Query["month"].Count != 1)
                return jsonMessage(400, "Choose the current month or an earlier month in YYYY-MM format.");

            try
            {
                await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
                var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == customerId, token);
                if (customer == null) return jsonMessage(404, "Customer not found. Choose another customer.");
                if (customer.Status != "active") return jsonMessage(403, "Choose an active customer for the report.");

                bool Enabled(string key) => customer.AllowedModules.Contains(key, StringComparer.OrdinalIgnoreCase)
                    && !customer.DisabledModules.Contains(key, StringComparer.OrdinalIgnoreCase);
                var from = Midnight(start);
                var until = Midnight(start.AddMonths(1));
                var licenses = Enabled("licenses");
                var prices = Enabled("costs");
                var report = new Report(customer.Name, month!, now,
                    licenses ? await ReadSeats(db, customerId, start, token) : null,
                    licenses || prices ? await ReadLicenses(estimates, customerId, prices, now, today, token) : null,
                    await ReadRequests(db, orders, customerId, from, until, today, licenses, Enabled("azure"), Enabled("change-requests"), token),
                    Enabled("autopilot") ? await ReadDevices(db, customers, customerId, from, until, now, token) : null,
                    Enabled("azure-costs") ? await ReadAzure(db, customer, start, now, token) : null);
                await snapshot.CommitAsync(token);
                return Results.Ok(report);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CustomerReport")
                    .LogWarning("Service report read failed ({ExceptionType}).", error.GetType().Name);
                return jsonMessage(503, "Could not read the service report. Try again.");
            }
        }).RequireAuthorization().RequireCustomerScope().WithMetadata(new FlytimpRoutes.NoStore());
    }

    private static DateTimeOffset Midnight(DateOnly day) => TimeZoneInfo.ConvertTimeToUtc(
        day.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna"));

    private static async Task<Seats> ReadSeats(PlatformDbContext db, Guid id, DateOnly month, CancellationToken token)
    {
        var prior = month.AddMonths(-1);
        var readings = await db.LicenseSeatObservations.AsNoTracking()
            .Where(s => s.CustomerId == id && (s.Month == prior || s.Month == month)).ToDictionaryAsync(s => s.Month, token);
        SeatObservation? Read(DateOnly day) => readings.TryGetValue(day, out var saved)
            ? LicenseRoutes.ReadSeatObservation(id, saved) : null;
        var comparison = SeatComparison.Compare(id, Read(prior), Read(month));
        var items = comparison.Rows.Select(row => new Seat(row.Name, row.Before.Quantity, row.After.Quantity, row.Delta)).ToArray();
        return new(comparison.Before?.ReadAt, comparison.After?.ReadAt, items,
            comparison.Before == null && readings.ContainsKey(prior), comparison.After == null && readings.ContainsKey(month));
    }

    private static async Task<Inventory> ReadLicenses(EstimateService estimates, Guid id, bool prices,
        DateTimeOffset now, DateOnly today, CancellationToken token)
    {
        var estimate = (await estimates.EstimateInSnapshotAsync(id, now, token)).ForCustomer();
        var rows = estimate.Subscriptions.Select(s =>
        {
            var end = s.TermEnd is { } date ? SubscriptionDates.LocalDate(date) : (DateOnly?)null;
            var renewal = s.AutoRenew == true && end >= today ? end : null;
            var unknown = !s.NoEndDate && s.AutoRenew != false && renewal == null;
            var cycle = s.BillingCycle switch
            {
                "MONTHLY" => "Monthly", "ANNUAL" => "Annual", "TRIENNIAL" => "Every three years",
                "ONE_TIME" or "ONETIME" => "Once", _ => "Unknown"
            };
            return new License(s.Name, s.Quantity, cycle, renewal, unknown, prices ? s.Currency : null,
                prices && s.Quantity != null ? s.Total : null, end, s.NoEndDate, s.AutoRenew);
        }).OrderBy(x => x.Renewal == null).ThenBy(x => x.Renewal).ThenBy(x => x.Name).ToArray();
        return new(estimate.SubscriptionsReadAt, estimate.LastSyncStatus?.Trim().ToLowerInvariant() is "failed" or "error", prices,
            prices ? estimate.ListMonth : null, rows, !RenewalWorkflow.Fresh(estimate.SubscriptionsReadAt, now));
    }

    private static async Task<Request[]?> ReadRequests(PlatformDbContext db, ILicenseCommerceService orders, Guid id, DateTimeOffset from,
        DateTimeOffset until, DateOnly today, bool licenses, bool azure, bool changes, CancellationToken token)
    {
        if (!licenses && !azure && !changes) return null;
        List<Request> result = [];
        if (licenses || azure)
        {
            // Project as the customer. Orders applies the Azure filter, latest decision, product lookup
            // and renewal checks. Only the handout fields below leave this method.
            var audience = new AuthenticatedUserContext { Customer = new() { Id = id }, CanOpenAzure = azure };
            var rows = await orders.ListActionsAsync(id, audience, !licenses, token, (from, until));
            result.AddRange(rows.Select(a => new Request(a.CreatedAt, a.ActionType switch
            {
                "buy" => "Order licenses", "change_quantity" => "Change seats", "suspend" => "Suspend subscription",
                "reactivate" => "Reactivate subscription", "cancel" => "Cancel subscription",
                "azure_plan_create" => "Create Azure plan", "azure_subscription_create" => "Create Azure subscription",
                _ => "Subscription request"
            }, Outcome(a, today), a.ProductTitle ?? (a.AzureSubscription ? "Azure subscription" : null),
                a.RequestedQuantity, a.RequestedSeatDelta, a.Renewal?.Date,
                a.Renewal == null && a.Status == "executed" ? a.ExecutedAt : null)));
        }
        if (changes)
        {
            var rows = await db.ChangeRequests.Where(c => c.CustomerId == id && c.CreatedAt >= from && c.CreatedAt < until)
                .Select(c => new { c.CreatedAt, c.Kind, c.Status, c.ProductTitle, c.CompletedAt }).ToListAsync(token);
            result.AddRange(rows.Select(c => new Request(c.CreatedAt, c.Kind switch
            {
                "assign_license" => "Assign license", "remove_license" => "Remove license",
                "create_user" => "Create user", "disable_user" => "Disable user", "enable_user" => "Enable user",
                "create_shared_mailbox" => "Create shared mailbox", "create_distribution_group" => "Create group",
                "add_mailbox_member" or "remove_mailbox_member" => "Change mailbox access",
                "add_group_member" or "remove_group_member" or "add_group_owner" or "remove_group_owner" => "Change group access",
                _ => "Microsoft 365 change"
            }, c.Status switch
            {
                "pending" => "Waiting for approval", "approved" => "Approved", "completed" => "Completed",
                "rejected" => "Rejected", "cancelled" => "Withdrawn", _ => "Unknown"
            }, c.ProductTitle, CompletedAt: c.CompletedAt)));
        }
        return result.OrderBy(r => r.CreatedAt).ToArray();
    }

    // Customer Orders labels. A staff completion at renewal records scheduling, not execution.
    internal static string Outcome(LicenseCommerceActionSummary request, DateOnly today)
    {
        if (request.CouldNotComplete) return "Could not complete";
        if (request.Renewal is { } renewal) return renewal.State switch
        {
            "waiting" => "Waiting for approval", "approved" => "Approved", "due_soon" => "Due soon", "due" => "Due",
            "needs_review" => "Check needed", "unconfirmed" => "Cannot be confirmed",
            "completed" when renewal.Date < today => "Was scheduled for " + renewal.Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
            "completed" => "Scheduled", "closed" => "Closed", _ => "Unknown"
        };
        return request.Status switch
        {
            "executed" => "Completed", "approved" or "renewal_approved" => "Awaiting order",
            "rejected" => "Rejected", "cancelled" => "Withdrawn", "failed" => "Failed",
            "executing" => "Awaiting an update",
            _ when LicenseRequestPolicy.WaitingStates.Contains(request.Status) => "Waiting for approval", _ => "Unknown"
        };
    }

    private const string Upload = "autopilot.upload.result", Move = "autopilot.move.device_result",
        Removal = "autopilot.partner_center.devices.removed";

    private static (int Count, bool Incomplete) DeviceResult(string action, string? result, string? detail)
    {
        // A failed batch may contain both confirmed successes and unconfirmed devices.
        static int? Number(JsonElement row, string key) =>
            row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var count) && count >= 0 ? count : null;

        static string? State(JsonElement row, string key, string alternate) =>
            row.ValueKind == JsonValueKind.Object &&
            (row.TryGetProperty(key, out var value) || row.TryGetProperty(alternate, out value)) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        if (detail == null) return (0, true);
        try
        {
            using var json = JsonDocument.Parse(detail);
            var row = json.RootElement;
            if (row.ValueKind != JsonValueKind.Object) return (0, true);
            if (action == Move)
                return State(row, "Step", "step") switch
                {
                    "moved" when result == "success" => (1, false),
                    "failed" or "skipped" or "restored" or "restore_failed" => (0, false),
                    _ => (0, true) // unconfirmed or unreadable
                };
            if (action == Upload)
            {
                var succeeded = Number(row, "Succeeded");
                return (succeeded ?? 0, succeeded == null || Number(row, "unknown") != 0);
            }
            var removed = Number(row, "succeededCount");
            var incomplete = removed == null || !row.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array || results.EnumerateArray().Any(item =>
                    State(item, "Status", "status") is not ("success" or "failed" or "not_attempted"));
            return (removed ?? 0, incomplete);
        }
        catch (JsonException) { return (0, true); }
    }

    private static async Task<Devices> ReadDevices(PlatformDbContext db, ICustomerAdminService customers, Guid id,
        DateTimeOffset from, DateTimeOffset until, DateTimeOffset now, CancellationToken token)
    {
        var customer = await customers.SelectedCustomerAsync(id, token) ?? throw new InvalidDataException();
        var readAt = customer.AutopilotPartnerCenterLastSyncedAt;
        var failed = customer.AutopilotPartnerCenterLastFailedAt is { } failure && (readAt == null || failure > readAt);
        var events = db.AuditEvents.Where(e => e.CustomerId == id && e.CreatedAt >= from && e.CreatedAt < until &&
                (e.Action == Upload || e.Action == Move || e.Action == Removal) && (e.Result == "success" || e.Result == "failure"))
            .Select(e => new { e.Action, e.Result, e.Detail }).AsAsyncEnumerable();
        var totals = new SortedDictionary<string, Activity>();
        await foreach (var e in events.WithCancellation(token))
        {
            var (count, incomplete) = DeviceResult(e.Action, e.Result, e.Detail);
            var kind = e.Action switch { Upload => "Devices registered", Move => "Devices moved", _ => "Devices removed" };
            var prior = totals.GetValueOrDefault(kind);
            totals[kind] = new(kind, (prior?.Count ?? 0) + count, incomplete || prior?.Incomplete == true);
        }
        return new(readAt, readAt == null ? null : customer.AutopilotPartnerCenterDeviceCount,
            totals.Values.ToArray(), totals.Values.Any(t => t.Incomplete), failed, !RenewalWorkflow.Fresh(readAt, now));
    }

    private static async Task<Azure> ReadAzure(PlatformDbContext db, Customer customer, DateOnly month, DateTimeOffset now, CancellationToken token)
    {
        // Only a billed snapshot containing this customer's own usage can establish an amount.
        var billed = await (from cost in db.AzureCosts
                            join snapshot in db.AzureCostSnapshots on cost.SnapshotId equals snapshot.Id
                            where cost.CustomerId == customer.Id && snapshot.Month == month && snapshot.Billed
                            group cost by new { snapshot.SyncedAt, snapshot.DataThrough, snapshot.Currency, snapshot.KeptEarlierData } into g
                            select new { g.Key.SyncedAt, g.Key.DataThrough, g.Key.Currency, g.Key.KeptEarlierData, Sum = g.Sum(c => c.Cost) })
            .SingleOrDefaultAsync(token);
        if (billed == null) return new(null, null, null, null, false);
        var rate = Pricing.AzureMarkup(customer, await db.BillingSettings.AsNoTracking().SingleAsync(token));
        return new(billed.SyncedAt, billed.DataThrough, billed.Currency,
            rate == null ? null : Pricing.RoundPrice(billed.Sum * (1 + rate.Value / 100)),
            await AzureCostReport.IsStaleAsync(db, billed.KeptEarlierData, now, token));
    }
}

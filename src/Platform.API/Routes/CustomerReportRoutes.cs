using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;

namespace Platform.API.Routes;

internal static class CustomerReportRoutes
{
    // Only these fields can reach the handout. Never serialize entities, audit details or partner estimates.
    private sealed record Report(string Customer, string Month, DateTimeOffset AsOf, Seats? Seats,
        Inventory? Licenses, Request[]? Requests, Devices? Devices, Azure? Azure);
    private sealed record Seats(DateTimeOffset? BeforeAt, DateTimeOffset? ReadAt, Seat[] Items);
    private sealed record Seat(string Name, int? Before, int? After, int? Change);
    private sealed record Inventory(DateTimeOffset? ReadAt, bool SyncFailed, bool ShowPrices, DateOnly? ListMonth,
        License[] Items);
    private sealed record License(string Name, int? Quantity, string Cycle, DateOnly? Renewal, bool RenewalUnknown,
        string? Currency, decimal? SellingPrice);
    private sealed record Request(DateTimeOffset CreatedAt, string Kind, string Outcome);
    private sealed record Devices(DateTimeOffset? ReadAt, int? Count, Activity[] Changes);
    private sealed record Activity(string Kind, int Count);
    private sealed record Azure(DateTimeOffset? ReadAt, DateOnly? DataThrough, string? Currency, decimal? Amount);

    internal static void MapCustomerReportRoutes(this IEndpointRouteBuilder app, Func<int, string, IResult> jsonMessage)
    {
        app.MapGet("/api/v1/admin/customers/{customerId:guid}/service-report", async (Guid customerId,
            string? month, HttpContext http, PlatformDbContext db, EstimateService estimates, CancellationToken token) =>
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
                    await ReadRequests(db, customerId, from, until, licenses, Enabled("azure"), Enabled("change-requests"), token),
                    Enabled("autopilot") ? await ReadDevices(db, customerId, from, until, token) : null,
                    Enabled("azure-costs") ? await ReadAzure(db, customer, start, token) : null);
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
        (DateTimeOffset? Date, Dictionary<string, StoredSeat> Items) Read(DateOnly day)
        {
            if (!readings.TryGetValue(day, out var saved)) return (null, []);
            var rows = StoredSeat.Read(saved.FormatVersion, saved.Rows);
            var read = SubscriptionDates.LocalDate(saved.ReadAt);
            if (read.Year != day.Year || read.Month != day.Month || rows == null ||
                rows.Any(r => string.IsNullOrWhiteSpace(r.SubscriptionId) || r.Quantity < 0))
                throw new InvalidDataException();
            return (saved.ReadAt, rows.Where(r => !r.Departed).ToDictionary(r => r.SubscriptionId, StringComparer.OrdinalIgnoreCase));
        }
        var before = Read(prior);
        var after = Read(month);
        // History has no billing cycle. Compare individual subscriptions, never combine same-name offers.
        var items = after.Items.Keys.Union(before.Items.Keys, StringComparer.OrdinalIgnoreCase).Select(key =>
        {
            before.Items.TryGetValue(key, out var first);
            after.Items.TryGetValue(key, out var last);
            var old = first == null && before.Date != null ? 0 : first?.Quantity;
            var current = last == null && after.Date != null ? 0 : last?.Quantity;
            return new Seat(last?.Name ?? first?.Name ?? "License subscription", old, current, current - old);
        }).OrderBy(s => s.Name).ToArray();
        return new(before.Date, after.Date, items);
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
                prices && s.Quantity != null ? s.Total : null);
        }).OrderBy(x => x.Renewal == null).ThenBy(x => x.Renewal).ThenBy(x => x.Name).ToArray();
        return new(estimate.SubscriptionsReadAt, estimate.LastSyncStatus == "failed", prices,
            prices ? estimate.ListMonth : null, rows);
    }

    private static async Task<Request[]?> ReadRequests(PlatformDbContext db, Guid id, DateTimeOffset from,
        DateTimeOffset until, bool licenses, bool azure, bool changes, CancellationToken token)
    {
        if (!licenses && !azure && !changes) return null;
        List<Request> result = [];
        if (licenses || azure)
        {
            var actions = db.LicenseCommerceActions.Where(a => a.CustomerId == id && a.CreatedAt >= from && a.CreatedAt < until);
            var rows = await LicenseRequestPolicy.VisibleRequests(actions, azure, !licenses)
                .Select(a => new { a.CreatedAt, a.ActionType, a.Status }).ToListAsync(token);
            result.AddRange(rows.Select(a => new Request(a.CreatedAt, a.ActionType switch
            {
                "buy" => "Order licenses", "change_quantity" => "Change seats", "suspend" => "Suspend subscription",
                "reactivate" => "Reactivate subscription", "cancel" => "Cancel subscription",
                "azure_plan_create" => "Create Azure plan", "azure_subscription_create" => "Create Azure subscription",
                _ => "Subscription request"
            }, Outcome(a.Status))));
        }
        if (changes)
        {
            var rows = await db.ChangeRequests.Where(c => c.CustomerId == id && c.CreatedAt >= from && c.CreatedAt < until)
                .Select(c => new { c.CreatedAt, c.Kind, c.Status }).ToListAsync(token);
            result.AddRange(rows.Select(c => new Request(c.CreatedAt, c.Kind switch
            {
                "assign_license" => "Assign license", "remove_license" => "Remove license",
                "create_user" => "Create user", "disable_user" => "Disable user", "enable_user" => "Enable user",
                "create_shared_mailbox" => "Create shared mailbox", "create_distribution_group" => "Create group",
                "add_mailbox_member" or "remove_mailbox_member" => "Change mailbox access",
                "add_group_member" or "remove_group_member" or "add_group_owner" or "remove_group_owner" => "Change group access",
                _ => "Microsoft 365 change"
            }, Outcome(c.Status))));
        }
        return result.OrderBy(r => r.CreatedAt).ToArray();
    }

    private static string Outcome(string status) => status switch
    {
        "executed" or "completed" => "Completed", "approved" or "renewal_approved" => "Approved",
        "rejected" => "Rejected", "cancelled" => "Withdrawn", "failed" => "Could not complete",
        "executing" => "In progress", "pending" => "Pending",
        _ when LicenseRequestPolicy.WaitingStates.Contains(status) => "Pending", _ => "Unknown"
    };

    private static async Task<Devices> ReadDevices(PlatformDbContext db, Guid id, DateTimeOffset from,
        DateTimeOffset until, CancellationToken token)
    {
        var devices = await db.AutopilotPartnerCenterDevices.Where(d => d.CustomerId == id).GroupBy(d => d.CustomerId)
            .Select(g => new { Count = g.Count(), ReadAt = g.Max(d => d.SyncedAt) }).SingleOrDefaultAsync(token);
        var events = db.AuditEvents.Where(e => e.CustomerId == id && e.Result == "success");
        var readAt = devices?.ReadAt ?? await events.Where(e => e.Action == "autopilot.partner_center_sync.completed")
            .MaxAsync(e => (DateTimeOffset?)e.CreatedAt, token);
        const string upload = "autopilot.upload.result", move = "autopilot.move.device_result",
            removal = "autopilot.partner_center.devices.removed";
        var changes = await events.Where(e => e.CreatedAt >= from && e.CreatedAt < until &&
                (e.Action == upload || e.Action == move || e.Action == removal)).GroupBy(e => e.Action)
            .Select(g => new { Action = g.Key, Count = g.Count() }).OrderBy(x => x.Action).ToListAsync(token);
        return new(readAt, readAt == null ? null : devices?.Count ?? 0, changes.Select(c =>
            new Activity(c.Action switch { upload => "Completed uploads", move => "Devices moved", _ => "Removal operations" }, c.Count)).ToArray());
    }

    private static async Task<Azure> ReadAzure(PlatformDbContext db, Customer customer, DateOnly month, CancellationToken token)
    {
        // Only a billed snapshot containing this customer's own usage can establish an amount.
        var billed = await (from cost in db.AzureCosts
                            join snapshot in db.AzureCostSnapshots on cost.SnapshotId equals snapshot.Id
                            where cost.CustomerId == customer.Id && snapshot.Month == month && snapshot.Billed
                            group cost by new { snapshot.SyncedAt, snapshot.DataThrough, snapshot.Currency } into g
                            select new { g.Key.SyncedAt, g.Key.DataThrough, g.Key.Currency, Sum = g.Sum(c => c.Cost) })
            .SingleOrDefaultAsync(token);
        if (billed == null) return new(null, null, null, null);
        var rate = Pricing.AzureMarkup(customer, await db.BillingSettings.AsNoTracking().SingleAsync(token));
        return new(billed.SyncedAt, billed.DataThrough, billed.Currency,
            rate == null ? null : Pricing.RoundPrice(billed.Sum * (1 + rate.Value / 100)));
    }
}

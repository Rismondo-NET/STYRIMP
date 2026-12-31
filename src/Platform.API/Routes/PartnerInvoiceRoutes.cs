using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Platform.API.Services;
using Platform.API.Services.Billing;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Models;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;

namespace Platform.API.Routes;

public static class PartnerInvoiceRoutes
{
    private sealed record Settings(int? Revision, bool? Enabled);
    private sealed record Run(int? Revision, string? InvoiceNumber, DateOnly? InvoiceDate);

    public static void MapPartnerInvoiceRoutes(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin/billing/partner-invoices").RequireAuthorization();
        admin.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            if (!http.GetRequiredResolvedRequestContext().Roles.Contains("Partner.Admin", StringComparer.Ordinal))
                return Results.Json(new { message = "Only partner administrators can read partner invoices." }, statusCode: 403);
            return await BillingRoutes.HandleAsync(context, next);
        });
        admin.MapGet("/sync", async (PlatformDbContext db, CancellationToken token) =>
            await Status(db, await db.Set<PartnerInvoiceSync>().AsNoTracking().SingleAsync(token), token));
        admin.MapPut("/sync", async (HttpContext http, PlatformDbContext db, IAuditService audit, CancellationToken token) =>
        {
            var input = await BillingRoutes.ReadAsync<Settings>(http, token);
            if (input.Enabled is not bool enabled) throw new BillingError("Choose whether to import partner invoices.");
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var state = await Locked(db, input.Revision, token);
            if (state.Enabled != enabled)
            {
                PartnerInvoiceJob.Reset(state);
                state.Enabled = enabled;
                state.Revision++;
                state.NextAttemptAt = enabled ? DateTimeOffset.UtcNow : null;
                await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "billing.partner_invoice.settings",
                    "partner_invoice", null, "success", new { enabled, state.Revision }, token);
                await tx.CommitAsync(token);
            }
            return await Status(db, state, token);
        });
        admin.MapPost("/sync/run", async (HttpContext http, PlatformDbContext db, IAuditService audit, IConfiguration config, CancellationToken token) =>
        {
            var input = await BillingRoutes.ReadAsync<Run>(http, token);
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var state = await Locked(db, input.Revision, token);
            var now = DateTimeOffset.UtcNow;
            if (!config.GetValue("Hangfire:ServerEnabled", true)) throw new BillingError("Enable background jobs first.", 409);
            if (!state.Enabled || state.PollAt > now || state.InvoiceNumber != null || state.RequestedAt != null ||
                state.LastAttemptAt > now.AddMinutes(-1) ||
                !await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(751403892) AS \"Value\"").SingleAsync(token))
                throw new BillingError("Enable sync and wait for the current export or Microsoft delay to finish.", 409);
            if (input.InvoiceNumber != null || input.InvoiceDate != null)
            {
                if (input.InvoiceNumber == null || !InvoiceHeader.Valid(input.InvoiceNumber) || input.InvoiceDate is not DateOnly day ||
                    day < Regions.Month.AddMonths(-23) || day > DateOnly.FromDateTime(now.UtcDateTime))
                    throw new BillingError("Enter the invoice number and issue date within the last 24 months.");
                if (state.ExcludedNumbers.Contains(input.InvoiceNumber, StringComparer.OrdinalIgnoreCase))
                    throw new BillingError("Choose a supported invoice or amendment from Partner Center.");
                var prior = await PartnerInvoiceImport.Stored(db, input.InvoiceNumber, token);
                if (prior != null && prior.InvoiceDate != day) throw new BillingError("Check the original invoice date.");
                // A stored mismatch is compared with its listed amount again.
                var expected = prior?.Complete == true
                    ? prior.MatchedAmount == "subtotal" ? prior.Subtotal : prior.Total : prior?.ListedAmount;
                if (prior != null && expected == null)
                    throw new BillingError("STYRIMP already has lines of this invoice and no listed amount to check new ones against. " +
                        "Choose Check now: it reads the invoice again while Microsoft's list shows it.", 409);
                state.InvoiceNumber = prior?.InvoiceNumber ?? input.InvoiceNumber;
                state.InvoiceDate = day;
                state.Currency = prior?.Currency;
                state.ExpectedTotal = expected;
            }
            else state.FailedInvoices = [];
            state.RequestedAt = state.NextAttemptAt = now;
            state.Revision++;
            await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "billing.partner_invoice.requested",
                "partner_invoice", null, "success", new { manual = input.InvoiceNumber != null }, token);
            await tx.CommitAsync(token);
            return Results.Accepted();
        });
        admin.MapGet("", async (PlatformDbContext db, CancellationToken token) =>
        {
            var rows = await db.Set<PartnerInvoice>().AsNoTracking().OrderByDescending(i => i.InvoiceDate).ThenBy(i => i.InvoiceNumber).ToListAsync(token);
            var copies = PartnerInvoice.Copies(rows);
            foreach (var row in rows) row.CopyOf = copies.GetValueOrDefault(row.InvoiceNumber);
            return rows;
        });
        admin.MapGet("/unusual", async (DateOnly month, PlatformDbContext db, CancellationToken token) =>
        {
            if (month.Day != 1 || month >= Regions.Month || month < Regions.Month.AddMonths(-23))
                throw new BillingError("Choose the first day of a closed invoice month within the last 24 months.");
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            return await new PartnerInvoiceReport(db).Unusual(month, token);
        });
        admin.MapGet("/customers/{customerId:guid}/history", async (Guid customerId, string? from, string? to, PlatformDbContext db, CancellationToken token) =>
        {
            var current = Regions.Month;
            var oldest = current.AddMonths(-23);
            static bool Month(string? value, out DateOnly month) => DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out month);
            DateOnly earlier = default, later = default;
            var chosen = from != null || to != null;
            if (chosen && (!Month(from, out earlier) || !Month(to, out later) || earlier >= later || earlier < oldest || later > current))
                throw new BillingError("Choose two different months within the last 24 months, the earlier one first, as YYYY-MM.");
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            if (!await db.Customers.AsNoTracking().AnyAsync(c => c.Id == customerId, token))
                throw new BillingError("Customer not found. Choose a customer from the list.", 404);
            return await new PartnerInvoiceHistory(db).Read(customerId, chosen ? earlier : null, chosen ? later : null, current, token);
        });
        admin.MapGet("/{number}/reconciliation", async (string number, PlatformDbContext db, CancellationToken token) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            return await new PartnerInvoiceReport(db).Reconcile(await Find(db, number, token), token);
        });
        admin.MapGet("/{number}", async (string number, Guid? customerId, Guid? tenantId, string? subscriptionId, string? chargeType,
            int? page, PlatformDbContext db, CancellationToken token) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var invoice = await Find(db, number, token);
            invoice.CopyOf = (await PartnerInvoiceImport.Copies(db, token)).GetValueOrDefault(invoice.InvoiceNumber);
            var rows = Filter(db, number, customerId, tenantId, subscriptionId, chargeType);
            var index = page ?? 1;
            if (index is < 1 or > 15000) throw new BillingError("Choose a valid page number starting at 1.");
            return new { invoice, page = index, total = await rows.CountAsync(token),
                lines = await rows.Skip((index - 1) * 50).Take(50).ToListAsync(token) };
        });
        admin.MapGet("/{number}/csv", async (string number, Guid? customerId, Guid? tenantId, string? subscriptionId, string? chargeType,
            HttpContext http, PlatformDbContext db, IServiceScopeFactory scopes, CancellationToken token) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var invoice = await Find(db, number, token);
            var rows = Filter(db, number, customerId, tenantId, subscriptionId, chargeType);
            var count = await rows.CountAsync(token);
            // Commit the audit before sending any bytes, even if the transfer is interrupted.
            await using var scope = scopes.CreateAsyncScope();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditService>();
            await audit.WriteAsync(null, http.GetRequiredResolvedRequestContext().UserId, "billing.partner_invoice.export",
                "partner_invoice", null, "success", new { count }, token);
            http.Response.ContentType = "text/csv; charset=utf-8";
            http.Response.Headers.ContentDisposition = "attachment; filename=partner-invoice.csv";
            await using var writer = new StreamWriter(http.Response.Body, new UTF8Encoding(true), 65536, true);
            await writer.WriteLineAsync("Invoice,Line,Tenant,Customer,Subscription,Product,SKU,Product name,SKU name,Charge type,Quantity,Billable quantity,Effective unit price,Currency,Subtotal,Tax,Total,Charge start,Charge end,Subscription start,Subscription end,Term,Billing frequency,Order date,Credit reason,Pricing currency,Exchange rate");
            var currency = invoice.Currency;
            await foreach (var l in rows.AsAsyncEnumerable().WithCancellation(token))
            {
                static string Cell(object? value) => value switch
                {
                    string text => LicenseCommerceService.EscapeCsv(text),
                    DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DateTimeOffset time => time.ToString("O", CultureInfo.InvariantCulture),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
                };
                object?[] fields = [number, l.LineNumber, l.TenantId, l.CustomerId, l.SubscriptionId, l.ProductId, l.SkuId,
                    l.ProductName, l.SkuName, l.ChargeType, l.Quantity, l.BillableQuantity, l.EffectiveUnitPrice, currency, l.Subtotal,
                    l.Tax, l.Total, l.ChargeStart, l.ChargeEnd, l.SubscriptionStart, l.SubscriptionEnd, l.Term, l.BillingFrequency,
                    l.OrderDate, l.CreditReason, l.PricingCurrency, l.ExchangeRate];
                await writer.WriteLineAsync(string.Join(',', fields.Select(Cell)));
            }
            await tx.CommitAsync(token);
        });
    }

    private static async Task<PartnerInvoiceSync> Locked(PlatformDbContext db, int? revision, CancellationToken token)
    {
        await PartnerInvoiceJob.Lock(db, token);
        var state = await db.Set<PartnerInvoiceSync>().SingleAsync(token);
        if (state.Revision != revision) throw new BillingError("Settings changed. Refresh and try again.", 409);
        return state;
    }

    private static async Task<object> Status(PlatformDbContext db, PartnerInvoiceSync s, CancellationToken token)
    {
        var mismatches = await db.Set<PartnerInvoice>().AsNoTracking()
            .Where(i => !i.Complete && (i.ListedAmount != null || i.MatchedAmount != null))
            .OrderByDescending(i => i.InvoiceDate).ThenBy(i => i.InvoiceNumber).ToListAsync(token);
        var copies = await PartnerInvoiceImport.Copies(db, token);
        mismatches.RemoveAll(i => copies.ContainsKey(i.InvoiceNumber));
        var failure = s.Problem == null ? null : PartnerInvoiceFailure.Read(s.Problem);
        return new
        {
            s.Enabled, s.Revision, s.LastAttemptAt, s.LastSuccessAt, s.NextAttemptAt, s.PollAt,
            invoiceNumber = failure == null ? s.InvoiceNumber : null,
            state = !s.Enabled ? "off" : failure != null ? "failed" : s.OperationId != null ? "running" :
                s.RequestedAt != null || s.PollAt > DateTimeOffset.UtcNow ? "waiting" : s.LastSuccessAt == null ? "never" : "ok",
            problem = failure?.Problem, message = failure?.Message, stage = failure?.Stage, reason = failure?.Reason,
            nextStep = failure?.NextStep, diagnostic = failure?.Diagnostic,
            mismatches = mismatches.Select(i => new { i.InvoiceNumber, i.Currency, i.InvoiceDate, ListedAmount = i.ListedText,
                i.LineSum, i.ComparedSum, i.Difference, i.WasVerified })
        };
    }

    private static async Task<PartnerInvoice> Find(PlatformDbContext db, string number, CancellationToken token) =>
        await db.Set<PartnerInvoice>().AsNoTracking().SingleOrDefaultAsync(i => i.InvoiceNumber == number, token) ??
            throw new BillingError("Invoice not found. Refresh the invoice list.", 404);

    private static IQueryable<PartnerInvoiceLine> Filter(PlatformDbContext db, string number, Guid? customer, Guid? tenant,
        string? subscription, string? type) => db.Set<PartnerInvoiceLine>().AsNoTracking().Where(l => l.InvoiceNumber == number &&
            (customer == null || l.CustomerId == customer) && (tenant == null || l.TenantId == tenant) &&
            (subscription == null || l.SubscriptionId == subscription) && (type == null || l.ChargeType.ToLower() == type.ToLower())).OrderBy(l => l.LineNumber);
}

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Platform.Core.Entities;
using Platform.Core.Infrastructure;
using Platform.Core.Modules.Customers;
using Platform.Core.Services;
using static Platform.API.Services.Billing.AzureBillingClient;

namespace Platform.API.Services.Billing;

internal sealed class PartnerInvoiceImport(PlatformDbContext db, IAuditService audit)
{
    internal static decimal Number(string text, string key = "Total")
    {
        try { return InvoiceHeader.NumberValue(text); }
        catch (Exception ex) when (ex is FormatException or OverflowException) { throw Invalid("amount." + key); }
    }

    internal static PartnerInvoiceLine Parse(ReadOnlyMemory<byte> bytes, PartnerInvoice invoice, Guid partner)
    {
        try { return ReadLine(bytes, invoice, partner); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw Invalid("row-json"); }
    }

    private static PartnerInvoiceLine ReadLine(ReadOnlyMemory<byte> bytes, PartnerInvoice invoice, Guid partner)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;
        string Field(string key)
        {
            if (!root.TryGetProperty(key, out var item) || item.ValueKind == JsonValueKind.Null) return "";
            if (item.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) throw Invalid("type." + key);
            var text = item.ValueKind == JsonValueKind.Number ? item.GetRawText() : item.GetString()!.Trim();
            if (text.Length > 400 || text.Any(char.IsControl) || text.Contains("://") ||
                text.Contains("sig=", StringComparison.OrdinalIgnoreCase)) throw Invalid("text." + key);
            return text;
        }
        decimal? Optional(string key) => Field(key) is { Length: > 0 } text ? Number(text, key) : null;
        decimal Amount(string key)
        {
            var value = Optional(key) ?? throw Invalid("amount." + key);
            // Reserve enough digits to sum every row without rounding.
            if (value is <= -1e10m or >= 1e10m || decimal.Round(value, 12) != value) throw Invalid("amount." + key);
            return value;
        }
        DateTimeOffset? Time(string key) => Field(key) is not { Length: > 0 } text ? null :
            DateTimeOffset.TryParseExact(text, AzureCostImport.Dates, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : throw Invalid("date." + key);
        DateOnly? Day(string key) => Time(key) is { } time ? DateOnly.FromDateTime(time.UtcDateTime) : null;
        bool Adjusted(string key) => root.TryGetProperty(key, out var field) && field.ValueKind != JsonValueKind.Null &&
            field.ToString().Trim() is not ("" or "[]");
        var currency = Field("Currency");
        // Microsoft's export can spell the number with another case than its list.
        if (!string.Equals(Field("InvoiceNumber"), invoice.InvoiceNumber, StringComparison.OrdinalIgnoreCase)) throw Invalid("identity.InvoiceNumber");
        if (!Guid.TryParse(Field("PartnerId"), out var supplier) || supplier != partner) throw Invalid("identity.PartnerId");
        if (!Guid.TryParse(Field("CustomerId"), out var tenant) || tenant == Guid.Empty) throw Invalid("identity.CustomerId");
        if (!Regex.IsMatch(currency, @"\A[A-Z]{3}\z")) throw Invalid("currency.Currency");
        if (invoice.Currency != "" && currency != invoice.Currency) throw Invalid("currency-mismatch.Currency");
        if (Field("ChargeType") == "") throw Invalid("text.ChargeType");
        if (++invoice.LineCount > PriceListReader.MaxRows) throw Invalid("file-limit");
        invoice.Currency = currency;
        var line = new PartnerInvoiceLine
        {
            InvoiceNumber = invoice.InvoiceNumber, LineNumber = invoice.LineCount, TenantId = tenant,
            SubscriptionId = Field("SubscriptionId"), ProductId = Field("ProductId"), SkuId = Field("SkuId"),
            ProductName = Field("ProductName"), SkuName = Field("SkuName"), ChargeType = Field("ChargeType"),
            Quantity = Optional("Quantity"), BillableQuantity = Optional("BillableQuantity"),
            EffectiveUnitPrice = Optional("EffectiveUnitPrice"), Subtotal = Amount("Subtotal"), Tax = Amount("TaxTotal"),
            Total = Amount("Total"), ChargeStart = Day("ChargeStartDate"), ChargeEnd = Day("ChargeEndDate"),
            SubscriptionStart = Day("SubscriptionStartDate"), SubscriptionEnd = Day("SubscriptionEndDate"),
            Term = Field("TermAndBillingCycle"), BillingFrequency = Field("BillingFrequency"), OrderDate = Time("OrderDate"),
            CreditReason = Field("CreditReasonCode"), PricingCurrency = Field("PricingCurrency"), ExchangeRate = Optional("PCToBCExchangeRate"),
            Adjustment = Adjusted("PromotionId") || Adjusted("PriceBenefits") || Adjusted("PriceAdjustmentDescription") ||
                Adjusted("ProductQualifiers") ? "adjusted" : ""
        };
        if (line.PricingCurrency != "" && !Regex.IsMatch(line.PricingCurrency, @"\A[A-Z]{3}\z")) throw Invalid("currency.PricingCurrency");
        if (Math.Abs(line.Subtotal + line.Tax - line.Total) > .02m) throw Invalid("row-amounts");
        if (line.ChargeStart > line.ChargeEnd) throw Invalid("charge-period");
        if (line.SubscriptionStart > line.SubscriptionEnd) throw Invalid("subscription-period");
        invoice.Subtotal += line.Subtotal;
        invoice.Tax += line.Tax;
        invoice.Total += line.Total;
        return line;
    }

    /// <summary>The stored row that counts for a number, whatever its spelling.</summary>
    internal static async Task<PartnerInvoice?> Stored(PlatformDbContext db, string number, CancellationToken token) =>
        PartnerInvoice.Ranked(await db.Set<PartnerInvoice>().AsNoTracking()
            .Where(x => x.InvoiceNumber.ToLower() == number.ToLower()).ToListAsync(token)).FirstOrDefault();

    /// <summary>The rows that do not count. Every reader of amounts leaves them out.</summary>
    internal static async Task<Dictionary<string, string>> Copies(PlatformDbContext db, CancellationToken token) =>
        PartnerInvoice.Copies(await db.Set<PartnerInvoice>().AsNoTracking().ToListAsync(token));

    /// <summary>
    /// Takes the verification and both marks from every row that does not count, and keeps its lines. The caller
    /// holds the row lock in its own transaction.
    /// </summary>
    internal static async Task CountOnce(PlatformDbContext db, IAuditService audit, CancellationToken token)
    {
        var extra = (await Copies(db, token)).Keys.ToArray();
        var changed = await db.Set<PartnerInvoice>()
            .Where(x => extra.Contains(x.InvoiceNumber) && (x.Complete || x.MatchedAmount != null || x.ListedAmount != null))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Complete, false)
                .SetProperty(x => x.MatchedAmount, (string?)null).SetProperty(x => x.ListedAmount, (decimal?)null), token);
        if (changed > 0)
            await audit.WriteAsync(null, null, "billing.partner_invoice.invalidated", "partner_invoice", null,
                "success", new { invoices = changed, duplicates = true }, token);
    }

    internal async Task Publish(IEnumerable<Stream> parts, Guid partner, PartnerInvoiceSync state, CancellationToken token)
    {
        var invoice = new PartnerInvoice { InvoiceNumber = state.InvoiceNumber!, InvoiceDate = state.InvoiceDate!.Value,
            Currency = state.Currency ?? "", Complete = state.ExpectedTotal.HasValue, ImportedAt = DateTimeOffset.UtcNow };
        var customers = await db.Customers.Select(x => new { x.Id, x.TenantId }).ToListAsync(token);
        var tenants = new Dictionary<Guid, Guid>();
        foreach (var customer in customers)
            if (Guid.TryParse(customer.TenantId, out var tenant) && !tenants.TryAdd(tenant, customer.Id))
                throw Invalid("tenant-duplicate");
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlRawAsync("CREATE TEMP TABLE invoice_batch (LIKE partner_invoice_lines) ON COMMIT DROP", token);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        using (var copy = connection.BeginBinaryImport("""
            COPY invoice_batch (invoice_number,line_number,tenant_id,customer_id,subscription_id,product_id,sku_id,
                product_name,sku_name,charge_type,quantity,billable_quantity,effective_unit_price,subtotal,tax,total,
                charge_start,charge_end,subscription_start,subscription_end,term,billing_frequency,order_date,credit_reason,
                pricing_currency,exchange_rate,adjustment) FROM STDIN (FORMAT BINARY)
            """))
        {
            foreach (var part in parts)
            {
                var before = invoice.LineCount;
                AzureCostImport.Read(part, bytes =>
                {
                    if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
                    if (bytes.Span.Trim(" \t\r"u8).IsEmpty) return;
                    var l = Parse(bytes, invoice, partner);
                    copy.StartRow();
                    copy.Write(l.InvoiceNumber); copy.Write(l.LineNumber); copy.Write(l.TenantId);
                    if (tenants.TryGetValue(l.TenantId, out var customer)) copy.Write(customer); else copy.WriteNull();
                    copy.Write(l.SubscriptionId); copy.Write(l.ProductId); copy.Write(l.SkuId);
                    copy.Write(l.ProductName); copy.Write(l.SkuName); copy.Write(l.ChargeType);
                    copy.Write(l.Quantity); copy.Write(l.BillableQuantity); copy.Write(l.EffectiveUnitPrice);
                    copy.Write(l.Subtotal); copy.Write(l.Tax); copy.Write(l.Total);
                    copy.Write(l.ChargeStart); copy.Write(l.ChargeEnd); copy.Write(l.SubscriptionStart); copy.Write(l.SubscriptionEnd);
                    copy.Write(l.Term); copy.Write(l.BillingFrequency); copy.Write(l.OrderDate); copy.Write(l.CreditReason);
                    copy.Write(l.PricingCurrency); copy.Write(l.ExchangeRate); copy.Write(l.Adjustment);
                }, token);
                if (before == invoice.LineCount) throw Invalid("file-empty");
            }
            copy.Complete();
        }
        await PartnerInvoiceJob.Lock(db, token);
        await PartnerInvoiceJob.Check(db, state.Revision, token);
        // One number in another spelling is the same invoice. It keeps the spelling already stored.
        var existing = await Stored(db, invoice.InvoiceNumber, token);
        if (existing != null && existing.InvoiceNumber != invoice.InvoiceNumber)
        {
            invoice.InvoiceNumber = existing.InvoiceNumber;
            await db.Database.ExecuteSqlAsync($"UPDATE invoice_batch SET invoice_number = {existing.InvoiceNumber}", token);
        }
        var prior = db.Set<PartnerInvoice>().Where(x => x.InvoiceNumber == invoice.InvoiceNumber);
        // Stored lines are replaced only by an export that adds up to the listed amount. Without that amount
        // nothing can show it, whatever the row says about itself.
        if (existing != null && !state.ExpectedTotal.HasValue) throw Invalid("replacement");
        invoice.MatchedAmount = state.ExpectedTotal == invoice.Total ? "total" :
            state.ExpectedTotal == invoice.Subtotal ? "subtotal" : null;
        if (invoice.LineCount == 0) throw Invalid("no-files");
        // Every part was read and every line is valid. Only the sums differ from the listed amount.
        var mismatch = state.ExpectedTotal.HasValue && invoice.MatchedAmount == null;
        if (mismatch)
        {
            var expected = state.ExpectedTotal!.Value;
            // A verified invoice stays as it is: such an export is a failure, not a change of its state.
            if (PartnerInvoice.Implausible(expected) || existing?.Complete == true)
            {
                // Compare both candidates. A header beyond any possible sum can overflow decimal subtraction.
                var gap = PartnerInvoice.Implausible(expected) ? 2m : Math.Min(Math.Abs(expected - invoice.Total), Math.Abs(expected - invoice.Subtotal));
                var size = gap <= .05m ? "small" : gap <= 1m ? "medium" : "large";
                throw Invalid("invoice-total." + size + (invoice.LineCount == 1 ? ".one" : ".several"));
            }
            invoice.Complete = false;
            invoice.ListedAmount = expected;
        }
        if (invoice.InvoiceDate < Regions.Month.AddMonths(-23)) throw Invalid("invoice-old");
        // Microsoft may correct the date, currency or lines of an invoice. A verified one first has to be marked
        // unverified by the list.
        if (!mismatch && existing is { Complete: true } && (existing.InvoiceDate != invoice.InvoiceDate ||
                existing.Currency != invoice.Currency || existing.LineCount > invoice.LineCount))
            throw Invalid("replacement");
        var keep = mismatch && existing != null;
        if (keep)
        {
            // Only the listed amount follows. It is compared with the stored lines, so never across currencies.
            var listed = existing!.InvoiceDate == invoice.InvoiceDate && existing.Currency == invoice.Currency &&
                invoice.ListedAmount != existing.Subtotal && invoice.ListedAmount != existing.Total ? invoice.ListedAmount : null;
            await prior.ExecuteUpdateAsync(set => set.SetProperty(x => x.ListedAmount, listed), token);
        }
        else
        {
            await prior.ExecuteDeleteAsync(token);
            db.Add(invoice);
            await db.SaveChangesAsync(token);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO partner_invoice_lines SELECT * FROM invoice_batch", token);
        }
        await CountOnce(db, audit, token);
        // A manual retry can verify a previously failed invoice before the daily reset.
        // Change only this number, in the database: the daily reset can run during a download, and a list read
        // before it would bring other entries back. Never restore comparison for an unverified import.
        var held = PartnerInvoiceJob.Held(invoice.InvoiceNumber);
        if (invoice.Complete || mismatch)
        {
            await db.Database.ExecuteSqlAsync($"""
                UPDATE partner_invoice_sync SET failed_invoices = ARRAY(
                    SELECT n FROM unnest(failed_invoices) WITH ORDINALITY AS f(n, i)
                    WHERE lower(n) NOT IN (lower({invoice.InvoiceNumber}), lower({held})) ORDER BY i)
                WHERE id = {state.Id}
                """, token);
            // A mismatch is tried again after the daily reset or Check now, as a refused one was. Its mark differs
            // from a failure, so a later failed attempt for the same invoice stays visible.
            if (mismatch)
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE partner_invoice_sync SET failed_invoices = array_append(failed_invoices, {held}) WHERE id = {state.Id}
                    """, token);
        }
        var month = invoice.InvoiceDate.AddDays(1 - invoice.InvoiceDate.Day);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE partner_invoice_sync SET covered_months = array_remove(covered_months, {month}) WHERE id = {state.Id}
            """, token);
        var now = DateTimeOffset.UtcNow;
        // "Last successful import" never moves for an invoice that could not be verified.
        if (!mismatch) state.LastSuccessAt = now;
        state.NextAttemptAt = now.AddMinutes(5);
        PartnerInvoiceJob.Reset(state);
        await audit.WriteAsync(null, null, mismatch ? "billing.partner_invoice.unverified" : "billing.partner_invoice.imported",
            "partner_invoice", null, "success", new { invoice.LineCount, invoice.Complete,
                outcome = keep ? "storedLinesKept" : mismatch ? "amountMismatch" : invoice.Complete ? "verified" : "notListed" }, token);
        await tx.CommitAsync(token);
    }
}

using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Platform.Core.Entities;

[Table("partner_invoices"), PrimaryKey(nameof(InvoiceNumber))]
public sealed class PartnerInvoice
{
    [Column("invoice_number")] public string InvoiceNumber { get; set; } = "";
    [Column("currency")] public string Currency { get; set; } = "";
    [Column("invoice_date")] public DateOnly InvoiceDate { get; set; }
    [Column("line_count")] public int LineCount { get; set; }
    [Column("subtotal")] public decimal Subtotal { get; set; }
    [Column("tax")] public decimal Tax { get; set; }
    [Column("total")] public decimal Total { get; set; }
    [Column("imported_at")] public DateTimeOffset ImportedAt { get; set; }
    [Column("complete")] public bool Complete { get; set; }
    /// <summary>
    /// The sum the lines added up to when they were verified. It stays when the list changes afterwards and the
    /// lines are kept, so only <see cref="Complete"/> says that they are verified now.
    /// </summary>
    [Column("matched_amount"), JsonIgnore] public string? MatchedAmount { get; set; }
    /// <summary>
    /// The amount Microsoft lists, kept only when the lines do not add up to it. Such an invoice is never
    /// <see cref="Complete"/>, so every reader of verified figures, also an older version, leaves it out.
    /// </summary>
    [Column("listed_amount"), JsonIgnore] public decimal? ListedAmount { get; set; }

    /// <summary>The number of the copy that counts, when this row is a second spelling of it. Not stored.</summary>
    [NotMapped] public string? CopyOf { get; set; }

    /// <summary>
    /// The rows of one number, the one that counts first: verified, then verified before, then the newest. An
    /// earlier version could store one number in two spellings.
    /// </summary>
    public static IOrderedEnumerable<PartnerInvoice> Ranked(IEnumerable<PartnerInvoice> rows) =>
        rows.OrderByDescending(x => x.Complete).ThenByDescending(x => x.MatchedAmount != null)
            .ThenByDescending(x => x.ImportedAt).ThenBy(x => x.InvoiceNumber, StringComparer.Ordinal);

    /// <summary>Every row that does not count, with the number of the one that does.</summary>
    public static Dictionary<string, string> Copies(IEnumerable<PartnerInvoice> rows) => rows
        .GroupBy(x => x.InvoiceNumber, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
        .Select(g => Ranked(g).ToArray())
        .SelectMany(g => g.Skip(1).Select(x => (x.InvoiceNumber, Counted: g[0].InvoiceNumber)))
        .ToDictionary(x => x.InvoiceNumber, x => x.Counted, StringComparer.Ordinal);

    // Get-only properties are not stored. Amounts of a comparison are exact decimal text: a JSON number loses
    // digits in a browser, and a difference must never read as zero.
    [JsonPropertyName("matchedAmount")] public string? VerifiedSum => Complete ? MatchedAmount : null;
    /// <summary>Not verified now, but these lines were verified before the list changed.</summary>
    public bool WasVerified => !Complete && MatchedAmount != null;
    [JsonPropertyName("listedAmount")] public string? ListedText => ListedAmount is { } listed ? Text(Units(listed)) : null;
    /// <summary>
    /// The sum of the lines shown beside the listed amount: the verified one, otherwise the closer one, "total"
    /// (with tax) when both are as close.
    /// </summary>
    public string? ComparedSum => WasVerified ? MatchedAmount : ListedAmount is not { } listed || Complete ? null :
        BigInteger.Abs(Units(listed) - Units(Subtotal)) < BigInteger.Abs(Units(listed) - Units(Total)) ? "subtotal" : "total";
    public string? LineSum => Compared is { } sum ? Text(Units(sum)) : null;
    /// <summary>Listed amount minus the sum of the lines, exact, in the currency of the invoice.</summary>
    public string? Difference => ListedAmount is { } listed && Compared is { } sum ? Text(Units(listed) - Units(sum)) : null;
    private decimal? Compared => ComparedSum switch { "total" => Total, "subtotal" => Subtotal, _ => null };

    // A decimal has at most 28 places. Whole units of the last one subtract without rounding, which decimal does
    // not when the result needs more digits than it holds.
    private static BigInteger Units(decimal value)
    {
        var bits = decimal.GetBits(value);
        var units = (((new BigInteger((uint)bits[2]) << 32) | (uint)bits[1]) << 32 | (uint)bits[0]) * BigInteger.Pow(10, 28 - value.Scale);
        return value < 0 ? -units : units;
    }

    private static string Text(BigInteger units)
    {
        var digits = BigInteger.Abs(units).ToString(CultureInfo.InvariantCulture).PadLeft(29, '0');
        var fraction = digits[^28..].TrimEnd('0');
        return (units.Sign < 0 ? "-" : "") + digits[..^28] + (fraction == "" ? "" : "." + fraction);
    }

    /// <summary>A listed amount beyond any possible sum of lines. It is never stored.</summary>
    public static bool Implausible(decimal listed) => Math.Abs(listed) > 1e16m;
}

[Table("partner_invoice_lines"), PrimaryKey(nameof(InvoiceNumber), nameof(LineNumber))]
public sealed class PartnerInvoiceLine
{
    [Column("invoice_number")] public string InvoiceNumber { get; set; } = "";
    [Column("line_number")] public int LineNumber { get; set; }
    [Column("tenant_id")] public Guid TenantId { get; set; }
    [Column("customer_id")] public Guid? CustomerId { get; set; }
    [Column("subscription_id")] public string SubscriptionId { get; set; } = "";
    [Column("product_id")] public string ProductId { get; set; } = "";
    [Column("sku_id")] public string SkuId { get; set; } = "";
    [Column("product_name")] public string ProductName { get; set; } = "";
    [Column("sku_name")] public string SkuName { get; set; } = "";
    [Column("charge_type")] public string ChargeType { get; set; } = "";
    [Column("quantity")] public decimal? Quantity { get; set; }
    [Column("billable_quantity")] public decimal? BillableQuantity { get; set; }
    [Column("effective_unit_price")] public decimal? EffectiveUnitPrice { get; set; }
    [Column("subtotal")] public decimal Subtotal { get; set; }
    [Column("tax")] public decimal Tax { get; set; }
    [Column("total")] public decimal Total { get; set; }
    [Column("charge_start")] public DateOnly? ChargeStart { get; set; }
    [Column("charge_end")] public DateOnly? ChargeEnd { get; set; }
    [Column("subscription_start")] public DateOnly? SubscriptionStart { get; set; }
    [Column("subscription_end")] public DateOnly? SubscriptionEnd { get; set; }
    [Column("term")] public string Term { get; set; } = "";
    [Column("billing_frequency")] public string BillingFrequency { get; set; } = "";
    [Column("order_date")] public DateTimeOffset? OrderDate { get; set; }
    [Column("credit_reason")] public string CreditReason { get; set; } = "";
    [Column("pricing_currency")] public string PricingCurrency { get; set; } = "";
    [Column("exchange_rate")] public decimal? ExchangeRate { get; set; }
    [Column("adjustment")] public string Adjustment { get; set; } = "";
}

[Table("partner_invoice_sync"), PrimaryKey(nameof(Id))]
public sealed class PartnerInvoiceSync
{
    [Column("id")] public int Id { get; set; } = 1;
    [Column("revision")] public int Revision { get; set; }
    [Column("enabled")] public bool Enabled { get; set; }
    [Column("last_attempt_at")] public DateTimeOffset? LastAttemptAt { get; set; }
    [Column("last_success_at")] public DateTimeOffset? LastSuccessAt { get; set; }
    [Column("next_attempt_at")] public DateTimeOffset? NextAttemptAt { get; set; }
    [Column("poll_at")] public DateTimeOffset? PollAt { get; set; }
    [Column("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [Column("requested_at")] public DateTimeOffset? RequestedAt { get; set; }
    [Column("problem")] public string? Problem { get; set; }
    [Column("invoice_number")] public string? InvoiceNumber { get; set; }
    [Column("currency")] public string? Currency { get; set; }
    [Column("operation_id")] public string? OperationId { get; set; }
    [Column("invoice_date")] public DateOnly? InvoiceDate { get; set; }
    [Column("last_maintenance")] public DateOnly? LastMaintenance { get; set; }
    [Column("expected_total")] public decimal? ExpectedTotal { get; set; }
    [Column("covered_months")] public DateOnly[] CoveredMonths { get; set; } = [];
    [Column("legacy_months")] public DateOnly[] LegacyMonths { get; set; } = [];
    [Column("excluded_numbers")] public string[] ExcludedNumbers { get; set; } = [];
    [Column("failed_invoices")] public string[] FailedInvoices { get; set; } = [];
}

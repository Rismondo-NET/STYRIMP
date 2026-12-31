using System.ComponentModel.DataAnnotations.Schema;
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
    [Column("matched_amount")] public string? MatchedAmount { get; set; }
    /// <summary>
    /// The amount Microsoft listed, kept only when the lines do not add up to it. Such an invoice is never
    /// <see cref="Complete"/>, so every reader of verified figures, also an older version, leaves it out.
    /// </summary>
    [Column("listed_amount")] public decimal? ListedAmount { get; set; }

    // Get-only properties are not stored. They describe a mismatch and are null without one.
    /// <summary>The sum of the lines closer to the listed amount, "total" (with tax) when both are as close.</summary>
    public string? ComparedSum => ListedAmount is not { } listed || Complete ? null :
        Math.Abs(listed - Subtotal) < Math.Abs(listed - Total) ? "subtotal" : "total";
    public decimal? LineSum => ComparedSum switch { "total" => Total, "subtotal" => Subtotal, _ => null };
    /// <summary>Listed amount minus the sum of the lines, in the currency of the invoice.</summary>
    public decimal? Difference => ListedAmount - LineSum;

    /// <summary>A listed amount beyond any possible sum of lines. It could overflow a subtraction and is never stored.</summary>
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

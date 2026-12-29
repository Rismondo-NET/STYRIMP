using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Platform.Core.Entities;

[Table("billing_settings")]
public sealed class BillingSettings
{
    [Column("id")] public int Id { get; set; } = 1;
    [Column("market")] public string Market { get; set; } = "AT";
    [Column("currency")] public string Currency { get; set; } = "EUR";
    [Column("markup_percent"), Precision(6, 2)] public decimal? MarkupPercent { get; set; }
    [Column("azure_markup_percent"), Precision(6, 2)] public decimal? AzureMarkupPercent { get; set; }
    [Column("sync_status")] public string? SyncStatus { get; set; }
    [Column("sync_warning")] public string? SyncWarning { get; set; }
    [Column("last_success_at")] public DateTimeOffset? LastSuccessAt { get; set; }
    [Column("retry_after")] public DateTimeOffset? RetryAfter { get; set; }
    [Column("refresh_requested_at")] public DateTimeOffset? RefreshRequestedAt { get; set; }
}

[Table("price_list_uploads")]
public sealed class PriceListUpload
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("market")] public required string Market { get; set; }
    [Column("month")] public DateOnly Month { get; set; }
    [Column("file_name")] public required string FileName { get; set; }
    [Column("sha256")] public required string Sha256 { get; set; }
    [Column("uploaded_by")] public Guid? UploadedBy { get; set; }
    [Column("uploaded_at")] public DateTimeOffset UploadedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("automatic")] public bool Automatic { get; set; }
    [Column("last_checked_at")] public DateTimeOffset? LastCheckedAt { get; set; }
    [Column("row_count")] public int RowCount { get; set; }
    [Column("active")] public bool Active { get; set; }
    [Column("status")] public string Status { get; set; } = "pending";
    [Column("user_error_reason")] public string? UserErrorReason { get; set; }
}

[Table("price_list_items"), PrimaryKey(nameof(UploadId), nameof(RowNumber))]
public sealed class PriceListItem
{
    [Column("upload_id")] public Guid UploadId { get; set; }
    [Column("row_number")] public int RowNumber { get; set; }
    [Column("market")] public required string Market { get; set; }
    [Column("product_id")] public required string ProductId { get; set; }
    [Column("sku_id")] public required string SkuId { get; set; }
    [Column("term_duration")] public required string TermDuration { get; set; }
    [Column("billing_plan")] public required string BillingPlan { get; set; }
    [Column("segment")] public required string Segment { get; set; }
    [Column("currency")] public required string Currency { get; set; }
    [Column("effective_start")] public DateOnly EffectiveStart { get; set; }
    [Column("effective_end")] public DateOnly? EffectiveEnd { get; set; }
    [Column("unit_price"), Precision(20, 8)] public decimal UnitPrice { get; set; }
    [Column("erp_price"), Precision(20, 8)] public decimal? ErpPrice { get; set; }
    [Column("tier_min")] public int? TierMin { get; set; }
    [Column("tier_max")] public int? TierMax { get; set; }
}

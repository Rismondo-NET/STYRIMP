using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Platform.Core.Entities;

[Table("azure_cost_uploads")]
public sealed class AzureCostUpload
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("month")] public DateOnly Month { get; set; }
    [Column("billed")] public bool Billed { get; set; }
    [Column("currency")] public required string Currency { get; set; }
    [Column("file_name")] public required string FileName { get; set; }
    [Column("sha256")] public required string Sha256 { get; set; }
    [Column("uploaded_by")] public Guid UploadedBy { get; set; }
    [Column("uploaded_at")] public DateTimeOffset UploadedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("row_count")] public int RowCount { get; set; }
    [Column("unmatched_customers")] public int UnmatchedCustomers { get; set; }
    [Column("data_through")] public DateOnly DataThrough { get; set; }
    [Column("active")] public bool Active { get; set; }
}

[Table("azure_costs"), PrimaryKey(nameof(UploadId), nameof(CustomerId), nameof(AzureSubscriptionId), nameof(UsageDate), nameof(Service))]
public sealed class AzureCost
{
    [Column("upload_id")] public Guid UploadId { get; set; }
    [Column("customer_id")] public Guid CustomerId { get; set; }
    [Column("azure_subscription_id")] public Guid AzureSubscriptionId { get; set; }
    [Column("usage_date")] public DateOnly UsageDate { get; set; }
    [Column("service")] public required string Service { get; set; }
    [Column("subscription_name")] public required string SubscriptionName { get; set; }
    [Column("cost"), Precision(28, 12)] public decimal Cost { get; set; }
}

using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Platform.Core.Entities;

[Table("azure_cost_snapshots")]
public sealed class AzureCostSnapshot
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("month")] public DateOnly Month { get; set; }
    [Column("billed")] public bool Billed { get; set; }
    [Column("currency")] public required string Currency { get; set; }
    [Column("synced_at")] public DateTimeOffset SyncedAt { get; set; }
    [Column("kept_earlier_data")] public bool KeptEarlierData { get; set; }
    [Column("row_count")] public int RowCount { get; set; }
    [Column("unmatched_customers")] public int UnmatchedCustomers { get; set; }
    [Column("data_through")] public DateOnly DataThrough { get; set; }
}

[Table("azure_cost_sync")]
public sealed class AzureCostSync
{
    [Column("id")] public int Id { get; set; } = 1;
    [Column("enabled")] public bool Enabled { get; set; }
    [Column("generation")] public int Generation { get; set; }
    [Column("last_attempt_at")] public DateTimeOffset? LastAttemptAt { get; set; }
    [Column("last_success_at")] public DateTimeOffset? LastSuccessAt { get; set; }
    [Column("next_attempt_at")] public DateTimeOffset? NextAttemptAt { get; set; }
    [Column("requested_at")] public DateTimeOffset? RequestedAt { get; set; }
    [Column("failure_count")] public int FailureCount { get; set; }
    [Column("problem")] public string? Problem { get; set; }
    [Column("user_error_reason")] public string? UserErrorReason { get; set; }
}

[Table("azure_cost_operations"), PrimaryKey(nameof(Period))]
public sealed class AzureCostOperation
{
    [Column("period")] public required string Period { get; set; }
    [Column("operation_id")] public string? OperationId { get; set; }
    [Column("started_at")] public DateTimeOffset? StartedAt { get; set; }
    [Column("completed")] public bool Completed { get; set; }
    /// <summary>Waiting time set by Microsoft. A manual sync respects it.</summary>
    [Column("poll_at")] public DateTimeOffset? PollAt { get; set; }
    /// <summary>Own delay after a failure. A manual sync or the next daily run ends it.</summary>
    [Column("retry_at")] public DateTimeOffset? RetryAt { get; set; }
    [Column("failure_count")] public int FailureCount { get; set; }
    [Column("problem")] public string? Problem { get; set; }
}

[Table("azure_costs"), PrimaryKey(nameof(SnapshotId), nameof(CustomerId), nameof(AzureSubscriptionId), nameof(UsageDate), nameof(Service))]
public sealed class AzureCost
{
    [Column("snapshot_id")] public Guid SnapshotId { get; set; }
    [Column("customer_id")] public Guid CustomerId { get; set; }
    [Column("azure_subscription_id")] public Guid AzureSubscriptionId { get; set; }
    [Column("usage_date")] public DateOnly UsageDate { get; set; }
    [Column("service")] public required string Service { get; set; }
    [Column("subscription_name")] public required string SubscriptionName { get; set; }
    [Column("cost"), Precision(28, 12)] public decimal Cost { get; set; }
}

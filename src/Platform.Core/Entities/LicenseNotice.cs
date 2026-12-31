using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Platform.Core.Entities;

/// <summary>A deadline staff were told about. The unique key keeps the same stage from being mailed twice.</summary>
[Table("license_notices")]
public sealed class LicenseNoticeRecord
{
    [Column("id")] public Guid Id { get; set; }
    /// <summary>Shared by all notices of one mail. Equals <c>notification_outbox.batch_id</c>.</summary>
    [Column("batch_id")] public Guid BatchId { get; set; }
    [Column("customer_id")] public Guid CustomerId { get; set; }
    [Column("partner_center_subscription_id")] public string PartnerCenterSubscriptionId { get; set; } = "";
    [Column("kind")] public string Kind { get; set; } = "";
    [Column("occurrence")] public string Occurrence { get; set; } = "";
    [Column("stage")] public string Stage { get; set; } = "";
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("dismissed_at")] public DateTimeOffset? DismissedAt { get; set; }
    [Column("dismissed_by")] public Guid? DismissedBy { get; set; }

    internal static void Configure(EntityTypeBuilder<LicenseNoticeRecord> entity)
    {
        entity.HasOne<Customer>().WithMany().HasForeignKey(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>().WithMany().HasForeignKey(e => e.DismissedBy).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(e => new { e.CustomerId, e.PartnerCenterSubscriptionId, e.Kind, e.Occurrence, e.Stage }).IsUnique()
            .HasDatabaseName("ux_license_notice");
        entity.HasIndex(e => e.BatchId);
        entity.ToTable(t =>
        {
            t.HasCheckConstraint("ck_license_notice_kind",
                "(kind = 'return_window' AND stage IN ('48h','24h')) OR (kind IN ('renewal','end_of_term') AND stage IN ('30d','7d','1d','0d'))");
            t.HasCheckConstraint("ck_license_notice_key", "length(btrim(partner_center_subscription_id)) > 0 AND length(btrim(occurrence)) > 0");
            t.HasCheckConstraint("ck_license_notice_dismissed", "(dismissed_at IS NULL) = (dismissed_by IS NULL)");
        });
    }
}

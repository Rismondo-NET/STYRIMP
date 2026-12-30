using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("license_commerce_actions")]
public class LicenseCommerceAction
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("customer_id")]
    public Guid CustomerId { get; set; }

    [Column("created_by_user_id")]
    public Guid? CreatedByUserId { get; set; }

    [Column("partner_center_subscription_id")]
    public string? PartnerCenterSubscriptionId { get; set; }

    [Column("action_type")]
    public string ActionType { get; set; } = "buy";

    [Column("status")]
    public string Status { get; set; } = "draft";

    [Column("renewal_date")] public DateOnly? RenewalDate { get; set; }
    [Column("renewal_seats")] public int? RenewalSeats { get; set; }
    [Column("renewal_commitment_start")] public DateTimeOffset? RenewalCommitmentStart { get; set; }
    [Column("renewal_review_at")] public DateTimeOffset? RenewalReviewAt { get; set; }
    [Column("renewal_review_reason"), MaxLength(32)] public string? RenewalReviewReason { get; set; }

    [Column("requested_quantity")]
    public int? RequestedQuantity { get; set; }

    [Column("requested_seat_delta")]
    public int? RequestedSeatDelta { get; set; }

    [Column("target_offer_id")]
    public string? TargetOfferId { get; set; }

    [Column("target_sku_id")]
    public string? TargetSkuId { get; set; }

    [Column("target_azure_subscription_name")]
    public string? TargetAzureSubscriptionName { get; set; }

    [Column("confirmation_note")]
    public string? ConfirmationNote { get; set; }

    [Column("failure_reason")]
    public string? FailureReason { get; set; }

    [Column("provider_write_attempted")]
    public bool ProviderWriteAttempted { get; set; }

    [Column("provider_response_raw")]
    public string? ProviderResponseRaw { get; set; }

    [Column("metadata", TypeName = "jsonb")]
    public string? Metadata { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [Column("executed_at")]
    public DateTimeOffset? ExecutedAt { get; set; }
}

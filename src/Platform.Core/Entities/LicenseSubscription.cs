using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("license_subscriptions")]
public class LicenseSubscription
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("customer_id")]
    public Guid CustomerId { get; set; }

    [Column("partner_center_subscription_id")]
    public string PartnerCenterSubscriptionId { get; set; } = string.Empty;

    [Column("sku_id")]
    public string? SkuId { get; set; }

    [Column("sku_part_number")]
    public string? SkuPartNumber { get; set; }

    [Column("offer_id")]
    public string? OfferId { get; set; }

    [Column("friendly_name")]
    public string? FriendlyName { get; set; }

    [Column("quantity")]
    public int? Quantity { get; set; }

    [Column("status")]
    public string? Status { get; set; }

    [Column("term_duration")]
    public string? TermDuration { get; set; }

    [Column("billing_cycle")]
    public string? BillingCycle { get; set; }

    [Column("auto_renew_enabled")]
    public bool? AutoRenewEnabled { get; set; }

    [System.Text.Json.Serialization.JsonIgnore, Column("commitment_end_at")]
    public DateTimeOffset? CommitmentEndAt { get; set; }

    [Column("is_azure_plan")]
    public bool IsAzurePlan { get; set; }

    [Column("raw_payload", TypeName = "jsonb")]
    public string? RawPayload { get; set; }

    /// <summary>The last read of what happens at the end of the term: action, date, seats and, after a failure, the time of the last attempt. Never the raw answer.</summary>
    [System.Text.Json.Serialization.JsonIgnore, Column("end_of_term", TypeName = "jsonb")]
    public string? EndOfTerm { get; set; }

    [System.Text.Json.Serialization.JsonIgnore, Column("end_of_term_read_at")]
    public DateTimeOffset? EndOfTermReadAt { get; set; }

    [Column("last_seen_at")]
    public DateTimeOffset LastSeenAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

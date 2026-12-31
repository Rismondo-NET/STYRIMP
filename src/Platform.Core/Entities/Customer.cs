using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("customers")]
public class Customer
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public string TenantId { get; set; } = string.Empty;

    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Column("partner_center_id")]
    public string PartnerCenterId { get; set; } = string.Empty;

    [Column("status")]
    public string Status { get; set; } = "active";

    [System.Text.Json.Serialization.JsonIgnore, Column("access_hold")]
    public bool AccessHold { get; set; }

    [System.Text.Json.Serialization.JsonIgnore, Column("portal_sign_in_enabled")]
    public bool PortalSignInEnabled { get; set; }

    [System.Text.Json.Serialization.JsonIgnore, Column("accounting_number")]
    public string? AccountingNumber { get; set; }

    [Column("allowed_modules")]
    public string[] AllowedModules { get; set; } = ["autopilot"];

    [System.Text.Json.Serialization.JsonIgnore, Column("disabled_modules")]
    public string[] DisabledModules { get; set; } = [];

    /// <summary>Staff allowed STYRIMP to make approved Microsoft 365 changes for this customer. Off unless switched on.</summary>
    [System.Text.Json.Serialization.JsonIgnore, Column("m365_writes_enabled")]
    public bool M365WritesEnabled { get; set; }

    /// <summary>Labels that staff use to organise customers. Never part of an answer to a customer.</summary>
    [System.Text.Json.Serialization.JsonIgnore, Column("tags")]
    public string[] Tags { get; set; } = [];

    [Column("autopilot_partner_center_sync_enabled")]
    public bool AutopilotPartnerCenterSyncEnabled { get; set; } = true;

    [Column("licenses_sync_enabled")]
    public bool LicensesSyncEnabled { get; set; } = true;

    [Column("licenses_last_sync_attempt_at")]
    public DateTimeOffset? LicensesLastSyncAttemptAt { get; set; }

    [Column("licenses_last_sync_success_at")]
    public DateTimeOffset? LicensesLastSyncSuccessAt { get; set; }

    [Column("licenses_last_sync_status")]
    public string? LicensesLastSyncStatus { get; set; }

    [Column("licenses_last_sync_error")]
    public string? LicensesLastSyncError { get; set; }

    [Column("licenses_commerce_mode")]
    public string LicensesCommerceMode { get; set; } = "approval_required";

    [System.Text.Json.Serialization.JsonIgnore, Column("billing_market")]
    public string? BillingMarket { get; set; }

    [System.Text.Json.Serialization.JsonIgnore, Column("billing_markup_percent"), Microsoft.EntityFrameworkCore.Precision(6, 2)]
    public decimal? BillingMarkupPercent { get; set; }

    [System.Text.Json.Serialization.JsonIgnore, Column("azure_markup_percent"), Microsoft.EntityFrameworkCore.Precision(6, 2)]
    public decimal? AzureMarkupPercent { get; set; }

    [Column("gdap_expiry")]
    public DateTimeOffset? GdapExpiry { get; set; }

    [Column("pc_last_verified_at")]
    public DateTimeOffset? PcLastVerifiedAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

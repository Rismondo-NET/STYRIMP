using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("autopilot_partner_center_devices")]
public class AutopilotPartnerCenterDevice
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("customer_id")]
    public Guid CustomerId { get; set; }

    [Column("partner_center_device_id")]
    public string PartnerCenterDeviceId { get; set; } = string.Empty;

    [Column("device_group_id")]
    public string DeviceGroupId { get; set; } = string.Empty;

    [Column("device_group_name")]
    public string DeviceGroupName { get; set; } = string.Empty;

    [Column("serial")]
    public string? Serial { get; set; }

    [Column("manufacturer")]
    public string? Manufacturer { get; set; }

    [Column("model")]
    public string? Model { get; set; }

    [Column("windows_product_id")]
    public string? WindowsProductId { get; set; }

    [Column("hardware_hash")]
    public string? HardwareHash { get; set; }

    [Column("uploaded_by")]
    public string? UploadedBy { get; set; }

    [Column("uploaded_date")]
    public DateTimeOffset? UploadedDate { get; set; }

    [Column("profile_id")]
    public string? ProfileId { get; set; }

    [Column("policy_id")]
    public string? PolicyId { get; set; }

    [Column("synced_at")]
    public DateTimeOffset SyncedAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

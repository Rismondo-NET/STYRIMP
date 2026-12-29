using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("autopilot_devices")]
public class AutopilotDevice
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("batch_id")]
    public Guid BatchId { get; set; }

    [Column("serial")]
    public string Serial { get; set; } = string.Empty;

    [Column("manufacturer")]
    public string Manufacturer { get; set; } = string.Empty;

    [Column("model")]
    public string Model { get; set; } = string.Empty;

    [Column("windows_product_id")]
    public string? WindowsProductId { get; set; }

    [Column("hardware_hash")]
    public string HardwareHash { get; set; } = string.Empty;

    [Column("group_tag")]
    public string? GroupTag { get; set; }

    [Column("profile_id")]
    public string? ProfileId { get; set; }

    [Column("import_status")]
    public string ImportStatus { get; set; } = "pending";

    [Column("user_error_reason")]
    public string? UserErrorReason { get; set; }

    [Column("provider_error_raw")]
    public string? ProviderErrorRaw { get; set; }

    [Column("graph_import_id")]
    public string? GraphImportId { get; set; }

    [Column("poll_count")]
    public int PollCount { get; set; } = 0;

    [Column("last_group_tag_updated_at")]
    public DateTimeOffset? LastGroupTagUpdatedAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

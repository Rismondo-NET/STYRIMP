using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("silenced_alerts")]
public sealed class SilencedAlert
{
    [Column("user_id")] public Guid UserId { get; set; }
    [Column("alert_id")] public required string AlertId { get; set; }
    [Column("until")] public DateTimeOffset? Until { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
}

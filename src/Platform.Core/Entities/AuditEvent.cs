using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("audit_events")]
public class AuditEvent
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("customer_id")]
    public Guid? CustomerId { get; set; }

    [Column("user_id")]
    public Guid? UserId { get; set; }

    [Column("action")]
    public string Action { get; set; } = string.Empty;

    [Column("target_type")]
    public string? TargetType { get; set; }

    [Column("target_id")]
    public Guid? TargetId { get; set; }

    [Column("result")]
    public string? Result { get; set; }

    [Column("detail", TypeName = "jsonb")]
    public string? Detail { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
}

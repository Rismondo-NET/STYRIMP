using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("user_roles")]
public class UserRole
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("user_id")]
    public Guid UserId { get; set; }

    [Column("role")]
    public string Role { get; set; } = string.Empty;

    [Column("customer_id")]
    public Guid? CustomerId { get; set; }

    [Column("assigned_at")]
    public DateTimeOffset AssignedAt { get; set; }

    [Column("assigned_by")]
    public Guid? AssignedBy { get; set; }
}

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("users")]
public class User
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("entra_oid")]
    public string EntraOid { get; set; } = string.Empty;

    [Column("home_tenant_id")]
    public string HomeTenantId { get; set; } = string.Empty;

    [Column("customer_id")]
    public Guid? CustomerId { get; set; }

    [Column("display_name")]
    public string DisplayName { get; set; } = string.Empty;

    [Column("email")]
    public string Email { get; set; } = string.Empty;

    [Column("contact_email")]
    public string? ContactEmail { get; set; }

    [Column("guest_suspended_at")]
    public DateTimeOffset? GuestSuspendedAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

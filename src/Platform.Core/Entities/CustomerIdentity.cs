using System.ComponentModel.DataAnnotations.Schema;
using Platform.Core.Modules.CustomerIdentity;

namespace Platform.Core.Entities;

[Table("customer_identities")]
public sealed class CustomerIdentity
{
    [Column("id")]
    public Guid Id { get; set; }

    [Column("customer_id")]
    public Guid CustomerId { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("object_id")]
    public Guid ObjectId { get; set; }

    [Column("user_id")]
    public Guid? UserId { get; set; }

    [Column("status")]
    public IdentityState Status { get; set; }

    [Column("may_request_changes")]
    public bool MayRequestChanges { get; set; }

    [Column("role")]
    public string? Role { get; set; }

    [Column("display_name")]
    public string? DisplayName { get; set; }

    [Column("email")]
    public string? Email { get; set; }

    [Column("requested_at")]
    public DateTimeOffset RequestedAt { get; set; }

    [Column("last_sign_in_at")]
    public DateTimeOffset? LastSignInAt { get; set; }

    [Column("decided_at")]
    public DateTimeOffset? DecidedAt { get; set; }

    [Column("decided_by")]
    public Guid? DecidedBy { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }

    [Column("guest_key")]
    public string? GuestKey { get; set; }

    [Column("guest_home_tenant")]
    public string? GuestHomeTenant { get; set; }

    [Column("guest_blocked")]
    public bool GuestBlocked { get; set; }
}

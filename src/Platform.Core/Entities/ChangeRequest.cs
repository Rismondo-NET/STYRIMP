using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("change_requests")]
public sealed class ChangeRequest
{
    [Column("id")]
    public Guid Id { get; set; }

    [Column("customer_id")]
    public Guid CustomerId { get; set; }

    [Column("created_by_user_id")]
    public Guid CreatedByUserId { get; set; }

    [Column("client_key")]
    public Guid ClientKey { get; set; }

    [Column("kind")]
    public string Kind { get; set; } = "";

    [Column("status")]
    public string Status { get; set; } = "";

    [Column("subject_address")]
    public string SubjectAddress { get; set; } = "";

    [Column("subject_name")]
    public string? SubjectName { get; set; }

    [Column("container_address")]
    public string? ContainerAddress { get; set; }

    [Column("container_name")]
    public string? ContainerName { get; set; }

    [Column("product_id")]
    public string? ProductId { get; set; }

    [Column("product_title")]
    public string? ProductTitle { get; set; }

    [Column("note")]
    public string? Note { get; set; }

    [Column("decided_by")]
    public Guid? DecidedBy { get; set; }

    [Column("decided_at")]
    public DateTimeOffset? DecidedAt { get; set; }

    [Column("reason")]
    public string? Reason { get; set; }

    [Column("completed_by")]
    public Guid? CompletedBy { get; set; }

    [Column("completed_at")]
    public DateTimeOffset? CompletedAt { get; set; }

    [Column("confirmed")]
    public string[] Confirmed { get; set; } = [];

    /// <summary>The request this one reverses.</summary>
    [Column("undo_of")]
    public Guid? UndoOf { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

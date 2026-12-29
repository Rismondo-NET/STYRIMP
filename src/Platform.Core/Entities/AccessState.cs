using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("access_state")]
public sealed class AccessState
{
    [Column("id")] public int Id { get; set; } = 1;
    [Column("installation")] public Guid Installation { get; set; }
    [Column("counter")] public long Counter { get; set; }
    [Column("held_at")] public DateTimeOffset? HeldAt { get; set; }
    [Column("reason")] public string? Reason { get; set; }
    [Column("record_applied")] public bool RecordApplied { get; set; }
    [Column("unmatched")] public string[] Unmatched { get; set; } = [];
    [Column("pending_write")] public bool PendingWrite { get; set; }
    // Counter of the record when the pending write began. A full disk can delay several changes.
    [Column("written")] public long Written { get; set; }
    // Off: an app role in Entra alone does not set up a guest whom STYRIMP does not know yet.
    [Column("new_guests")] public bool NewGuests { get; set; }
}

using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("license_seat_observations")]
public sealed class LicenseSeatObservation
{
    [Column("customer_id")]
    public Guid CustomerId { get; set; }

    [Column("month")]
    public DateOnly Month { get; set; }

    [Column("read_at")]
    public DateTimeOffset ReadAt { get; set; }

    [Column("rows", TypeName = "jsonb")]
    public required string Rows { get; set; }

    [Column("format_version")]
    public short FormatVersion { get; set; }
}

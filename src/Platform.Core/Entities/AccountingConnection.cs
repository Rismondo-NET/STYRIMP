using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Platform.Core.Entities;

[Table("accounting_connection"), PrimaryKey(nameof(Id))]
public sealed class AccountingConnection
{
    [Column("id")] public int Id { get; set; } = 1;
    [Column("address")] public string? Address { get; set; }
    [Column("allow_private_address")] public bool AllowPrivateAddress { get; set; }
    [Column("enabled")] public bool Enabled { get; set; }
    [Column("revision")] public int Revision { get; set; }
    [Column("updated_at")] public DateTimeOffset? UpdatedAt { get; set; }
}

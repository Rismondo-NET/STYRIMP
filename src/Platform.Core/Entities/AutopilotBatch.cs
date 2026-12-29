using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("autopilot_batches")]
public class AutopilotBatch
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("customer_id")]
    public Guid CustomerId { get; set; }

    [Column("uploaded_by")]
    public Guid UploadedBy { get; set; }

    [Column("filename")]
    public string Filename { get; set; } = string.Empty;

    [Column("storage_path")]
    public string StoragePath { get; set; } = string.Empty;

    [Column("status")]
    public string Status { get; set; } = "pending";

    [Column("total")]
    public int Total { get; set; }

    [Column("succeeded")]
    public int Succeeded { get; set; }

    [Column("failed")]
    public int Failed { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}

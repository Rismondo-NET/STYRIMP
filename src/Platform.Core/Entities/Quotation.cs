using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Platform.Core.Entities;

[Table("quotations")]
public sealed class Quotation
{
    [Column("id")] public Guid Id { get; set; }
    [Column("customer_id")] public Guid CustomerId { get; set; }
    [Column("number")] public int Number { get; set; }
    [Column("version")] public int Version { get; set; }
    [Column("status")] public string Status { get; set; } = "draft";
    [Column("currency")] public string Currency { get; set; } = "";
    [Column("items", TypeName = "jsonb")] public string Items { get; set; } = "";
    [Column("price_list_month")] public DateOnly PriceListMonth { get; set; }
    [Column("note")] public string? Note { get; set; }
    [Column("valid_until")] public DateOnly ValidUntil { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("created_by")] public Guid CreatedBy { get; set; }
    [Column("sent_at")] public DateTimeOffset? SentAt { get; set; }
    [Column("sent_by")] public Guid? SentBy { get; set; }
    [Column("answered_at")] public DateTimeOffset? AnsweredAt { get; set; }
    [Column("answered_by")] public Guid? AnsweredBy { get; set; }
    [Column("answer_note")] public string? AnswerNote { get; set; }
    [Column("converted_at")] public DateTimeOffset? ConvertedAt { get; set; }
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }

    internal static void Configure(EntityTypeBuilder<Quotation> entity)
    {
        entity.HasOne<Customer>().WithMany().HasForeignKey(q => q.CustomerId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(q => new { q.CustomerId, q.Number, q.Version });
        entity.HasIndex(q => new { q.Number, q.Version }).IsUnique();
        // A pending revision must not close the customer's current version until it is sent.
        entity.HasIndex(q => new { q.Number, q.Status }).IsUnique().HasFilter("status IN ('draft','sent')");
        entity.ToTable(t =>
        {
            t.HasCheckConstraint("ck_quotations_status", "status IN ('draft','sent','accepted','declined','withdrawn','superseded')");
            t.HasCheckConstraint("ck_quotations_items", "jsonb_typeof(items) = 'array' AND jsonb_array_length(items) BETWEEN 1 AND 50");
            t.HasCheckConstraint("ck_quotations_conversion", "converted_at IS NULL OR status = 'accepted'");
        });
    }
}

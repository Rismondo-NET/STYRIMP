using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

/// <summary>One catalogue offer a person marked for one customer. Product and SKU use the catalogue's normalized form.</summary>
[Table("license_favourites")]
public sealed class LicenseFavourite
{
    public const int IdLength = 64;
    public const int Limit = 200;

    [Column("user_id")] public Guid UserId { get; set; }
    [Column("customer_id")] public Guid CustomerId { get; set; }
    [Column("product_id"), MaxLength(IdLength)] public required string ProductId { get; set; }
    [Column("sku_id"), MaxLength(IdLength)] public required string SkuId { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
}

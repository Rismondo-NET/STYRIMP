using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace Platform.Core.Entities;

[Table("flytimp_links")]
public sealed class FlytimpLink
{
    [Key, Column("customer_id")] public Guid CustomerId { get; set; }
    [Column("base_url")] public string BaseUrl { get; set; } = "";
    [Column("flytimp_customer_id")] public string FlytimpCustomerId { get; set; } = "";
    [Column("flytimp_customer_name")] public string FlytimpCustomerName { get; set; } = "";
    [JsonIgnore, ConcurrencyCheck, Column("credential_encrypted")] public string CredentialEncrypted { get; set; } = "";
    [Column("credential_expires_at")] public DateOnly? CredentialExpiresAt { get; set; }
    [Column("show_to_customer")] public bool ShowToCustomer { get; set; }
    [Column("summary", TypeName = "jsonb")] public string? Summary { get; set; }
    [Column("summary_at")] public DateTimeOffset? SummaryAt { get; set; }
    [Column("last_attempt_at")] public DateTimeOffset? LastAttemptAt { get; set; }
    [Column("user_error_reason")] public string? UserErrorReason { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
}

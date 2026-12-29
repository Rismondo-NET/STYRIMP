using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace Platform.Core.Entities;

[Table("webhooks")]
public sealed class Webhook
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("name")] public string Name { get; set; } = "";
    [Column("host")] public string Host { get; set; } = "";
    [JsonIgnore, Column("url_encrypted")] public string UrlEncrypted { get; set; } = "";
    [JsonIgnore, Column("secret_encrypted")] public string SecretEncrypted { get; set; } = "";
    [Column("customer_id")] public Guid? CustomerId { get; set; }
    [Column("areas")] public string[] Areas { get; set; } = [];
    [Column("enabled")] public bool Enabled { get; set; }
    /// <summary>Counts changes that end the right to waiting events. A delivery of an earlier revision is never sent.</summary>
    [Column("revision")] public int Revision { get; set; }
    [Column("expires_at")] public DateTimeOffset? ExpiresAt { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
}

[Table("webhook_deliveries")]
public sealed class WebhookDelivery
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("webhook_id")] public Guid WebhookId { get; set; }
    [Column("audit_event_id")] public Guid AuditEventId { get; set; }
    [Column("revision")] public int Revision { get; set; }
    [Column("suspensions")] public int Suspensions { get; set; }
    [Column("attempts")] public int Attempts { get; set; }
    [Column("next_attempt_at")] public DateTimeOffset? NextAttemptAt { get; set; }
    [Column("delivered_at")] public DateTimeOffset? DeliveredAt { get; set; }
    [Column("failed_at")] public DateTimeOffset? FailedAt { get; set; }
    [Column("last_error")] public string? LastError { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
}

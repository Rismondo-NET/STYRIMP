using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("notification_settings")]
public sealed class NotificationSettings
{
    [Column("id")] public int Id { get; set; } = 1;
    [Column("enabled")] public bool Enabled { get; set; }
    [Column("customer_enabled")] public bool CustomerEnabled { get; set; }
    [Column("brand_name")] public string BrandName { get; set; } = "";
    [Column("brand_color")] public string BrandColor { get; set; } = "";
    [Column("brand_footer")] public string BrandFooter { get; set; } = "";
    [Column("brand_logo")] public byte[]? BrandLogo { get; set; }
    [Column("recipients")] public string[] Recipients { get; set; } = [];
    [Column("smtp_host")] public string Host { get; set; } = "";
    [Column("smtp_port")] public int Port { get; set; } = 587;
    [Column("smtp_security")] public string Security { get; set; } = "starttls";
    [Column("smtp_from")] public string From { get; set; } = "";
    [Column("smtp_username")] public string Username { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore, Column("smtp_password_encrypted")] public string? PasswordEncrypted { get; set; }
    [Column("smtp_password_changed_at")] public DateTimeOffset? PasswordChangedAt { get; set; }
    [Column("renewal_lead_days")] public int RenewalLeadDays { get; set; } = 30;
    [Column("renewal_reminders")] public bool RenewalReminders { get; set; }
    [Column("return_window_reminders")] public bool ReturnWindowReminders { get; set; }
    [Column("last_test_at")] public DateTimeOffset? LastTestAt { get; set; }
}

[Table("notification_outbox")]
public sealed class NotificationDelivery
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("batch_id")] public Guid BatchId { get; set; }
    [Column("request_id")] public Guid? RequestId { get; set; }
    [Column("kind")] public string? Kind { get; set; }
    [Column("reminder")] public string? Reminder { get; set; }
    [Column("decision")] public string? Decision { get; set; }
    [Column("recipient")] public required string Recipient { get; set; }
    [Column("status")] public string Status { get; set; } = "waiting";
    [Column("attempts")] public int Attempts { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
    [Column("due_at")] public DateTimeOffset? DueAt { get; set; }
    [Column("user_error_reason")] public string? UserErrorReason { get; set; }

    public static IEnumerable<NotificationDelivery> CreateBatch(string[] recipients, Guid batchId,
        DateTimeOffset now, Guid? requestId = null, string? kind = null, string? reminder = null) =>
        recipients.Select(address => new NotificationDelivery
        {
            Kind = kind, Reminder = reminder, Status = kind == null ? "waiting" : "typed_waiting",
            BatchId = batchId, RequestId = requestId, Recipient = address,
            CreatedAt = now, UpdatedAt = now, DueAt = now
        });
}

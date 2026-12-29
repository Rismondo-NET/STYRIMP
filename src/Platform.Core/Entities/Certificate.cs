using System.ComponentModel.DataAnnotations.Schema;

namespace Platform.Core.Entities;

[Table("certificate_credentials")]
public sealed class CertificateCredential
{
    [Column("id")] public Guid Id { get; set; }
    [Column("name")] public required string Name { get; set; }
    [Column("token_hash")] public required byte[] TokenHash { get; set; }
    [Column("can_read")] public bool CanRead { get; set; }
    [Column("can_write")] public bool CanWrite { get; set; }
    [Column("actions")] public string[] Actions { get; set; } = [];
    [Column("customer_ids")] public Guid[]? CustomerIds { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
    [Column("revoked_at")] public DateTimeOffset? RevokedAt { get; set; }
    [Column("last_used_at")] public DateTimeOffset? LastUsedAt { get; set; }
}

[Table("certificate_deployments")]
public sealed class CertificateDeployment
{
    [Column("id")] public Guid Id { get; set; }
    [Column("request_id")] public Guid RequestId { get; set; } = Guid.NewGuid();
    [Column("credential_id")] public Guid? CredentialId { get; set; }
    [Column("expected_fingerprint")] public required string ExpectedFingerprint { get; set; }
    [Column("fingerprint")] public required string Fingerprint { get; set; }
    [Column("previous_fingerprint")] public required string PreviousFingerprint { get; set; }
    [Column("state")] public string State { get; set; } = "installing";
    [Column("code")] public string Code { get; set; } = "";
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
}

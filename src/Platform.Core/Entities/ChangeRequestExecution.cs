using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Platform.Core.Entities;

/// <summary>One check or one run of an approved change request in Microsoft 365. A row is saved before anything is sent.</summary>
[Table("change_request_executions")]
public sealed class ChangeRequestExecution
{
    [Column("id")] public Guid Id { get; set; }
    [Column("change_request_id")] public Guid ChangeRequestId { get; set; }
    [Column("customer_id")] public Guid CustomerId { get; set; }
    [Column("mode")] public string Mode { get; set; } = "";
    [Column("state")] public string State { get; set; } = "";
    [Column("operation_key")] public Guid OperationKey { get; set; }
    /// <summary>What was asked and the facts read before the decision. Never a password, token or raw provider answer.</summary>
    [Column("preview", TypeName = "jsonb")] public string Preview { get; set; } = "";
    [Column("preview_hash")] public string PreviewHash { get; set; } = "";
    [Column("result_code")] public string? ResultCode { get; set; }
    [Column("provider_request_id")] public Guid? ProviderRequestId { get; set; }
    [Column("user_error_reason")] public string? UserErrorReason { get; set; }
    /// <summary>Database only. Never returned, logged or audited.</summary>
    [System.Text.Json.Serialization.JsonIgnore, Column("provider_error_raw")] public string? ProviderErrorRaw { get; set; }
    [Column("started_by")] public Guid StartedBy { get; set; }
    [Column("sent_at")] public DateTimeOffset? SentAt { get; set; }
    [Column("finished_at")] public DateTimeOffset? FinishedAt { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }

    internal static void Configure(EntityTypeBuilder<ChangeRequestExecution> entity)
    {
        entity.HasOne<ChangeRequest>().WithMany().HasForeignKey(e => e.ChangeRequestId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<Customer>().WithMany().HasForeignKey(e => e.CustomerId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<User>().WithMany().HasForeignKey(e => e.StartedBy).OnDelete(DeleteBehavior.Restrict);
        entity.HasIndex(e => e.OperationKey).IsUnique();
        // A run that is under way, uncertain or done blocks every further run of the same request.
        entity.HasIndex(e => e.ChangeRequestId).IsUnique().HasFilter("mode = 'run' AND state IN ('sending','unknown','succeeded')")
            .HasDatabaseName("ux_change_request_run");
        entity.HasIndex(e => new { e.ChangeRequestId, e.CreatedAt });
        entity.HasIndex(e => e.CustomerId);
        entity.ToTable(t =>
        {
            t.HasCheckConstraint("ck_execution_state",
                "(mode = 'preview' AND state = 'previewed' AND sent_at IS NULL) OR " +
                "(mode = 'run' AND (state = 'failed' OR (state IN ('sending','unknown','succeeded') AND sent_at IS NOT NULL)))");
            t.HasCheckConstraint("ck_execution_finished", "(state IN ('previewed','succeeded','failed')) = (finished_at IS NOT NULL)");
            t.HasCheckConstraint("ck_execution_preview", "jsonb_typeof(preview) = 'object'");
        });
    }
}

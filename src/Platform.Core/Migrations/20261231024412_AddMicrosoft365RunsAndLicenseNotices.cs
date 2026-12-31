using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddMicrosoft365RunsAndLicenseNotices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "listed_amount",
                table: "partner_invoices",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "renewal_lead_days",
                table: "notification_settings",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<bool>(
                name: "renewal_reminders",
                table: "notification_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "return_window_reminders",
                table: "notification_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "end_of_term",
                table: "license_subscriptions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "end_of_term_read_at",
                table: "license_subscriptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "m365_writes_enabled",
                table: "customers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "undo_of",
                table: "change_requests",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "change_request_executions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    change_request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    mode = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    operation_key = table.Column<Guid>(type: "uuid", nullable: false),
                    preview = table.Column<string>(type: "jsonb", nullable: false),
                    preview_hash = table.Column<string>(type: "text", nullable: false),
                    result_code = table.Column<string>(type: "text", nullable: true),
                    provider_request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    user_error_reason = table.Column<string>(type: "text", nullable: true),
                    provider_error_raw = table.Column<string>(type: "text", nullable: true),
                    started_by = table.Column<Guid>(type: "uuid", nullable: false),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_change_request_executions", x => x.id);
                    table.CheckConstraint("ck_execution_finished", "(state IN ('previewed','succeeded','failed')) = (finished_at IS NOT NULL)");
                    table.CheckConstraint("ck_execution_preview", "jsonb_typeof(preview) = 'object'");
                    table.CheckConstraint("ck_execution_state", "(mode = 'preview' AND state = 'previewed' AND sent_at IS NULL) OR (mode = 'run' AND (state = 'failed' OR (state IN ('sending','unknown','succeeded') AND sent_at IS NOT NULL)))");
                    table.ForeignKey(
                        name: "FK_change_request_executions_change_requests_change_request_id",
                        column: x => x.change_request_id,
                        principalTable: "change_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_change_request_executions_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_change_request_executions_users_started_by",
                        column: x => x.started_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "license_notices",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    batch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_center_subscription_id = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    occurrence = table.Column<string>(type: "text", nullable: false),
                    stage = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    dismissed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    dismissed_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_license_notices", x => x.id);
                    table.CheckConstraint("ck_license_notice_dismissed", "(dismissed_at IS NULL) = (dismissed_by IS NULL)");
                    table.CheckConstraint("ck_license_notice_key", "length(btrim(partner_center_subscription_id)) > 0 AND length(btrim(occurrence)) > 0");
                    table.CheckConstraint("ck_license_notice_kind", "(kind = 'return_window' AND stage IN ('48h','24h')) OR (kind IN ('renewal','end_of_term') AND stage IN ('30d','7d','1d','0d'))");
                    table.ForeignKey(
                        name: "FK_license_notices_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_license_notices_users_dismissed_by",
                        column: x => x.dismissed_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.UpdateData(
                table: "notification_settings",
                keyColumn: "id",
                keyValue: 1,
                column: "renewal_lead_days",
                value: 30);

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_lead",
                table: "notification_settings",
                sql: "renewal_lead_days BETWEEN 8 AND 60");

            migrationBuilder.CreateIndex(
                name: "IX_change_requests_undo_of",
                table: "change_requests",
                column: "undo_of");

            migrationBuilder.CreateIndex(
                name: "IX_change_request_executions_change_request_id_created_at",
                table: "change_request_executions",
                columns: new[] { "change_request_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_change_request_executions_customer_id",
                table: "change_request_executions",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "IX_change_request_executions_operation_key",
                table: "change_request_executions",
                column: "operation_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_change_request_executions_started_by",
                table: "change_request_executions",
                column: "started_by");

            migrationBuilder.CreateIndex(
                name: "ux_change_request_run",
                table: "change_request_executions",
                column: "change_request_id",
                unique: true,
                filter: "mode = 'run' AND state IN ('sending','unknown','succeeded')");

            migrationBuilder.CreateIndex(
                name: "IX_license_notices_batch_id",
                table: "license_notices",
                column: "batch_id");

            migrationBuilder.CreateIndex(
                name: "IX_license_notices_dismissed_by",
                table: "license_notices",
                column: "dismissed_by");

            migrationBuilder.CreateIndex(
                name: "ux_license_notice",
                table: "license_notices",
                columns: new[] { "customer_id", "partner_center_subscription_id", "kind", "occurrence", "stage" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_change_requests_change_requests_undo_of",
                table: "change_requests",
                column: "undo_of",
                principalTable: "change_requests",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A run records what was sent to Microsoft and stops the same change from being sent twice.
            migrationBuilder.Sql("""
                LOCK TABLE change_requests, change_request_executions IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM change_request_executions WHERE mode = 'run')
                       OR EXISTS (SELECT FROM change_requests WHERE undo_of IS NOT NULL) THEN
                        RAISE EXCEPTION 'Microsoft 365 runs are recorded. Restore the backup from before the update instead of going back.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_change_requests_change_requests_undo_of",
                table: "change_requests");

            migrationBuilder.DropTable(
                name: "change_request_executions");

            migrationBuilder.DropTable(
                name: "license_notices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_lead",
                table: "notification_settings");

            migrationBuilder.DropIndex(
                name: "IX_change_requests_undo_of",
                table: "change_requests");

            migrationBuilder.DropColumn(
                name: "listed_amount",
                table: "partner_invoices");

            migrationBuilder.DropColumn(
                name: "renewal_lead_days",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "renewal_reminders",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "return_window_reminders",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "end_of_term",
                table: "license_subscriptions");

            migrationBuilder.DropColumn(
                name: "end_of_term_read_at",
                table: "license_subscriptions");

            migrationBuilder.DropColumn(
                name: "m365_writes_enabled",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "undo_of",
                table: "change_requests");
        }
    }
}

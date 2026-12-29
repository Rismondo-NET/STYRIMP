using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddRequestNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "notification_outbox",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    batch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    recipient = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    user_error_reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notification_outbox", x => x.id);
                    table.CheckConstraint("ck_notification_batch", "request_id IS NULL OR batch_id = request_id");
                    table.CheckConstraint("ck_notification_status", "status IN ('waiting', 'sending', 'sent', 'failed')");
                    table.ForeignKey(
                        name: "FK_notification_outbox_license_commerce_actions_request_id",
                        column: x => x.request_id,
                        principalTable: "license_commerce_actions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "notification_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    recipients = table.Column<string[]>(type: "text[]", nullable: false),
                    smtp_host = table.Column<string>(type: "text", nullable: false),
                    smtp_port = table.Column<int>(type: "integer", nullable: false),
                    smtp_security = table.Column<string>(type: "text", nullable: false),
                    smtp_from = table.Column<string>(type: "text", nullable: false),
                    smtp_username = table.Column<string>(type: "text", nullable: false),
                    smtp_password_encrypted = table.Column<string>(type: "text", nullable: true),
                    smtp_password_changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_test_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notification_settings", x => x.id);
                    table.CheckConstraint("ck_notification_settings", "id = 1 AND cardinality(recipients) <= 20");
                    table.CheckConstraint("ck_notification_smtp", "smtp_port BETWEEN 1 AND 65535 AND (smtp_security = 'starttls' OR (smtp_security = 'none' AND smtp_username = ''))");
                });

            migrationBuilder.InsertData(
                table: "notification_settings",
                columns: new[] { "id", "enabled", "smtp_from", "smtp_host", "last_test_at", "smtp_password_changed_at", "smtp_password_encrypted", "smtp_port", "recipients", "smtp_security", "smtp_username" },
                values: new object[] { 1, false, "", "", null, null, null, 587, new string[0], "starttls", "" });

            migrationBuilder.CreateIndex(
                name: "ix_notification_created",
                table: "notification_outbox",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_notification_due",
                table: "notification_outbox",
                column: "due_at",
                filter: "due_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_notification_outbox_request_id",
                table: "notification_outbox",
                column: "request_id");

            migrationBuilder.CreateIndex(
                name: "ux_notification_recipient",
                table: "notification_outbox",
                columns: new[] { "batch_id", "recipient" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "notification_outbox");

            migrationBuilder.DropTable(
                name: "notification_settings");
        }
    }
}

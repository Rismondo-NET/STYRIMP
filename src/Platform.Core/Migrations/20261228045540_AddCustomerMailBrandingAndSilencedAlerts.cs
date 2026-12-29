using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerMailBrandingAndSilencedAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox");

            migrationBuilder.AddColumn<string>(
                name: "contact_email",
                table: "users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "brand_color",
                table: "notification_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "brand_footer",
                table: "notification_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<byte[]>(
                name: "brand_logo",
                table: "notification_settings",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "brand_name",
                table: "notification_settings",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "customer_enabled",
                table: "notification_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "decision",
                table: "notification_outbox",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "silenced_alerts",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    alert_id = table.Column<string>(type: "text", nullable: false),
                    until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_silenced_alerts", x => new { x.user_id, x.alert_id });
                    table.ForeignKey(
                        name: "FK_silenced_alerts_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.UpdateData(
                table: "notification_settings",
                keyColumn: "id",
                keyValue: 1,
                columns: new[] { "brand_color", "brand_footer", "brand_logo", "brand_name" },
                values: new object[] { "", "", null, "" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_brand_color",
                table: "notification_settings",
                sql: "brand_color = '' OR brand_color ~ '^#[0-9A-Fa-f]{6}$'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox",
                sql: "(decision IS NULL AND (request_id IS NULL OR batch_id = request_id)) OR (decision IS NOT NULL AND request_id IS NOT NULL AND batch_id <> request_id)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_decision",
                table: "notification_outbox",
                sql: "decision IN ('approved', 'rejected', 'completed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "silenced_alerts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_brand_color",
                table: "notification_settings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_decision",
                table: "notification_outbox");

            migrationBuilder.DropColumn(
                name: "contact_email",
                table: "users");

            migrationBuilder.DropColumn(
                name: "brand_color",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "brand_footer",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "brand_logo",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "brand_name",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "customer_enabled",
                table: "notification_settings");

            migrationBuilder.DropColumn(
                name: "decision",
                table: "notification_outbox");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox",
                sql: "request_id IS NULL OR batch_id = request_id");
        }
    }
}

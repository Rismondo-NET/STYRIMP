using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddAutopilotPartnerCenterSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_autopilot_devices_import_status",
                table: "autopilot_devices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autopilot_batches_status",
                table: "autopilot_batches");

            migrationBuilder.AddColumn<bool>(
                name: "autopilot_partner_center_sync_enabled",
                table: "customers",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "autopilot_partner_center_devices",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_center_device_id = table.Column<string>(type: "text", nullable: false),
                    device_group_id = table.Column<string>(type: "text", nullable: false),
                    device_group_name = table.Column<string>(type: "text", nullable: false),
                    serial = table.Column<string>(type: "text", nullable: true),
                    manufacturer = table.Column<string>(type: "text", nullable: true),
                    model = table.Column<string>(type: "text", nullable: true),
                    windows_product_id = table.Column<string>(type: "text", nullable: true),
                    hardware_hash = table.Column<string>(type: "text", nullable: true),
                    uploaded_by = table.Column<string>(type: "text", nullable: true),
                    uploaded_date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    profile_id = table.Column<string>(type: "text", nullable: true),
                    policy_id = table.Column<string>(type: "text", nullable: true),
                    synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_autopilot_partner_center_devices", x => x.id);
                    table.ForeignKey(
                        name: "FK_autopilot_partner_center_devices_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_autopilot_devices_import_status",
                table: "autopilot_devices",
                sql: "import_status IN ('pending', 'submitted', 'success', 'failed')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autopilot_batches_status",
                table: "autopilot_batches",
                sql: "status IN ('pending', 'validating', 'validated', 'validation_failed', 'importing', 'completed', 'failed')");

            migrationBuilder.CreateIndex(
                name: "ix_autopilot_partner_center_devices_customer_id",
                table: "autopilot_partner_center_devices",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "ix_autopilot_partner_center_devices_customer_id_partner_center_device_id",
                table: "autopilot_partner_center_devices",
                columns: new[] { "customer_id", "partner_center_device_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_autopilot_partner_center_devices_hardware_hash",
                table: "autopilot_partner_center_devices",
                column: "hardware_hash");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "autopilot_partner_center_devices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autopilot_devices_import_status",
                table: "autopilot_devices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_autopilot_batches_status",
                table: "autopilot_batches");

            migrationBuilder.DropColumn(
                name: "autopilot_partner_center_sync_enabled",
                table: "customers");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autopilot_devices_import_status",
                table: "autopilot_devices",
                sql: "import_status IN ('pending', 'submitted', 'success', 'failed')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_autopilot_batches_status",
                table: "autopilot_batches",
                sql: "status IN ('pending', 'validating', 'validated', 'validation_failed', 'importing', 'completed', 'failed')");
        }
    }
}

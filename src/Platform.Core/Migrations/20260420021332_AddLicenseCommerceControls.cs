using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddLicenseCommerceControls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "licenses_commerce_mode",
                table: "customers",
                type: "text",
                nullable: false,
                defaultValue: "self_service");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "licenses_last_sync_attempt_at",
                table: "customers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "licenses_last_sync_error",
                table: "customers",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "licenses_last_sync_status",
                table: "customers",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "licenses_last_sync_success_at",
                table: "customers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "licenses_sync_enabled",
                table: "customers",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "license_commerce_actions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    partner_center_subscription_id = table.Column<string>(type: "text", nullable: true),
                    action_type = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    requested_quantity = table.Column<int>(type: "integer", nullable: true),
                    requested_seat_delta = table.Column<int>(type: "integer", nullable: true),
                    target_offer_id = table.Column<string>(type: "text", nullable: true),
                    target_sku_id = table.Column<string>(type: "text", nullable: true),
                    target_azure_subscription_name = table.Column<string>(type: "text", nullable: true),
                    confirmation_note = table.Column<string>(type: "text", nullable: true),
                    failure_reason = table.Column<string>(type: "text", nullable: true),
                    provider_write_attempted = table.Column<bool>(type: "boolean", nullable: false),
                    provider_response_raw = table.Column<string>(type: "text", nullable: true),
                    metadata = table.Column<string>(type: "jsonb", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    executed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_license_commerce_actions", x => x.id);
                    table.CheckConstraint("ck_license_commerce_actions_action_type", "\"action_type\" IN ('buy', 'change_quantity', 'suspend', 'reactivate', 'cancel', 'azure_plan_create', 'azure_subscription_create')");
                    table.CheckConstraint("ck_license_commerce_actions_status", "\"status\" IN ('draft', 'pending_confirmation', 'blocked_provider_writes_disabled', 'pending_approval', 'approved', 'rejected', 'executing', 'executed', 'failed', 'cancelled')");
                    table.ForeignKey(
                        name: "FK_license_commerce_actions_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_license_commerce_actions_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "license_subscriptions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    partner_center_subscription_id = table.Column<string>(type: "text", nullable: false),
                    sku_id = table.Column<string>(type: "text", nullable: true),
                    sku_part_number = table.Column<string>(type: "text", nullable: true),
                    offer_id = table.Column<string>(type: "text", nullable: true),
                    friendly_name = table.Column<string>(type: "text", nullable: true),
                    quantity = table.Column<int>(type: "integer", nullable: true),
                    status = table.Column<string>(type: "text", nullable: true),
                    term_duration = table.Column<string>(type: "text", nullable: true),
                    billing_cycle = table.Column<string>(type: "text", nullable: true),
                    auto_renew_enabled = table.Column<bool>(type: "boolean", nullable: true),
                    is_azure_plan = table.Column<bool>(type: "boolean", nullable: false),
                    raw_payload = table.Column<string>(type: "jsonb", nullable: true),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_license_subscriptions", x => x.id);
                    table.ForeignKey(
                        name: "FK_license_subscriptions_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_customers_licenses_commerce_mode",
                table: "customers",
                sql: "\"licenses_commerce_mode\" IN ('view_only', 'self_service', 'approval_required')");

            migrationBuilder.CreateIndex(
                name: "IX_license_commerce_actions_created_by_user_id",
                table: "license_commerce_actions",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_license_commerce_actions_customer_id",
                table: "license_commerce_actions",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "ix_license_commerce_actions_status",
                table: "license_commerce_actions",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_license_subscriptions_customer_id",
                table: "license_subscriptions",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "ix_license_subscriptions_customer_id_partner_center_subscription_id",
                table: "license_subscriptions",
                columns: new[] { "customer_id", "partner_center_subscription_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "license_commerce_actions");

            migrationBuilder.DropTable(
                name: "license_subscriptions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_customers_licenses_commerce_mode",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "licenses_commerce_mode",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "licenses_last_sync_attempt_at",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "licenses_last_sync_error",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "licenses_last_sync_status",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "licenses_last_sync_success_at",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "licenses_sync_enabled",
                table: "customers");
        }
    }
}

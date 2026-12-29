using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddPriceListsAndMarkups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "commitment_end_at",
                table: "license_subscriptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "billing_market",
                table: "customers",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "billing_markup_percent",
                table: "customers",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "billing_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    market = table.Column<string>(type: "text", nullable: false),
                    currency = table.Column<string>(type: "text", nullable: false),
                    markup_percent = table.Column<decimal>(type: "numeric(6,2)", precision: 6, scale: 2, nullable: true),
                    sync_status = table.Column<string>(type: "text", nullable: true),
                    sync_warning = table.Column<string>(type: "text", nullable: true),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    retry_after = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    refresh_requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_billing_settings", x => x.id);
                    table.CheckConstraint("ck_billing_markup", "markup_percent BETWEEN 0 AND 1000");
                    table.CheckConstraint("ck_billing_singleton", "id = 1");
                });

            migrationBuilder.CreateTable(
                name: "price_list_uploads",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    market = table.Column<string>(type: "text", nullable: false),
                    month = table.Column<DateOnly>(type: "date", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    uploaded_by = table.Column<Guid>(type: "uuid", nullable: true),
                    uploaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    automatic = table.Column<bool>(type: "boolean", nullable: false),
                    last_checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    row_count = table.Column<int>(type: "integer", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    user_error_reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_price_list_uploads", x => x.id);
                    table.CheckConstraint("ck_price_list_status", "status IN ('pending', 'completed', 'failed') AND (NOT active OR status = 'completed')");
                    table.ForeignKey(
                        name: "FK_price_list_uploads_users_uploaded_by",
                        column: x => x.uploaded_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "price_list_items",
                columns: table => new
                {
                    upload_id = table.Column<Guid>(type: "uuid", nullable: false),
                    row_number = table.Column<int>(type: "integer", nullable: false),
                    market = table.Column<string>(type: "text", nullable: false),
                    product_id = table.Column<string>(type: "text", nullable: false),
                    sku_id = table.Column<string>(type: "text", nullable: false),
                    term_duration = table.Column<string>(type: "text", nullable: false),
                    billing_plan = table.Column<string>(type: "text", nullable: false),
                    segment = table.Column<string>(type: "text", nullable: false),
                    currency = table.Column<string>(type: "text", nullable: false),
                    effective_start = table.Column<DateOnly>(type: "date", nullable: false),
                    effective_end = table.Column<DateOnly>(type: "date", nullable: true),
                    unit_price = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    erp_price = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: true),
                    tier_min = table.Column<int>(type: "integer", nullable: true),
                    tier_max = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_price_list_items", x => new { x.upload_id, x.row_number });
                    table.ForeignKey(
                        name: "FK_price_list_items_price_list_uploads_upload_id",
                        column: x => x.upload_id,
                        principalTable: "price_list_uploads",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "billing_settings",
                columns: new[] { "id", "currency", "last_success_at", "market", "markup_percent", "refresh_requested_at", "retry_after", "sync_status", "sync_warning" },
                values: new object[] { 1, "EUR", null, "AT", null, null, null, null, null });

            migrationBuilder.AddCheckConstraint(
                name: "ck_customers_markup",
                table: "customers",
                sql: "billing_markup_percent BETWEEN 0 AND 1000");

            migrationBuilder.CreateIndex(
                name: "ix_price_list_currencies",
                table: "price_list_items",
                columns: new[] { "upload_id", "currency" });

            migrationBuilder.CreateIndex(
                name: "ix_price_list_lookup",
                table: "price_list_items",
                columns: new[] { "market", "product_id", "sku_id", "term_duration", "billing_plan", "segment", "currency", "upload_id" });

            migrationBuilder.CreateIndex(
                name: "IX_price_list_uploads_uploaded_by",
                table: "price_list_uploads",
                column: "uploaded_by");

            migrationBuilder.CreateIndex(
                name: "ux_price_list_active",
                table: "price_list_uploads",
                columns: new[] { "market", "month" },
                unique: true,
                filter: "active");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "billing_settings");

            migrationBuilder.DropTable(
                name: "price_list_items");

            migrationBuilder.DropTable(
                name: "price_list_uploads");

            migrationBuilder.DropCheckConstraint(
                name: "ck_customers_markup",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "commitment_end_at",
                table: "license_subscriptions");

            migrationBuilder.DropColumn(
                name: "billing_market",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "billing_markup_percent",
                table: "customers");
        }
    }
}

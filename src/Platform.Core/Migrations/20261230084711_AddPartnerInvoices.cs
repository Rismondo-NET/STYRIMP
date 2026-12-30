using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddPartnerInvoices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "partner_invoice_sync",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    last_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    poll_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    problem = table.Column<string>(type: "text", nullable: true),
                    invoice_number = table.Column<string>(type: "text", nullable: true),
                    currency = table.Column<string>(type: "text", nullable: true),
                    operation_id = table.Column<string>(type: "text", nullable: true),
                    invoice_date = table.Column<DateOnly>(type: "date", nullable: true),
                    last_maintenance = table.Column<DateOnly>(type: "date", nullable: true),
                    expected_total = table.Column<decimal>(type: "numeric", nullable: true),
                    covered_months = table.Column<DateOnly[]>(type: "date[]", nullable: false),
                    legacy_months = table.Column<DateOnly[]>(type: "date[]", nullable: false),
                    excluded_numbers = table.Column<string[]>(type: "text[]", nullable: false),
                    failed_invoices = table.Column<string[]>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_partner_invoice_sync", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "partner_invoices",
                columns: table => new
                {
                    invoice_number = table.Column<string>(type: "text", nullable: false),
                    currency = table.Column<string>(type: "text", nullable: false),
                    invoice_date = table.Column<DateOnly>(type: "date", nullable: false),
                    line_count = table.Column<int>(type: "integer", nullable: false),
                    subtotal = table.Column<decimal>(type: "numeric", nullable: false),
                    tax = table.Column<decimal>(type: "numeric", nullable: false),
                    total = table.Column<decimal>(type: "numeric", nullable: false),
                    imported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    complete = table.Column<bool>(type: "boolean", nullable: false),
                    matched_amount = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_partner_invoices", x => x.invoice_number);
                });

            migrationBuilder.CreateTable(
                name: "partner_invoice_lines",
                columns: table => new
                {
                    invoice_number = table.Column<string>(type: "text", nullable: false),
                    line_number = table.Column<int>(type: "integer", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: true),
                    subscription_id = table.Column<string>(type: "text", nullable: false),
                    product_id = table.Column<string>(type: "text", nullable: false),
                    sku_id = table.Column<string>(type: "text", nullable: false),
                    product_name = table.Column<string>(type: "text", nullable: false),
                    sku_name = table.Column<string>(type: "text", nullable: false),
                    charge_type = table.Column<string>(type: "text", nullable: false),
                    quantity = table.Column<decimal>(type: "numeric", nullable: true),
                    billable_quantity = table.Column<decimal>(type: "numeric", nullable: true),
                    effective_unit_price = table.Column<decimal>(type: "numeric", nullable: true),
                    subtotal = table.Column<decimal>(type: "numeric", nullable: false),
                    tax = table.Column<decimal>(type: "numeric", nullable: false),
                    total = table.Column<decimal>(type: "numeric", nullable: false),
                    charge_start = table.Column<DateOnly>(type: "date", nullable: true),
                    charge_end = table.Column<DateOnly>(type: "date", nullable: true),
                    subscription_start = table.Column<DateOnly>(type: "date", nullable: true),
                    subscription_end = table.Column<DateOnly>(type: "date", nullable: true),
                    term = table.Column<string>(type: "text", nullable: false),
                    billing_frequency = table.Column<string>(type: "text", nullable: false),
                    order_date = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    credit_reason = table.Column<string>(type: "text", nullable: false),
                    pricing_currency = table.Column<string>(type: "text", nullable: false),
                    exchange_rate = table.Column<decimal>(type: "numeric", nullable: true),
                    adjustment = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_partner_invoice_lines", x => new { x.invoice_number, x.line_number });
                    table.ForeignKey(
                        name: "FK_partner_invoice_lines_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_partner_invoice_lines_partner_invoices_invoice_number",
                        column: x => x.invoice_number,
                        principalTable: "partner_invoices",
                        principalColumn: "invoice_number",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "partner_invoice_sync",
                columns: new[] { "id", "covered_months", "currency", "enabled", "excluded_numbers", "expected_total", "failed_invoices", "invoice_date", "invoice_number", "last_attempt_at", "last_maintenance", "last_success_at", "legacy_months", "next_attempt_at", "operation_id", "poll_at", "problem", "requested_at", "revision", "started_at" },
                values: new object[] { 1, new DateOnly[0], null, false, new string[0], null, new string[0], null, null, null, null, null, new DateOnly[0], null, null, null, null, null, 0, null });

            migrationBuilder.CreateIndex(
                name: "IX_partner_invoice_lines_customer_id",
                table: "partner_invoice_lines",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "IX_partner_invoices_invoice_date",
                table: "partner_invoices",
                column: "invoice_date");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "partner_invoice_lines");

            migrationBuilder.DropTable(
                name: "partner_invoice_sync");

            migrationBuilder.DropTable(
                name: "partner_invoices");
        }
    }
}

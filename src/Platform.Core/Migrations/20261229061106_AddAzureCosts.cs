using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddAzureCosts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "azure_cost_operations",
                columns: table => new
                {
                    period = table.Column<string>(type: "text", nullable: false),
                    operation_id = table.Column<string>(type: "text", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed = table.Column<bool>(type: "boolean", nullable: false),
                    poll_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    retry_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failure_count = table.Column<int>(type: "integer", nullable: false),
                    problem = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_azure_cost_operations", x => x.period);
                });

            migrationBuilder.CreateTable(
                name: "azure_cost_snapshots",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    month = table.Column<DateOnly>(type: "date", nullable: false),
                    billed = table.Column<bool>(type: "boolean", nullable: false),
                    currency = table.Column<string>(type: "text", nullable: false),
                    synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    kept_earlier_data = table.Column<bool>(type: "boolean", nullable: false),
                    row_count = table.Column<int>(type: "integer", nullable: false),
                    unmatched_customers = table.Column<int>(type: "integer", nullable: false),
                    data_through = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_azure_cost_snapshots", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "azure_cost_sync",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    generation = table.Column<int>(type: "integer", nullable: false),
                    last_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failure_count = table.Column<int>(type: "integer", nullable: false),
                    problem = table.Column<string>(type: "text", nullable: true),
                    user_error_reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_azure_cost_sync", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "azure_costs",
                columns: table => new
                {
                    snapshot_id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    azure_subscription_id = table.Column<Guid>(type: "uuid", nullable: false),
                    usage_date = table.Column<DateOnly>(type: "date", nullable: false),
                    service = table.Column<string>(type: "text", nullable: false),
                    subscription_name = table.Column<string>(type: "text", nullable: false),
                    cost = table.Column<decimal>(type: "numeric(28,12)", precision: 28, scale: 12, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_azure_costs", x => new { x.snapshot_id, x.customer_id, x.azure_subscription_id, x.usage_date, x.service });
                    table.ForeignKey(
                        name: "FK_azure_costs_azure_cost_snapshots_snapshot_id",
                        column: x => x.snapshot_id,
                        principalTable: "azure_cost_snapshots",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_azure_costs_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "azure_cost_operations",
                columns: new[] { "period", "completed", "failure_count", "operation_id", "poll_at", "problem", "retry_at", "started_at" },
                values: new object[,]
                {
                    { "current", false, 0, null, null, null, null, null },
                    { "last", false, 0, null, null, null, null, null }
                });

            migrationBuilder.InsertData(
                table: "azure_cost_sync",
                columns: new[] { "id", "enabled", "failure_count", "generation", "last_attempt_at", "last_success_at", "next_attempt_at", "problem", "requested_at", "user_error_reason" },
                values: new object[] { 1, false, 0, 0, null, null, null, null, null, null });

            migrationBuilder.CreateIndex(
                name: "IX_azure_cost_snapshots_month",
                table: "azure_cost_snapshots",
                column: "month",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_azure_costs_customer_id",
                table: "azure_costs",
                column: "customer_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "azure_cost_operations");

            migrationBuilder.DropTable(
                name: "azure_cost_sync");

            migrationBuilder.DropTable(
                name: "azure_costs");

            migrationBuilder.DropTable(
                name: "azure_cost_snapshots");
        }
    }
}

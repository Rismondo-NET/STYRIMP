using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddFlytimpLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "flytimp_links",
                columns: table => new
                {
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    base_url = table.Column<string>(type: "text", nullable: false),
                    flytimp_customer_id = table.Column<string>(type: "text", nullable: false),
                    flytimp_customer_name = table.Column<string>(type: "text", nullable: false),
                    credential_encrypted = table.Column<string>(type: "text", nullable: false),
                    credential_expires_at = table.Column<DateOnly>(type: "date", nullable: true),
                    show_to_customer = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    summary = table.Column<string>(type: "jsonb", nullable: true),
                    summary_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    user_error_reason = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_flytimp_links", x => x.customer_id);
                    table.ForeignKey(
                        name: "FK_flytimp_links_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "flytimp_links");
        }
    }
}

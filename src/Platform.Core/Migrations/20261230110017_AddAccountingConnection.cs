using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountingConnection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "accounting_number",
                table: "customers",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "accounting_connection",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    address = table.Column<string>(type: "text", nullable: true),
                    allow_private_address = table.Column<bool>(type: "boolean", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_accounting_connection", x => x.id);
                    table.CheckConstraint("ck_accounting_connection", "id = 1");
                });

            migrationBuilder.InsertData(
                table: "accounting_connection",
                columns: new[] { "id", "address", "allow_private_address", "revision", "updated_at" },
                values: new object[] { 1, null, false, 0, null });

            migrationBuilder.CreateIndex(
                name: "IX_customers_accounting_number",
                table: "customers",
                column: "accounting_number",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "accounting_connection");

            migrationBuilder.DropIndex(
                name: "IX_customers_accounting_number",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "accounting_number",
                table: "customers");
        }
    }
}

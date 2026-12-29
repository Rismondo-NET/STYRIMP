using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddAzureMarkupToCustomersAndBillingSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "azure_markup_percent",
                table: "customers",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "azure_markup_percent",
                table: "billing_settings",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: true);

            migrationBuilder.UpdateData(
                table: "billing_settings",
                keyColumn: "id",
                keyValue: 1,
                column: "azure_markup_percent",
                value: null);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "azure_markup_percent",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "azure_markup_percent",
                table: "billing_settings");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddAutopilotBatchStoragePath : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "storage_path",
                table: "autopilot_batches",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddForeignKey(
                name: "FK_autopilot_devices_autopilot_batches_batch_id",
                table: "autopilot_devices",
                column: "batch_id",
                principalTable: "autopilot_batches",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_autopilot_devices_autopilot_batches_batch_id",
                table: "autopilot_devices");

            migrationBuilder.DropColumn(
                name: "storage_path",
                table: "autopilot_batches");
        }
    }
}

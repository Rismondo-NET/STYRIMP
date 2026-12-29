using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddNewGuests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "new_guests",
                table: "access_state",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // The row exists only in an installation that an earlier version already used. It keeps setting up new guests
            // until an administrator turns that off. A new installation creates its row later, with the switch off.
            migrationBuilder.Sql("UPDATE access_state SET new_guests = true;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "new_guests",
                table: "access_state");
        }
    }
}

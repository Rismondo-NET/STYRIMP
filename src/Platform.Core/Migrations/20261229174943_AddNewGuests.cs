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
            // A restore that is still under review starts with the switch off as well. A pause by an administrator does not count.
            migrationBuilder.Sql("""
                UPDATE access_state SET new_guests = true
                WHERE reason = 'Paused by administrator'
                   OR held_at IS NULL AND NOT EXISTS (SELECT 1 FROM customers WHERE access_hold);
                """);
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

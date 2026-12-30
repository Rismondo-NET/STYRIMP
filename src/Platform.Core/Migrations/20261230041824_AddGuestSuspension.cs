using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddGuestSuspension : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "guest_suspended_at",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    LOCK TABLE public.users IN ACCESS EXCLUSIVE MODE;
                    IF EXISTS (SELECT 1 FROM public.users WHERE guest_suspended_at IS NOT NULL) THEN
                        RAISE EXCEPTION 'Reinstate every suspended guest before this downgrade.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "guest_suspended_at",
                table: "users");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddApiCredentialScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_certificate_credential",
                table: "certificate_credentials");

            migrationBuilder.AddColumn<string[]>(
                name: "actions",
                table: "certificate_credentials",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'::text[]");

            migrationBuilder.AddColumn<Guid[]>(
                name: "customer_ids",
                table: "certificate_credentials",
                type: "uuid[]",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_certificate_credential",
                table: "certificate_credentials",
                sql: "(can_read OR can_write OR cardinality(actions) > 0) AND octet_length(token_hash) = 32");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_certificate_credential",
                table: "certificate_credentials");

            migrationBuilder.DropColumn(
                name: "actions",
                table: "certificate_credentials");

            migrationBuilder.DropColumn(
                name: "customer_ids",
                table: "certificate_credentials");

            migrationBuilder.AddCheckConstraint(
                name: "ck_certificate_credential",
                table: "certificate_credentials",
                sql: "(can_read OR can_write) AND octet_length(token_hash) = 32");
        }
    }
}

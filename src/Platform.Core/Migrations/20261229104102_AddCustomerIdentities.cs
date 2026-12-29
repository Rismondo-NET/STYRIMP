using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerIdentities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "portal_sign_in_enabled",
                table: "customers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "customer_identities",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    object_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    role = table.Column<string>(type: "text", nullable: true),
                    display_name = table.Column<string>(type: "text", nullable: true),
                    email = table.Column<string>(type: "text", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_sign_in_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    guest_key = table.Column<string>(type: "text", nullable: true),
                    guest_home_tenant = table.Column<string>(type: "text", nullable: true),
                    guest_blocked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_customer_identities", x => x.id);
                    table.CheckConstraint("ck_identity_guest", "(guest_key IS NULL AND guest_home_tenant IS NULL AND NOT guest_blocked) OR (guest_key IS NOT NULL AND guest_home_tenant IS NOT NULL AND user_id IS NOT NULL AND (guest_blocked OR status NOT IN ('approved','suspended')))");
                    table.CheckConstraint("ck_identity_role", "(role IS NOT NULL) = (status IN ('approved','suspended')) AND role IN ('Customer.Viewer','Customer.DeviceOperator','Customer.LicenseManager','Customer.BillingReader','Customer.Admin')");
                    table.CheckConstraint("ck_identity_status", "status IN ('pending','approved','suspended','revoked','rejected')");
                    table.CheckConstraint("ck_identity_user", "user_id IS NOT NULL OR status IN ('pending','rejected')");
                    table.ForeignKey(
                        name: "FK_customer_identities_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_customer_identities_users_decided_by",
                        column: x => x.decided_by,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_customer_identities_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_customer_identities_customer_id",
                table: "customer_identities",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "IX_customer_identities_decided_by",
                table: "customer_identities",
                column: "decided_by");

            migrationBuilder.CreateIndex(
                name: "IX_customer_identities_guest_key_guest_home_tenant",
                table: "customer_identities",
                columns: new[] { "guest_key", "guest_home_tenant" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_customer_identities_tenant_id_object_id",
                table: "customer_identities",
                columns: new[] { "tenant_id", "object_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_customer_identities_user_id",
                table: "customer_identities",
                column: "user_id",
                unique: true);

            // After the write, not before it: an insert first waits on the unique key of a guest who is being linked, and only
            // then sees the committed block. This also covers rows without a customer and older STYRIMP versions.
            migrationBuilder.Sql("""
                CREATE FUNCTION public.check_guest_key() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM public.customer_identities
                               WHERE guest_blocked AND guest_key = NEW.entra_oid AND guest_home_tenant = NEW.home_tenant_id) THEN
                        RAISE EXCEPTION 'Guest sign-in is blocked.' USING ERRCODE = '23514', CONSTRAINT = 'ck_users_guest_key';
                    END IF;
                    RETURN NULL;
                END;
                $$;
                CREATE TRIGGER check_guest_key AFTER INSERT OR UPDATE OF entra_oid, home_tenant_id ON public.users
                FOR EACH ROW EXECUTE FUNCTION public.check_guest_key();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The table holds the only copy of the original keys of linked guests.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM public.customer_identities WHERE guest_blocked) THEN
                        RAISE EXCEPTION 'Return every linked guest to guest sign-in before this downgrade.';
                    END IF;
                END $$;
                DROP TRIGGER check_guest_key ON public.users;
                DROP FUNCTION public.check_guest_key();
                """);

            migrationBuilder.DropTable(
                name: "customer_identities");

            migrationBuilder.DropColumn(
                name: "portal_sign_in_enabled",
                table: "customers");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddChangeRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "may_request_changes",
                table: "customer_identities",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "change_requests",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    customer_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_key = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    subject_address = table.Column<string>(type: "text", nullable: false),
                    subject_name = table.Column<string>(type: "text", nullable: true),
                    container_address = table.Column<string>(type: "text", nullable: true),
                    container_name = table.Column<string>(type: "text", nullable: true),
                    product_id = table.Column<string>(type: "text", nullable: true),
                    product_title = table.Column<string>(type: "text", nullable: true),
                    note = table.Column<string>(type: "text", nullable: true),
                    decided_by = table.Column<Guid>(type: "uuid", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    completed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    confirmed = table.Column<string[]>(type: "text[]", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    target = table.Column<string>(type: "text", nullable: true, computedColumnSql: "CASE\n  WHEN kind IN ('create_user','create_shared_mailbox') THEN 'create:' || lower(subject_address)\n  WHEN kind = 'create_distribution_group' THEN 'create:' || lower(container_address)\n  WHEN kind IN ('disable_user','enable_user') THEN 'login:' || lower(subject_address)\n  WHEN kind IN ('assign_license','remove_license') THEN 'license:' || lower(subject_address) || ':' || lower(product_id)\n  ELSE split_part(kind,'_',2) || ':' || split_part(kind,'_',3) || ':' || lower(container_address) || ':' || lower(subject_address)\nEND", stored: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_change_requests", x => x.id);
                    table.CheckConstraint("ck_change_fields", "length(btrim(subject_address)) BETWEEN 1 AND 113 AND length(note) <= 500\nAND (kind IN ('create_user','create_shared_mailbox')) = (subject_name IS NOT NULL)\nAND length(btrim(subject_name)) BETWEEN 1 AND 120\nAND (kind IN ('add_mailbox_member','remove_mailbox_member','create_distribution_group',\n    'add_group_member','remove_group_member','add_group_owner','remove_group_owner')) = (container_address IS NOT NULL)\nAND length(btrim(container_address)) BETWEEN 1 AND 113 AND lower(container_address) <> lower(subject_address)\nAND (kind = 'create_distribution_group') = (container_name IS NOT NULL)\nAND length(btrim(container_name)) BETWEEN 1 AND 120\nAND (kind IN ('assign_license','remove_license')) = (product_id IS NOT NULL)\nAND (product_id IS NULL) = (product_title IS NULL)\nAND length(btrim(product_id)) BETWEEN 1 AND 256 AND length(btrim(product_title)) > 0");
                    table.CheckConstraint("ck_change_kind", "kind IN ('assign_license','remove_license','create_user','disable_user','enable_user',\n'create_shared_mailbox','add_mailbox_member','remove_mailbox_member','create_distribution_group',\n'add_group_member','remove_group_member','add_group_owner','remove_group_owner')");
                    table.CheckConstraint("ck_change_status", "status IN ('pending','approved','completed','rejected','cancelled')\nAND (status IN ('approved','completed','rejected')) = (decided_at IS NOT NULL)\nAND (decided_by IS NULL) = (decided_at IS NULL)\nAND (status = 'completed') = (completed_at IS NOT NULL)\nAND (completed_by IS NULL) = (completed_at IS NULL)\nAND (status = 'completed') = (cardinality(confirmed) > 0)\nAND (status = 'rejected') = (reason IS NOT NULL) AND (reason IS NULL OR length(btrim(reason)) BETWEEN 1 AND 500)");
                    table.ForeignKey(
                        name: "FK_change_requests_customers_customer_id",
                        column: x => x.customer_id,
                        principalTable: "customers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_change_requests_users_created_by_user_id",
                        column: x => x.created_by_user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_change_grant",
                table: "customer_identities",
                sql: "NOT may_request_changes OR status IN ('approved','suspended')");

            migrationBuilder.CreateIndex(
                name: "IX_change_requests_created_at_id",
                table: "change_requests",
                columns: new[] { "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_change_requests_created_by_user_id",
                table: "change_requests",
                column: "created_by_user_id");

            migrationBuilder.CreateIndex(
                name: "IX_change_requests_customer_id_client_key",
                table: "change_requests",
                columns: new[] { "customer_id", "client_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_change_requests_customer_id_created_at_id",
                table: "change_requests",
                columns: new[] { "customer_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_change_requests_customer_id_target",
                table: "change_requests",
                columns: new[] { "customer_id", "target" },
                unique: true,
                filter: "status IN ('pending','approved')");

            // Older servers revoke access without writing the new column.
            migrationBuilder.Sql("""
                CREATE FUNCTION public.clear_change_grant() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW.status NOT IN ('approved', 'suspended') THEN
                        NEW.may_request_changes := false;
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER clear_change_grant BEFORE INSERT OR UPDATE ON public.customer_identities
                    FOR EACH ROW EXECUTE FUNCTION public.clear_change_grant();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    LOCK TABLE customer_identities, change_requests IN ACCESS EXCLUSIVE MODE;
                    IF EXISTS (SELECT FROM change_requests WHERE status IN ('pending','approved'))
                       OR EXISTS (SELECT FROM customer_identities WHERE may_request_changes) THEN
                        RAISE EXCEPTION 'Close all open change requests and remove all change request grants before downgrading.';
                    END IF;
                END $$;
                DROP TRIGGER clear_change_grant ON public.customer_identities;
                DROP FUNCTION public.clear_change_grant();
                """);

            migrationBuilder.DropTable(
                name: "change_requests");

            migrationBuilder.DropCheckConstraint(
                name: "ck_change_grant",
                table: "customer_identities");

            migrationBuilder.DropColumn(
                name: "may_request_changes",
                table: "customer_identities");
        }
    }
}

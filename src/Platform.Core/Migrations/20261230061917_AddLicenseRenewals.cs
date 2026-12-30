using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Platform.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddLicenseRenewals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_notification_outbox_request_id",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_status",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_license_commerce_actions_status",
                table: "license_commerce_actions");

            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "notification_outbox",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reminder",
                table: "notification_outbox",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "renewal_commitment_start",
                table: "license_commerce_actions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "renewal_date",
                table: "license_commerce_actions",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "renewal_review_at",
                table: "license_commerce_actions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "renewal_review_reason",
                table: "license_commerce_actions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "renewal_seats",
                table: "license_commerce_actions",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ux_notification_reminder",
                table: "notification_outbox",
                columns: new[] { "request_id", "reminder", "recipient" },
                unique: true,
                filter: "reminder IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox",
                sql: "(reminder IS NOT NULL AND decision IS NULL AND request_id IS NOT NULL) OR (decision IS NULL AND (request_id IS NULL OR batch_id = request_id)) OR (decision IS NOT NULL AND request_id IS NOT NULL AND batch_id <> request_id)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_reminder",
                table: "notification_outbox",
                sql: "(kind IS DISTINCT FROM 'renewal_reminder' AND reminder IS NULL) OR (kind IS NOT DISTINCT FROM 'renewal_reminder' AND request_id IS NOT NULL AND decision IS NULL AND reminder IS NOT NULL AND reminder IN ('due_soon','last_day','due','needs_review'))");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_status",
                table: "notification_outbox",
                sql: "(kind IS NULL AND status IN ('waiting', 'sending', 'sent', 'failed')) OR (kind IS NOT NULL AND status IN ('typed_waiting', 'typed_sending', 'typed_sent', 'typed_failed'))");

            migrationBuilder.AddCheckConstraint(
                name: "ck_license_commerce_actions_status",
                table: "license_commerce_actions",
                sql: "\"status\" IN ('draft', 'pending_confirmation', 'blocked_provider_writes_disabled', 'pending_approval', 'approved', 'rejected', 'executing', 'executed', 'failed', 'cancelled', 'renewal_pending', 'renewal_approved')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_license_renewal",
                table: "license_commerce_actions",
                sql: "(renewal_date IS NULL AND renewal_seats IS NULL AND renewal_commitment_start IS NULL\n AND renewal_review_at IS NULL AND renewal_review_reason IS NULL\n AND status NOT IN ('renewal_pending','renewal_approved'))\nOR (renewal_date IS NOT NULL AND renewal_seats IS NOT NULL AND renewal_seats > 0\n AND renewal_commitment_start IS NOT NULL AND partner_center_subscription_id IS NOT NULL\n AND (renewal_review_at IS NULL) = (renewal_review_reason IS NULL)\n AND action_type IN ('change_quantity','cancel')\n AND status IN ('renewal_pending','renewal_approved','executed','rejected','cancelled'))");

            migrationBuilder.Sql("""
                CREATE UNIQUE INDEX ux_open_license_renewal ON license_commerce_actions
                    (customer_id, lower(partner_center_subscription_id))
                    WHERE status IN ('renewal_pending','renewal_approved');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE license_commerce_actions, notification_outbox IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM license_commerce_actions WHERE status IN ('renewal_pending','renewal_approved'))
                       OR EXISTS (SELECT FROM notification_outbox WHERE status IN ('typed_waiting','typed_sending')) THEN
                        RAISE EXCEPTION 'Close open renewal requests and finish queued notifications before going back.';
                    END IF;
                END $$;
                DELETE FROM notification_outbox WHERE reminder IS NOT NULL;
                UPDATE notification_outbox SET kind = NULL, status = substr(status, 7) WHERE kind IS NOT NULL;
                DROP INDEX ux_open_license_renewal;
                """);

            migrationBuilder.DropIndex(
                name: "ux_notification_reminder",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_reminder",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_status",
                table: "notification_outbox");

            migrationBuilder.DropCheckConstraint(
                name: "ck_license_commerce_actions_status",
                table: "license_commerce_actions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_license_renewal",
                table: "license_commerce_actions");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "notification_outbox");

            migrationBuilder.DropColumn(
                name: "reminder",
                table: "notification_outbox");

            migrationBuilder.DropColumn(
                name: "renewal_commitment_start",
                table: "license_commerce_actions");

            migrationBuilder.DropColumn(
                name: "renewal_date",
                table: "license_commerce_actions");

            migrationBuilder.DropColumn(
                name: "renewal_review_at",
                table: "license_commerce_actions");

            migrationBuilder.DropColumn(
                name: "renewal_review_reason",
                table: "license_commerce_actions");

            migrationBuilder.DropColumn(
                name: "renewal_seats",
                table: "license_commerce_actions");

            migrationBuilder.CreateIndex(
                name: "IX_notification_outbox_request_id",
                table: "notification_outbox",
                column: "request_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_batch",
                table: "notification_outbox",
                sql: "(decision IS NULL AND (request_id IS NULL OR batch_id = request_id)) OR (decision IS NOT NULL AND request_id IS NOT NULL AND batch_id <> request_id)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_status",
                table: "notification_outbox",
                sql: "status IN ('waiting', 'sending', 'sent', 'failed')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_license_commerce_actions_status",
                table: "license_commerce_actions",
                sql: "\"status\" IN ('draft', 'pending_confirmation', 'blocked_provider_writes_disabled', 'pending_approval', 'approved', 'rejected', 'executing', 'executed', 'failed', 'cancelled')");
        }
    }
}

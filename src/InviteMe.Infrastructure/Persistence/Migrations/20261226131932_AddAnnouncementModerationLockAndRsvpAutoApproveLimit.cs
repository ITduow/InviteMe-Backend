using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAnnouncementModerationLockAndRsvpAutoApproveLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.AddColumn<int>(
                name: "auto_approve_extra_limit",
                schema: "inviteme",
                table: "wedding_rsvp_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "admin_lock_reason",
                schema: "inviteme",
                table: "wedding_announcements",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "admin_locked_at",
                schema: "inviteme",
                table: "wedding_announcements",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "admin_locked_by",
                schema: "inviteme",
                table: "wedding_announcements",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AutoApproveExtraLimit",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvp_settings_auto_approve_extra",
                schema: "inviteme",
                table: "wedding_rsvp_settings",
                sql: "auto_approve_extra_limit BETWEEN 0 AND 20");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                sql: "\"PlusOneLimit\" BETWEEN 0 AND 20 AND \"AutoApproveExtraLimit\" BETWEEN 0 AND 20 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')");

            migrationBuilder.Sql(
                """
                INSERT INTO inviteme.permissions (code, name, description, scope)
                VALUES (
                    'ADMIN_WEDDINGS_MANAGE',
                    'Manage weddings',
                    'Moderate published wedding announcements and lock or unlock them for policy violations.',
                    'PLATFORM'
                )
                ON CONFLICT (code) DO UPDATE
                SET name = EXCLUDED.name,
                    description = EXCLUDED.description,
                    scope = 'PLATFORM';

                -- Grant ADMIN_WEDDINGS_MANAGE only to an ADMIN role that already holds the full previous
                -- default permission set so an intentionally restricted view-only Admin stays restricted.
                INSERT INTO inviteme.role_permissions (role_id, permission_id)
                SELECT admin_role.id, manage_permission.id
                FROM inviteme.roles AS admin_role
                JOIN inviteme.permissions AS manage_permission
                  ON manage_permission.code = 'ADMIN_WEDDINGS_MANAGE'
                 AND manage_permission.scope = 'PLATFORM'
                WHERE admin_role.code = 'ADMIN'
                  AND EXISTS (
                      SELECT 1
                      FROM inviteme.role_permissions AS configured
                      JOIN inviteme.permissions AS configured_permission
                        ON configured_permission.id = configured.permission_id
                      WHERE configured.role_id = admin_role.id
                        AND configured_permission.scope = 'PLATFORM'
                  )
                  AND NOT EXISTS (
                      SELECT 1
                      FROM (VALUES
                          ('ADMIN_DASHBOARD_VIEW'),
                          ('ADMIN_USERS_VIEW'),
                          ('ADMIN_USERS_MANAGE'),
                          ('ADMIN_WEDDINGS_VIEW'),
                          ('ADMIN_TEMPLATES_VIEW'),
                          ('ADMIN_TEMPLATES_MANAGE'),
                          ('ADMIN_MUSIC_VIEW'),
                          ('ADMIN_MUSIC_MANAGE'),
                          ('ADMIN_AUDIT_VIEW'),
                          ('ADMIN_RBAC_VIEW'),
                          ('ADMIN_RBAC_MANAGE'),
                          ('ADMIN_PLANS_MANAGE')
                      ) AS previous_default(code)
                      WHERE NOT EXISTS (
                          SELECT 1
                          FROM inviteme.role_permissions AS configured
                          JOIN inviteme.permissions AS configured_permission
                            ON configured_permission.id = configured.permission_id
                          WHERE configured.role_id = admin_role.id
                            AND configured_permission.scope = 'PLATFORM'
                            AND configured_permission.code = previous_default.code
                      )
                  )
                ON CONFLICT (role_id, permission_id) DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvp_settings_auto_approve_extra",
                schema: "inviteme",
                table: "wedding_rsvp_settings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.DropColumn(
                name: "auto_approve_extra_limit",
                schema: "inviteme",
                table: "wedding_rsvp_settings");

            migrationBuilder.DropColumn(
                name: "admin_lock_reason",
                schema: "inviteme",
                table: "wedding_announcements");

            migrationBuilder.DropColumn(
                name: "admin_locked_at",
                schema: "inviteme",
                table: "wedding_announcements");

            migrationBuilder.DropColumn(
                name: "admin_locked_by",
                schema: "inviteme",
                table: "wedding_announcements");

            migrationBuilder.DropColumn(
                name: "AutoApproveExtraLimit",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                sql: "\"PlusOneLimit\" BETWEEN 0 AND 20 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')");

            migrationBuilder.Sql(
                """
                DELETE FROM inviteme.role_permissions AS grant_row
                USING inviteme.roles AS admin_role, inviteme.permissions AS manage_permission
                WHERE grant_row.role_id = admin_role.id
                  AND admin_role.code = 'ADMIN'
                  AND grant_row.permission_id = manage_permission.id
                  AND manage_permission.code = 'ADMIN_WEDDINGS_MANAGE';

                DELETE FROM inviteme.permissions AS manage_permission
                WHERE code = 'ADMIN_WEDDINGS_MANAGE'
                  AND NOT EXISTS (
                      SELECT 1 FROM inviteme.role_permissions
                      WHERE permission_id = manage_permission.id
                  );
                """);
        }
    }
}

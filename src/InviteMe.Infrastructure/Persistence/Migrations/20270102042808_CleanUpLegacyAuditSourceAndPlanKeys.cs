using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CleanUpLegacyAuditSourceAndPlanKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_audit_logs_actor_shape",
                schema: "inviteme",
                table: "audit_logs");

            migrationBuilder.DropCheckConstraint(
                name: "ck_audit_logs_actor_type",
                schema: "inviteme",
                table: "audit_logs");

            migrationBuilder.DropColumn(
                name: "legacy_actor_guest_id",
                schema: "inviteme",
                table: "audit_logs");

            migrationBuilder.Sql("""
                UPDATE inviteme.audit_logs
                SET actor_type = 'SYSTEM', actor_user_id = NULL
                WHERE actor_type = 'WEDDING_GUEST';
                """);

            migrationBuilder.RenameColumn(
                name: "source_guest_id",
                schema: "inviteme",
                table: "thank_you_send_jobs",
                newName: "source_reception_invitation_id");

            migrationBuilder.RenameColumn(
                name: "source_guest_id",
                schema: "inviteme",
                table: "thank_you_messages",
                newName: "source_reception_invitation_id");

            migrationBuilder.RenameColumn(
                name: "SourceGuestId",
                schema: "inviteme",
                table: "retired_gift_references",
                newName: "SourceReceptionInvitationId");

            migrationBuilder.RenameColumn(
                name: "source_guest_id",
                schema: "inviteme",
                table: "gifts",
                newName: "source_reception_invitation_id");

            migrationBuilder.RenameColumn(
                name: "source_participant_id",
                schema: "inviteme",
                table: "gifts",
                newName: "source_guest_id");

            migrationBuilder.RenameColumn(
                name: "SourceGuestId",
                schema: "inviteme",
                table: "gift_proofs",
                newName: "SourceReceptionInvitationId");

            migrationBuilder.AddCheckConstraint(
                name: "ck_audit_logs_actor_shape",
                schema: "inviteme",
                table: "audit_logs",
                sql: "( actor_type = 'USER' AND actor_user_id IS NOT NULL ) OR ( actor_type IN ('SYSTEM', 'AI') AND actor_user_id IS NULL )");

            migrationBuilder.AddCheckConstraint(
                name: "ck_audit_logs_actor_type",
                schema: "inviteme",
                table: "audit_logs",
                sql: "actor_type IN ('USER', 'SYSTEM', 'AI')");

            migrationBuilder.Sql("""
                UPDATE inviteme.plans
                SET limits_json = (limits_json - 'guestPlaces') || jsonb_build_object('guests', limits_json -> 'guestPlaces')
                WHERE limits_json ? 'guestPlaces';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE inviteme.plans
                SET limits_json = (limits_json - 'guests') || jsonb_build_object('guestPlaces', limits_json -> 'guests')
                WHERE limits_json ? 'guests';
                """);

            migrationBuilder.DropCheckConstraint(
                name: "ck_audit_logs_actor_shape",
                schema: "inviteme",
                table: "audit_logs");

            migrationBuilder.DropCheckConstraint(
                name: "ck_audit_logs_actor_type",
                schema: "inviteme",
                table: "audit_logs");

            migrationBuilder.RenameColumn(
                name: "source_reception_invitation_id",
                schema: "inviteme",
                table: "thank_you_send_jobs",
                newName: "source_guest_id");

            migrationBuilder.RenameColumn(
                name: "source_reception_invitation_id",
                schema: "inviteme",
                table: "thank_you_messages",
                newName: "source_guest_id");

            migrationBuilder.RenameColumn(
                name: "SourceReceptionInvitationId",
                schema: "inviteme",
                table: "retired_gift_references",
                newName: "SourceGuestId");

            migrationBuilder.RenameColumn(
                name: "source_guest_id",
                schema: "inviteme",
                table: "gifts",
                newName: "source_participant_id");

            migrationBuilder.RenameColumn(
                name: "source_reception_invitation_id",
                schema: "inviteme",
                table: "gifts",
                newName: "source_guest_id");

            migrationBuilder.RenameColumn(
                name: "SourceReceptionInvitationId",
                schema: "inviteme",
                table: "gift_proofs",
                newName: "SourceGuestId");

            migrationBuilder.AddColumn<Guid>(
                name: "legacy_actor_guest_id",
                schema: "inviteme",
                table: "audit_logs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_audit_logs_actor_shape",
                schema: "inviteme",
                table: "audit_logs",
                sql: "( actor_type = 'USER' AND actor_user_id IS NOT NULL AND legacy_actor_guest_id IS NULL ) OR ( actor_type = 'WEDDING_GUEST' AND legacy_actor_guest_id IS NOT NULL AND actor_user_id IS NULL ) OR ( actor_type IN ('SYSTEM', 'AI') AND actor_user_id IS NULL AND legacy_actor_guest_id IS NULL )");

            migrationBuilder.AddCheckConstraint(
                name: "ck_audit_logs_actor_type",
                schema: "inviteme",
                table: "audit_logs",
                sql: "actor_type IN ('USER', 'WEDDING_GUEST', 'SYSTEM', 'AI')");
        }
    }
}

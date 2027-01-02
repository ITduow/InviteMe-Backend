using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AdoptPlanDRsvpPlusOnePolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.DropColumn(
                name: "AdditionalGuestAllowance",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "auto_approved_extra_count",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.RenameColumn(
                name: "AutoApproveExtraLimit",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                newName: "default_additional_guest_limit");

            migrationBuilder.Sql("UPDATE inviteme.reception_rsvp_policies SET default_additional_guest_limit = 9 WHERE default_additional_guest_limit > 9;");

            migrationBuilder.AddColumn<int>(
                name: "additional_guest_limit_override",
                schema: "inviteme",
                table: "reception_invitations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "origin",
                schema: "inviteme",
                table: "guests",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "HOST_INVITED");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                sql: "default_additional_guest_limit BETWEEN 0 AND 9 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_invitations_additional_guest_limit_override",
                schema: "inviteme",
                table: "reception_invitations",
                sql: "additional_guest_limit_override IS NULL OR additional_guest_limit_override BETWEEN 0 AND 9");

            migrationBuilder.AddCheckConstraint(
                name: "ck_guests_origin",
                schema: "inviteme",
                table: "guests",
                sql: "origin IN ('HOST_INVITED','GUEST_PLUS_ONE','HOST_APPROVED_EXTRA','WALK_IN')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_invitations_additional_guest_limit_override",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropCheckConstraint(
                name: "ck_guests_origin",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "additional_guest_limit_override",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "origin",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.RenameColumn(
                name: "default_additional_guest_limit",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                newName: "AutoApproveExtraLimit");

            migrationBuilder.AddColumn<int>(
                name: "AdditionalGuestAllowance",
                schema: "inviteme",
                table: "reception_invitations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "auto_approved_extra_count",
                schema: "inviteme",
                table: "reception_invitations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                sql: "\"AutoApproveExtraLimit\" BETWEEN 0 AND 20 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DropLegacyDefaultPartySlotsAndPlusOneLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvp_settings_plus_one",
                schema: "inviteme",
                table: "wedding_rsvp_settings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.DropColumn(
                name: "plus_one_limit",
                schema: "inviteme",
                table: "wedding_rsvp_settings");

            migrationBuilder.DropColumn(
                name: "DefaultPartySlots",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "PlusOneLimit",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.RenameColumn(
                name: "AllowExtraSlotRequests",
                schema: "inviteme",
                table: "wedding_receptions",
                newName: "AllowAdditionalGuestRequests");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                sql: "\"AutoApproveExtraLimit\" BETWEEN 0 AND 20 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies");

            migrationBuilder.RenameColumn(
                name: "AllowAdditionalGuestRequests",
                schema: "inviteme",
                table: "wedding_receptions",
                newName: "AllowExtraSlotRequests");

            migrationBuilder.AddColumn<int>(
                name: "plus_one_limit",
                schema: "inviteme",
                table: "wedding_rsvp_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "DefaultPartySlots",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "PlusOneLimit",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvp_settings_plus_one",
                schema: "inviteme",
                table: "wedding_rsvp_settings",
                sql: "plus_one_limit BETWEEN 0 AND 20");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_rsvp_policy",
                schema: "inviteme",
                table: "reception_rsvp_policies",
                sql: "\"PlusOneLimit\" BETWEEN 0 AND 20 AND \"AutoApproveExtraLimit\" BETWEEN 0 AND 20 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')");
        }
    }
}

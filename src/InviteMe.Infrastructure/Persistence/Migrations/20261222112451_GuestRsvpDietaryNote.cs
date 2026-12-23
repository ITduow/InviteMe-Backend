using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuestRsvpDietaryNote : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DietaryNote",
                schema: "inviteme",
                table: "guests",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE inviteme.guests AS g SET "DietaryNote" = n.note
                FROM inviteme.slot_dietary_notes AS n
                JOIN inviteme.invitation_slots AS s ON s."Id" = n.participant_id
                WHERE s."PersonGuestId" = g."Id" AND s."InvitationId" = g."ReceptionInvitationId" AND s."ArchivedAt" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DietaryNote",
                schema: "inviteme",
                table: "guests");
        }
    }
}

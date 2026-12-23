using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAdditionalGuestAllowance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AdditionalGuestAllowance",
                schema: "inviteme",
                table: "reception_invitations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Keep slots that were registered or are referenced by another workflow.
            migrationBuilder.Sql("""
                WITH converted AS (
                    UPDATE inviteme.invitation_slots AS s
                    SET "ArchivedAt" = transaction_timestamp()
                    FROM inviteme.reception_invitations AS i
                    WHERE i."Id" = s."InvitationId" AND i."ArchivedAt" IS NULL AND i.reception_id IS NOT NULL
                      AND s."ArchivedAt" IS NULL AND s."PersonGuestId" IS NULL AND s."ParticipantId" IS NULL
                      AND NOT EXISTS (SELECT 1 FROM inviteme.seat_assignments a WHERE a."PlaceId" = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM inviteme.guest_check_ins c WHERE c."PlaceId" = s."Id" OR c."ParticipantId" = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM inviteme.gifts g WHERE g.participant_id = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM inviteme.slot_dietary_notes n WHERE n.participant_id = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM inviteme.reception_arrival_records a WHERE s."Id" = ANY(a."OfficialPlaceIds"))
                    RETURNING s."InvitationId"
                ), allowances AS (
                    SELECT "InvitationId", count(*)::int AS total FROM converted GROUP BY "InvitationId"
                )
                UPDATE inviteme.reception_invitations i
                SET "AdditionalGuestAllowance" = a.total
                FROM allowances a WHERE i."Id" = a."InvitationId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AdditionalGuestAllowance",
                schema: "inviteme",
                table: "reception_invitations");
        }
    }
}

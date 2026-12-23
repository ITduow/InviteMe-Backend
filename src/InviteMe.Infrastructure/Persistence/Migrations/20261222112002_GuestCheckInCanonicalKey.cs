using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuestCheckInCanonicalKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_planning_check_ins_participant",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_check_ins_place",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.Sql("""
                ALTER TABLE inviteme.guest_check_ins
                    ADD COLUMN legacy_place_id uuid, ADD COLUMN legacy_participant_id uuid;
                UPDATE inviteme.guest_check_ins
                SET legacy_place_id = "PlaceId", legacy_participant_id = "ParticipantId",
                    "PlaceId" = "PersonGuestId", "ParticipantId" = "PersonGuestId"
                WHERE reception_id IS NOT NULL AND "PersonGuestId" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE inviteme.guest_check_ins c
                SET "PlaceId" = coalesce(c.legacy_place_id, s."Id"),
                    "ParticipantId" = CASE WHEN c.legacy_place_id IS NOT NULL THEN c.legacy_participant_id ELSE s."ParticipantId" END
                FROM inviteme.invitation_slots s
                WHERE c.reception_id IS NOT NULL AND c."PersonGuestId" IS NOT NULL AND s."InvitationId" = c."GuestId"
                  AND (s."Id" = c.legacy_place_id OR (c.legacy_place_id IS NULL AND s."PersonGuestId" = c."PersonGuestId" AND s."ArchivedAt" IS NULL));
                ALTER TABLE inviteme.guest_check_ins DROP COLUMN legacy_place_id, DROP COLUMN legacy_participant_id;
                """);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_check_ins_participant",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "ParticipantId",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_check_ins_place",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "PlaceId",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}

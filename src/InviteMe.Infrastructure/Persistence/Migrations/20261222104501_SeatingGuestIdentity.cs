using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SeatingGuestIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_planning_seat_assignments_invitation_slots_PlaceId",
                schema: "inviteme",
                table: "seat_assignments");

            migrationBuilder.AddColumn<Guid>(
                name: "PersonGuestId",
                schema: "inviteme",
                table: "seat_assignments",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                ALTER TABLE inviteme.seat_assignments ADD COLUMN old_place_id uuid;
                UPDATE inviteme.seat_assignments AS a
                SET old_place_id = a."PlaceId", "PersonGuestId" = s."PersonGuestId", "PlaceId" = s."PersonGuestId"
                FROM inviteme.invitation_slots AS s
                WHERE s."Id" = a."PlaceId" AND s."ReceptionId" IS NOT NULL AND s."ArchivedAt" IS NULL
                  AND s."PersonGuestId" IS NOT NULL;

                ALTER TABLE inviteme.reception_arrival_records ADD COLUMN "LegacyOfficialPlaceIds" uuid[];
                UPDATE inviteme.reception_arrival_records AS a
                SET "LegacyOfficialPlaceIds" = a."OfficialPlaceIds", "OfficialPlaceIds" = ARRAY(
                    SELECT coalesce(s."PersonGuestId", p.id)
                    FROM unnest(a."OfficialPlaceIds") WITH ORDINALITY AS p(id, position)
                    LEFT JOIN inviteme.invitation_slots s ON s."Id" = p.id
                    ORDER BY p.position
                )
                WHERE cardinality(a."OfficialPlaceIds") > 0;
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_seat_assignments_guests_PersonGuestId",
                schema: "inviteme",
                table: "seat_assignments",
                column: "PersonGuestId",
                principalSchema: "inviteme",
                principalTable: "guests",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_seat_assignments_guests_PersonGuestId",
                schema: "inviteme",
                table: "seat_assignments");

            migrationBuilder.Sql("""
                UPDATE inviteme.seat_assignments AS a
                SET "PlaceId" = coalesce(a.old_place_id, (
                    SELECT s."Id" FROM inviteme.invitation_slots s
                    WHERE s."PersonGuestId" = a."PersonGuestId" AND s."ArchivedAt" IS NULL
                    ORDER BY s."Position" LIMIT 1
                ))
                WHERE a."PersonGuestId" IS NOT NULL;
                ALTER TABLE inviteme.seat_assignments DROP COLUMN old_place_id;
                UPDATE inviteme.reception_arrival_records
                SET "OfficialPlaceIds" = "LegacyOfficialPlaceIds"
                WHERE "LegacyOfficialPlaceIds" IS NOT NULL;
                ALTER TABLE inviteme.reception_arrival_records DROP COLUMN "LegacyOfficialPlaceIds";
                """);

            migrationBuilder.DropColumn(
                name: "PersonGuestId",
                schema: "inviteme",
                table: "seat_assignments");

            migrationBuilder.AddForeignKey(
                name: "FK_planning_seat_assignments_invitation_slots_PlaceId",
                schema: "inviteme",
                table: "seat_assignments",
                column: "PlaceId",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}

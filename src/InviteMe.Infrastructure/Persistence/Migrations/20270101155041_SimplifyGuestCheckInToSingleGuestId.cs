using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SimplifyGuestCheckInToSingleGuestId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_guest_check_ins_guests_PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropIndex(
                name: "ix_planning_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropIndex(
                name: "uq_planning_check_ins_place",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.Sql("""
                DELETE FROM inviteme.guest_check_ins c
                WHERE COALESCE(c."PersonGuestId", c."PlaceId") IS NULL
                   OR NOT EXISTS (
                       SELECT 1 FROM inviteme.guests g
                       WHERE g."Id" = COALESCE(c."PersonGuestId", c."PlaceId")
                   );

                UPDATE inviteme.guest_check_ins
                SET "GuestId" = COALESCE("PersonGuestId", "PlaceId");
                """);

            migrationBuilder.DropColumn(
                name: "ParticipantId",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropColumn(
                name: "PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropColumn(
                name: "PlaceId",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.Sql("""
                ALTER TABLE inviteme.guest_check_ins
                    DROP COLUMN IF EXISTS legacy_place_id,
                    DROP COLUMN IF EXISTS legacy_participant_id;
                """);

            migrationBuilder.CreateIndex(
                name: "uq_guest_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "GuestId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_guest_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "GuestId",
                principalSchema: "inviteme",
                principalTable: "guests",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_guest_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropIndex(
                name: "uq_guest_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.AddColumn<Guid>(
                name: "ParticipantId",
                schema: "inviteme",
                table: "guest_check_ins",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PlaceId",
                schema: "inviteme",
                table: "guest_check_ins",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.Sql("""
                ALTER TABLE inviteme.guest_check_ins
                    ADD COLUMN IF NOT EXISTS legacy_place_id uuid,
                    ADD COLUMN IF NOT EXISTS legacy_participant_id uuid;

                UPDATE inviteme.guest_check_ins c
                SET "PlaceId" = c."GuestId",
                    "ParticipantId" = c."GuestId",
                    "PersonGuestId" = c."GuestId",
                    "GuestId" = g."ReceptionInvitationId"
                FROM inviteme.guests g
                WHERE g."Id" = c."GuestId";
                """);

            migrationBuilder.CreateIndex(
                name: "ix_planning_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "GuestId");

            migrationBuilder.CreateIndex(
                name: "uq_planning_check_ins_place",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "PlaceId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_guest_check_ins_guests_PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "PersonGuestId",
                principalSchema: "inviteme",
                principalTable: "guests",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_check_ins_guest",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "GuestId",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}

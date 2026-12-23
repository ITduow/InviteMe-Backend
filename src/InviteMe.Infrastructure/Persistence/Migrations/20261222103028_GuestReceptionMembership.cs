using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuestReceptionMembership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "giver_guest_id",
                schema: "inviteme",
                table: "gifts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AttendanceStatus",
                schema: "inviteme",
                table: "guests",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "PENDING");

            migrationBuilder.AddColumn<int>(
                name: "InvitationOrder",
                schema: "inviteme",
                table: "guests",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "ReceptionInvitationId",
                schema: "inviteme",
                table: "guests",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE inviteme.guests AS g
                SET "ReceptionInvitationId" = s."InvitationId",
                    "InvitationOrder" = s."Position",
                    "AttendanceStatus" = s."AttendanceStatus"
                FROM inviteme.invitation_slots AS s
                JOIN inviteme.reception_invitations AS i ON i."Id" = s."InvitationId"
                WHERE s."PersonGuestId" = g."Id" AND s."ReceptionId" IS NOT NULL
                  AND s."ArchivedAt" IS NULL AND i."ArchivedAt" IS NULL AND g."ArchivedAt" IS NULL;

                UPDATE inviteme.gifts AS g
                SET giver_guest_id = s."PersonGuestId"
                FROM inviteme.invitation_slots AS s
                WHERE g.participant_id = s."Id";
                """);

            migrationBuilder.AddForeignKey(
                name: "fk_gifts_giver_guest",
                schema: "inviteme",
                table: "gifts",
                column: "giver_guest_id",
                principalSchema: "inviteme",
                principalTable: "guests",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_guests_reception_invitations_ReceptionInvitationId",
                schema: "inviteme",
                table: "guests",
                column: "ReceptionInvitationId",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_gifts_giver_guest",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.DropForeignKey(
                name: "FK_guests_reception_invitations_ReceptionInvitationId",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "AttendanceStatus",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "InvitationOrder",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "ReceptionInvitationId",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "giver_guest_id",
                schema: "inviteme",
                table: "gifts");
        }
    }
}

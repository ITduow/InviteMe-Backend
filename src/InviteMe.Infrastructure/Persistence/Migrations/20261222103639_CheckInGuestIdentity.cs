using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CheckInGuestIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE inviteme.guest_check_ins AS c
                SET "PersonGuestId" = s."PersonGuestId"
                FROM inviteme.invitation_slots AS s
                WHERE s."Id" = c."PlaceId" AND s."InvitationId" = c."GuestId"
                  AND s."PersonGuestId" IS NOT NULL;
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_guest_check_ins_guests_PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins",
                column: "PersonGuestId",
                principalSchema: "inviteme",
                principalTable: "guests",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_guest_check_ins_guests_PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins");

            migrationBuilder.DropColumn(
                name: "PersonGuestId",
                schema: "inviteme",
                table: "guest_check_ins");
        }
    }
}

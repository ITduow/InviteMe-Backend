using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionInvitationHandDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "hand_delivered_at",
                schema: "inviteme",
                table: "reception_invitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "hand_delivered_by",
                schema: "inviteme",
                table: "reception_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_reception_invitations_hand_delivered_by",
                schema: "inviteme",
                table: "reception_invitations",
                column: "hand_delivered_by");

            migrationBuilder.AddForeignKey(
                name: "fk_reception_invitations_hand_delivered_by",
                schema: "inviteme",
                table: "reception_invitations",
                column: "hand_delivered_by",
                principalSchema: "inviteme",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_reception_invitations_hand_delivered_by",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropIndex(
                name: "IX_reception_invitations_hand_delivered_by",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "hand_delivered_at",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "hand_delivered_by",
                schema: "inviteme",
                table: "reception_invitations");
        }
    }
}

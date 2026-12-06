using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ActiveSlotPositions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_invitation_slots_InvitationId_Position",
                schema: "inviteme",
                table: "invitation_slots");

            migrationBuilder.CreateIndex(
                name: "IX_invitation_slots_InvitationId_Position",
                schema: "inviteme",
                table: "invitation_slots",
                columns: new[] { "InvitationId", "Position" },
                unique: true,
                filter: "\"ArchivedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_invitation_slots_InvitationId_Position",
                schema: "inviteme",
                table: "invitation_slots");

            migrationBuilder.CreateIndex(
                name: "IX_invitation_slots_InvitationId_Position",
                schema: "inviteme",
                table: "invitation_slots",
                columns: new[] { "InvitationId", "Position" },
                unique: true);
        }
    }
}

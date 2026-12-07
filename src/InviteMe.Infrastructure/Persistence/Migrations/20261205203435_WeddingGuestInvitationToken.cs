using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WeddingGuestInvitationToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InvitationToken",
                schema: "inviteme",
                table: "wedding_guests",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_wedding_guests_InvitationToken",
                schema: "inviteme",
                table: "wedding_guests",
                column: "InvitationToken",
                unique: true,
                filter: "\"InvitationToken\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_wedding_guests_InvitationToken",
                schema: "inviteme",
                table: "wedding_guests");

            migrationBuilder.DropColumn(
                name: "InvitationToken",
                schema: "inviteme",
                table: "wedding_guests");
        }
    }
}

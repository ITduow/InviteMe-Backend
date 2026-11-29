using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionInvitationContent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MessageDraftJson",
                schema: "inviteme",
                table: "wedding_reception_invitations",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WordingPresetsJson",
                schema: "inviteme",
                table: "wedding_reception_invitations",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "WordingVersion",
                schema: "inviteme",
                table: "wedding_reception_invitations",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MessageDraftJson",
                schema: "inviteme",
                table: "wedding_reception_invitations");

            migrationBuilder.DropColumn(
                name: "WordingPresetsJson",
                schema: "inviteme",
                table: "wedding_reception_invitations");

            migrationBuilder.DropColumn(
                name: "WordingVersion",
                schema: "inviteme",
                table: "wedding_reception_invitations");
        }
    }
}

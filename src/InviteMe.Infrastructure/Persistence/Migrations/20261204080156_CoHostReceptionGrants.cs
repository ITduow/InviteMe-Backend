using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CoHostReceptionGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "reception_grants",
                schema: "inviteme",
                table: "wedding_members",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reception_grants",
                schema: "inviteme",
                table: "cohost_invitations",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "reception_grants",
                schema: "inviteme",
                table: "wedding_members");

            migrationBuilder.DropColumn(
                name: "reception_grants",
                schema: "inviteme",
                table: "cohost_invitations");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PersonalGuestDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Group",
                schema: "inviteme",
                table: "guests",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "OTHER");

            migrationBuilder.AddColumn<string>(
                name: "Note",
                schema: "inviteme",
                table: "guests",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Side",
                schema: "inviteme",
                table: "guests",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "UNSPECIFIED");

            migrationBuilder.Sql("""
                UPDATE inviteme.guests g
                SET "Side" = p."Side", "Group" = p."Group", "Note" = p."Note"
                FROM inviteme.parties p
                WHERE g."PartyId" = p."Id" AND g."WeddingId" = p."WeddingId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Group",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "Note",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "Side",
                schema: "inviteme",
                table: "guests");
        }
    }
}

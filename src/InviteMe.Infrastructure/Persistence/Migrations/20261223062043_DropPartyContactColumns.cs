using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DropPartyContactColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_parties_wedding_reception_email",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropIndex(
                name: "ix_parties_wedding_reception_phone",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropIndex(
                name: "IX_parties_WeddingId_Email",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropIndex(
                name: "IX_parties_WeddingId_Phone",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropColumn(
                name: "Email",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropColumn(
                name: "Phone",
                schema: "inviteme",
                table: "parties");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Email",
                schema: "inviteme",
                table: "parties",
                type: "character varying(254)",
                maxLength: 254,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Phone",
                schema: "inviteme",
                table: "parties",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_parties_wedding_reception_email",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "reception_id", "Email" },
                filter: "\"Email\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_parties_wedding_reception_phone",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "reception_id", "Phone" },
                filter: "\"Phone\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_parties_WeddingId_Email",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "Email" },
                filter: "\"Email\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_parties_WeddingId_Phone",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "Phone" },
                filter: "\"Phone\" IS NOT NULL");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWebsiteGiftReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "website_account_number",
                schema: "inviteme",
                table: "gifts",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "website_bank_bin",
                schema: "inviteme",
                table: "gifts",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "website_role",
                schema: "inviteme",
                table: "gifts",
                type: "character varying(5)",
                maxLength: 5,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "website_account_number",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.DropColumn(
                name: "website_bank_bin",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.DropColumn(
                name: "website_role",
                schema: "inviteme",
                table: "gifts");
        }
    }
}

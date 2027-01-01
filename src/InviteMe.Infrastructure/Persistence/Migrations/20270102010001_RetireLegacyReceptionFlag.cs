using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations;

public partial class RetireLegacyReceptionFlag : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "IsLegacy", schema: "inviteme", table: "wedding_receptions");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Retired exemptions cannot be inferred from reception details.
        migrationBuilder.AddColumn<bool>(name: "IsLegacy", schema: "inviteme", table: "wedding_receptions",
            type: "boolean", nullable: false, defaultValue: false);
    }
}

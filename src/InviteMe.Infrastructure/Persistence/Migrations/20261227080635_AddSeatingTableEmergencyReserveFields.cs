using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSeatingTableEmergencyReserveFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EmergencyReserveReason",
                schema: "inviteme",
                table: "seating_tables",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsExtraEmergency",
                schema: "inviteme",
                table: "seating_tables",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmergencyReserveReason",
                schema: "inviteme",
                table: "seating_tables");

            migrationBuilder.DropColumn(
                name: "IsExtraEmergency",
                schema: "inviteme",
                table: "seating_tables");
        }
    }
}

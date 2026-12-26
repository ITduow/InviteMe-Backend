using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionNotificationSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "NotifyOnCheckInExceptions",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "NotifyOnReceptionStart",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "NotifyOnVipArrival",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "NotifyOnCheckInExceptions",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "NotifyOnReceptionStart",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "NotifyOnVipArrival",
                schema: "inviteme",
                table: "wedding_receptions");
        }
    }
}

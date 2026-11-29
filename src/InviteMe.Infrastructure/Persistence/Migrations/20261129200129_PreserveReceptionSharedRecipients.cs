using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PreserveReceptionSharedRecipients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "guest_id",
                schema: "inviteme",
                table: "thank_you_send_jobs",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "recipient_name_snapshot",
                schema: "inviteme",
                table: "thank_you_send_jobs",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "source_guest_id",
                schema: "inviteme",
                table: "thank_you_send_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "guest_id",
                schema: "inviteme",
                table: "thank_you_messages",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "recipient_name_snapshot",
                schema: "inviteme",
                table: "thank_you_messages",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "source_guest_id",
                schema: "inviteme",
                table: "thank_you_messages",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "recipient_name_snapshot",
                schema: "inviteme",
                table: "thank_you_send_jobs");

            migrationBuilder.DropColumn(
                name: "source_guest_id",
                schema: "inviteme",
                table: "thank_you_send_jobs");

            migrationBuilder.DropColumn(
                name: "recipient_name_snapshot",
                schema: "inviteme",
                table: "thank_you_messages");

            migrationBuilder.DropColumn(
                name: "source_guest_id",
                schema: "inviteme",
                table: "thank_you_messages");

            migrationBuilder.AlterColumn<Guid>(
                name: "guest_id",
                schema: "inviteme",
                table: "thank_you_send_jobs",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "guest_id",
                schema: "inviteme",
                table: "thank_you_messages",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddThankYouSendBatchReceptionScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "thank_you_send_batches",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reception_type_snapshot",
                schema: "inviteme",
                table: "thank_you_send_batches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "thank_you_send_batches");

            migrationBuilder.DropColumn(
                name: "reception_type_snapshot",
                schema: "inviteme",
                table: "thank_you_send_batches");
        }
    }
}

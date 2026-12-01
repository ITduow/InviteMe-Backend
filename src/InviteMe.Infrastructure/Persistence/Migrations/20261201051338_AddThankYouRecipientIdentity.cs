using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddThankYouRecipientIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "thank_you_identity_id",
                schema: "inviteme",
                table: "planning_guests",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_planning_guests_thank_you_identity",
                schema: "inviteme",
                table: "planning_guests",
                columns: new[] { "WeddingId", "thank_you_identity_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_planning_guests_thank_you_identity",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "thank_you_identity_id",
                schema: "inviteme",
                table: "planning_guests");
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddInvitationDeliveryTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "delivery_preference",
                schema: "inviteme",
                table: "reception_invitations",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "UNASSIGNED");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "link_shared_at",
                schema: "inviteme",
                table: "reception_invitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "link_shared_by",
                schema: "inviteme",
                table: "reception_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "printed_exported_at",
                schema: "inviteme",
                table: "reception_invitations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "printed_exported_by",
                schema: "inviteme",
                table: "reception_invitations",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_reception_invitations_link_shared_by",
                schema: "inviteme",
                table: "reception_invitations",
                column: "link_shared_by");

            migrationBuilder.CreateIndex(
                name: "IX_reception_invitations_printed_exported_by",
                schema: "inviteme",
                table: "reception_invitations",
                column: "printed_exported_by");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_invitations_delivery_preference",
                schema: "inviteme",
                table: "reception_invitations",
                sql: "delivery_preference IN ('UNASSIGNED','ONLINE','PRINTED','BOTH')");

            migrationBuilder.AddForeignKey(
                name: "fk_reception_invitations_link_shared_by",
                schema: "inviteme",
                table: "reception_invitations",
                column: "link_shared_by",
                principalSchema: "inviteme",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_reception_invitations_printed_exported_by",
                schema: "inviteme",
                table: "reception_invitations",
                column: "printed_exported_by",
                principalSchema: "inviteme",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_reception_invitations_link_shared_by",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropForeignKey(
                name: "fk_reception_invitations_printed_exported_by",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropIndex(
                name: "IX_reception_invitations_link_shared_by",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropIndex(
                name: "IX_reception_invitations_printed_exported_by",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_invitations_delivery_preference",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "delivery_preference",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "link_shared_at",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "link_shared_by",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "printed_exported_at",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "printed_exported_by",
                schema: "inviteme",
                table: "reception_invitations");
        }
    }
}

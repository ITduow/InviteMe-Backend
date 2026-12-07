using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddGiftReceptionId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "gifts",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE inviteme.gifts AS g
                SET reception_id = ri.reception_id
                FROM inviteme.reception_invitations AS ri
                WHERE g.guest_id = ri."Id"
                  AND g.reception_id IS NULL
                  AND ri.reception_id IS NOT NULL
                  AND NOT (g.declared_by_guest AND g.status = 'PENDING');
                """);

            migrationBuilder.CreateIndex(
                name: "ix_planning_gifts_wedding_reception",
                schema: "inviteme",
                table: "gifts",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.AddForeignKey(
                name: "fk_planning_gifts_reception",
                schema: "inviteme",
                table: "gifts",
                column: "reception_id",
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_planning_gifts_reception",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.DropIndex(
                name: "ix_planning_gifts_wedding_reception",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "gifts");
        }
    }
}

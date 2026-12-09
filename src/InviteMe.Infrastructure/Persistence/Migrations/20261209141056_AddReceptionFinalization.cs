using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionFinalization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_status",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FinalizedAt",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "FinalizedBy",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_status",
                schema: "inviteme",
                table: "wedding_receptions",
                sql: "\"Status\" IN ('ACTIVE','DELETING','FINALIZED')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_status",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "FinalizedAt",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "FinalizedBy",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_status",
                schema: "inviteme",
                table: "wedding_receptions",
                sql: "\"Status\" IN ('ACTIVE','DELETING')");
        }
    }
}

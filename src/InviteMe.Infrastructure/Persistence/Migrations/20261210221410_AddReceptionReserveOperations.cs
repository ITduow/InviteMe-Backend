using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionReserveOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReceptionStartedAt",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsReserve",
                schema: "inviteme",
                table: "seating_tables",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReserveOpenedAt",
                schema: "inviteme",
                table: "seating_tables",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int[]>(
                name: "SeatNumbers",
                schema: "inviteme",
                table: "reception_arrival_records",
                type: "integer[]",
                nullable: false,
                defaultValue: new int[0]);

            migrationBuilder.AddColumn<Guid>(
                name: "TableId",
                schema: "inviteme",
                table: "reception_arrival_records",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_reception_arrival_records_TableId",
                schema: "inviteme",
                table: "reception_arrival_records",
                column: "TableId");

            migrationBuilder.AddCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records",
                sql: "\"Status\" IN ('WAITING','OFFICIAL','NOT_ADMITTED','EXCEPTION_ENTRY','WALK_IN_ADMITTED')");

            migrationBuilder.AddForeignKey(
                name: "FK_reception_arrival_records_seating_tables_TableId",
                schema: "inviteme",
                table: "reception_arrival_records",
                column: "TableId",
                principalSchema: "inviteme",
                principalTable: "seating_tables",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_reception_arrival_records_seating_tables_TableId",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.DropIndex(
                name: "IX_reception_arrival_records_TableId",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.DropCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.DropColumn(
                name: "ReceptionStartedAt",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "IsReserve",
                schema: "inviteme",
                table: "seating_tables");

            migrationBuilder.DropColumn(
                name: "ReserveOpenedAt",
                schema: "inviteme",
                table: "seating_tables");

            migrationBuilder.DropColumn(
                name: "SeatNumbers",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.DropColumn(
                name: "TableId",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.AddCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records",
                sql: "\"Status\" IN ('WAITING','OFFICIAL','NOT_ADMITTED','EXCEPTION_ENTRY')");
        }
    }
}

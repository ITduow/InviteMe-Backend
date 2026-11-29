using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionSeatingPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_planning_tables_WeddingId_Side_Row_Column",
                schema: "inviteme",
                table: "planning_tables");

            migrationBuilder.DropPrimaryKey(
                name: "PK_planning_seating_plans",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.DropIndex(
                name: "IX_planning_seating_plans_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.AddColumn<Guid>(
                name: "Id",
                schema: "inviteme",
                table: "planning_seating_plans",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.Sql("UPDATE inviteme.planning_seating_plans SET \"Id\" = \"WeddingId\" WHERE \"Id\" = '00000000-0000-0000-0000-000000000000' AND reception_id IS NULL;");
            migrationBuilder.Sql("UPDATE inviteme.planning_seating_plans SET \"Id\" = reception_id WHERE \"Id\" = '00000000-0000-0000-0000-000000000000' AND reception_id IS NOT NULL;");

            migrationBuilder.AddPrimaryKey(
                name: "PK_planning_seating_plans",
                schema: "inviteme",
                table: "planning_seating_plans",
                column: "Id");

            migrationBuilder.CreateIndex(
                name: "IX_planning_tables_WeddingId_reception_id_Side_Row_Column",
                schema: "inviteme",
                table: "planning_tables",
                columns: new[] { "WeddingId", "reception_id", "Side", "Row", "Column" },
                unique: true,
                filter: "reception_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_planning_tables_WeddingId_Side_Row_Column",
                schema: "inviteme",
                table: "planning_tables",
                columns: new[] { "WeddingId", "Side", "Row", "Column" },
                unique: true,
                filter: "reception_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_planning_seating_plans_WeddingId",
                schema: "inviteme",
                table: "planning_seating_plans",
                column: "WeddingId",
                unique: true,
                filter: "reception_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_planning_seating_plans_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_seating_plans",
                columns: new[] { "WeddingId", "reception_id" },
                unique: true,
                filter: "reception_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_planning_tables_WeddingId_reception_id_Side_Row_Column",
                schema: "inviteme",
                table: "planning_tables");

            migrationBuilder.DropIndex(
                name: "IX_planning_tables_WeddingId_Side_Row_Column",
                schema: "inviteme",
                table: "planning_tables");

            migrationBuilder.DropPrimaryKey(
                name: "PK_planning_seating_plans",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.DropIndex(
                name: "IX_planning_seating_plans_WeddingId",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.DropIndex(
                name: "IX_planning_seating_plans_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.DropColumn(
                name: "Id",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.AddPrimaryKey(
                name: "PK_planning_seating_plans",
                schema: "inviteme",
                table: "planning_seating_plans",
                column: "WeddingId");

            migrationBuilder.CreateIndex(
                name: "IX_planning_tables_WeddingId_Side_Row_Column",
                schema: "inviteme",
                table: "planning_tables",
                columns: new[] { "WeddingId", "Side", "Row", "Column" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_planning_seating_plans_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_seating_plans",
                columns: new[] { "WeddingId", "reception_id" });
        }
    }
}

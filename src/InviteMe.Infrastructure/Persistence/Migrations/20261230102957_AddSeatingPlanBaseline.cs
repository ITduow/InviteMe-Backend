using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSeatingPlanBaseline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "seating_plan_baselines",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourcePlanVersion = table.Column<int>(type: "integer", nullable: false),
                    CapturedTrigger = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CapturedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CapturedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    SnapshotJson = table.Column<JsonDocument>(type: "jsonb", nullable: false),
                    reception_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_seating_plan_baselines", x => x.Id);
                    table.CheckConstraint("ck_seating_baseline_trigger", "\"CapturedTrigger\" IN ('AUTO_ON_RECEPTION_START','MANUAL')");
                    table.ForeignKey(
                        name: "FK_seating_plan_baselines_wedding_receptions_WeddingId_recepti~",
                        columns: x => new { x.WeddingId, x.reception_id },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_seating_plan_baselines_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_seating_plan_baselines_WeddingId",
                schema: "inviteme",
                table: "seating_plan_baselines",
                column: "WeddingId",
                unique: true,
                filter: "reception_id IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_seating_plan_baselines_WeddingId_reception_id",
                schema: "inviteme",
                table: "seating_plan_baselines",
                columns: new[] { "WeddingId", "reception_id" },
                unique: true,
                filter: "reception_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "seating_plan_baselines",
                schema: "inviteme");
        }
    }
}

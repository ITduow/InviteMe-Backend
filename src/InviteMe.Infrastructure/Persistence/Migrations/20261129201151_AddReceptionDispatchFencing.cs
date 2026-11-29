using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionDispatchFencing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GiverNameSnapshot",
                schema: "inviteme",
                table: "planning_gift_proofs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceGuestId",
                schema: "inviteme",
                table: "planning_gift_proofs",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "reception_dispatches",
                schema: "inviteme",
                columns: table => new
                {
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AdmittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Resolution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ProofDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ResolvedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolvedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reception_dispatches", x => new { x.JobId, x.Kind });
                    table.ForeignKey(
                        name: "FK_reception_dispatches_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retained_reminder_rounds",
                schema: "inviteme",
                columns: table => new
                {
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_retained_reminder_rounds", x => new { x.WeddingId, x.CreatedAt });
                    table.ForeignKey(
                        name: "FK_retained_reminder_rounds_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_reception_dispatches_WeddingId_ReceptionId",
                schema: "inviteme",
                table: "reception_dispatches",
                columns: new[] { "WeddingId", "ReceptionId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "reception_dispatches",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "retained_reminder_rounds",
                schema: "inviteme");

            migrationBuilder.DropColumn(
                name: "GiverNameSnapshot",
                schema: "inviteme",
                table: "planning_gift_proofs");

            migrationBuilder.DropColumn(
                name: "SourceGuestId",
                schema: "inviteme",
                table: "planning_gift_proofs");
        }
    }
}

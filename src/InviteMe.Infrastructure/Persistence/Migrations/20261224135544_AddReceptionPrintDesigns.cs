using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionPrintDesigns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "printed_card_records",
                schema: "inviteme",
                columns: table => new
                {
                    ReceptionInvitationId = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    DesignId = table.Column<Guid>(type: "uuid", nullable: false),
                    DesignVersion = table.Column<int>(type: "integer", nullable: false),
                    RecipientName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Honorific = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    TokenDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ExportedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_printed_card_records", x => x.ReceptionInvitationId);
                    table.ForeignKey(
                        name: "FK_printed_card_records_reception_invitations_ReceptionInvitat~",
                        column: x => x.ReceptionInvitationId,
                        principalSchema: "inviteme",
                        principalTable: "reception_invitations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "reception_print_designs",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    CardType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Size = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DraftJson = table.Column<string>(type: "jsonb", nullable: false),
                    FinalizedJson = table.Column<string>(type: "jsonb", nullable: true),
                    FinalizedFactsJson = table.Column<string>(type: "jsonb", nullable: true),
                    FinalizedVersion = table.Column<int>(type: "integer", nullable: false),
                    FinalizedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FinalizedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reception_print_designs", x => x.Id);
                    table.CheckConstraint("ck_reception_print_design_finalized", "(\"FinalizedJson\" IS NULL) = (\"FinalizedAt\" IS NULL) AND (NOT \"IsActive\" OR \"FinalizedJson\" IS NOT NULL)");
                    table.CheckConstraint("ck_reception_print_design_type", "\"CardType\" IN ('FLAT','BIFOLD','TRIFOLD')");
                    table.ForeignKey(
                        name: "FK_reception_print_designs_wedding_receptions_WeddingId_Recept~",
                        columns: x => new { x.WeddingId, x.ReceptionId },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_printed_card_records_WeddingId_ReceptionId",
                schema: "inviteme",
                table: "printed_card_records",
                columns: new[] { "WeddingId", "ReceptionId" });

            migrationBuilder.CreateIndex(
                name: "uq_reception_print_designs_active",
                schema: "inviteme",
                table: "reception_print_designs",
                column: "ReceptionId",
                unique: true,
                filter: "\"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "uq_reception_print_designs_format",
                schema: "inviteme",
                table: "reception_print_designs",
                columns: new[] { "ReceptionId", "CardType", "Size" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "printed_card_records",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "reception_print_designs",
                schema: "inviteme");
        }
    }
}

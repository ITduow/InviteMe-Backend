using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReceptionArrivalRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "reception_arrival_records",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: true),
                    GuestName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    PeopleCount = table.Column<int>(type: "integer", nullable: false),
                    ArrivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RecordedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    LinkedGuestId = table.Column<Guid>(type: "uuid", nullable: true),
                    OfficialPlaceIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    DecidedBy = table.Column<Guid>(type: "uuid", nullable: true),
                    DecidedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reception_arrival_records", x => x.Id);
                    table.CheckConstraint("ck_arrival_exception", "\"Status\" <> 'EXCEPTION_ENTRY' OR (\"DecidedBy\" IS NOT NULL AND \"DecidedAt\" IS NOT NULL AND \"Note\" IS NOT NULL AND length(trim(\"Note\")) > 0)");
                    table.CheckConstraint("ck_arrival_official", "\"Status\" <> 'OFFICIAL' OR (\"LinkedGuestId\" IS NOT NULL AND cardinality(\"OfficialPlaceIds\") = \"PeopleCount\")");
                    table.CheckConstraint("ck_arrival_people", "\"PeopleCount\" BETWEEN 1 AND 50");
                    table.CheckConstraint("ck_arrival_status", "\"Status\" IN ('WAITING','OFFICIAL','NOT_ADMITTED','EXCEPTION_ENTRY')");
                    table.ForeignKey(
                        name: "FK_reception_arrival_records_planning_guests_LinkedGuestId",
                        column: x => x.LinkedGuestId,
                        principalSchema: "inviteme",
                        principalTable: "planning_guests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_reception_arrival_records_wedding_receptions_WeddingId_Rece~",
                        columns: x => new { x.WeddingId, x.ReceptionId },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reception_arrival_records_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_reception_arrival_records_WeddingId_ReceptionId_ArrivedAt",
                schema: "inviteme",
                table: "reception_arrival_records",
                columns: new[] { "WeddingId", "ReceptionId", "ArrivedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "reception_arrival_records",
                schema: "inviteme");
        }
    }
}

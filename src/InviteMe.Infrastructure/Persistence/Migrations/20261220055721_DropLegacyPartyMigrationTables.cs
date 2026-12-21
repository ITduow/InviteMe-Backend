using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DropLegacyPartyMigrationTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "legacy_party_invitation_links",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "party_migration_reconciliations",
                schema: "inviteme");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "legacy_party_invitation_links",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    guest_id_map_json = table.Column<string>(type: "jsonb", nullable: false),
                    local_party_id = table.Column<Guid>(type: "uuid", nullable: false),
                    original_party_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reception_invitation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    wedding_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_legacy_party_invitation_links", x => x.Id);
                    table.ForeignKey(
                        name: "FK_legacy_party_invitation_links_parties_wedding_id_local_part~",
                        columns: x => new { x.wedding_id, x.local_party_id },
                        principalSchema: "inviteme",
                        principalTable: "parties",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_legacy_party_invitation_links_reception_invitations_recepti~",
                        column: x => x.reception_invitation_id,
                        principalSchema: "inviteme",
                        principalTable: "reception_invitations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_legacy_party_invitation_links_weddings_wedding_id",
                        column: x => x.wedding_id,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "party_migration_reconciliations",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    details_json = table.Column<string>(type: "jsonb", nullable: false),
                    kind = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    local_party_id = table.Column<Guid>(type: "uuid", nullable: true),
                    original_party_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reception_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reception_invitation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    wedding_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_party_migration_reconciliations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_party_migration_reconciliations_weddings_wedding_id",
                        column: x => x.wedding_id,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_legacy_party_links_token",
                schema: "inviteme",
                table: "legacy_party_invitation_links",
                column: "token");

            migrationBuilder.CreateIndex(
                name: "ix_legacy_party_links_wedding_party",
                schema: "inviteme",
                table: "legacy_party_invitation_links",
                columns: new[] { "wedding_id", "local_party_id" });

            migrationBuilder.CreateIndex(
                name: "uq_legacy_party_links_token_invitation",
                schema: "inviteme",
                table: "legacy_party_invitation_links",
                columns: new[] { "token", "reception_invitation_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_party_migration_reconciliations_wedding_kind",
                schema: "inviteme",
                table: "party_migration_reconciliations",
                columns: new[] { "wedding_id", "kind" });
        }
    }
}

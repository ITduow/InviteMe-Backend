using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Sprint1_WorkspaceAndNamedReceptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InvitationTitle",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MapUrl",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Name",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "WelcomeAt",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "reception_type_snapshot",
                schema: "inviteme",
                table: "thank_you_send_batches",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16,
                oldNullable: true);

            migrationBuilder.Sql("""
                WITH ranked AS (
                    SELECT "Id",
                           "WeddingId",
                           "Type",
                           row_number() OVER (PARTITION BY "WeddingId", "Type" ORDER BY "CreatedAt", "Id") AS rn,
                           count(*) OVER (PARTITION BY "WeddingId", "Type") AS cnt
                    FROM inviteme.wedding_receptions
                )
                UPDATE inviteme.wedding_receptions AS r
                SET "Name" = CASE
                    WHEN r."Name" IS NOT NULL AND length(btrim(r."Name")) > 0 THEN btrim(r."Name")
                    WHEN ranked."Type" = 'GROOM' THEN 'Tiệc nhà trai'
                    WHEN ranked."Type" = 'BRIDE' THEN 'Tiệc nhà gái'
                    WHEN ranked."Type" = 'JOINT' THEN 'Tiệc chung'
                    WHEN ranked.cnt > 1 THEN 'Tiệc cưới #' || ranked.rn::text
                    ELSE 'Tiệc cưới'
                END
                FROM ranked
                WHERE r."Id" = ranked."Id";
                """);

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "character varying(120)",
                maxLength: 120,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(120)",
                oldMaxLength: 120,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_wedding_receptions_WeddingId_Status_StartsAt",
                schema: "inviteme",
                table: "wedding_receptions",
                columns: new[] { "WeddingId", "Status", "StartsAt" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_name",
                schema: "inviteme",
                table: "wedding_receptions",
                sql: "length(btrim(\"Name\")) > 0 AND length(\"Name\") <= 120");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_welcome",
                schema: "inviteme",
                table: "wedding_receptions",
                sql: "\"WelcomeAt\" IS NULL OR \"StartsAt\" IS NULL OR \"WelcomeAt\" <= \"StartsAt\"");

            migrationBuilder.DropIndex(
                name: "IX_wedding_receptions_WeddingId_Type",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_type",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "Type",
                schema: "inviteme",
                table: "wedding_receptions");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Type",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.Sql("""
                WITH mapped AS (
                    SELECT "Id",
                           "WeddingId",
                           CASE
                               WHEN "Name" = 'Tiệc nhà trai' THEN 'GROOM'
                               WHEN "Name" = 'Tiệc nhà gái' THEN 'BRIDE'
                               WHEN "Name" = 'Tiệc chung' THEN 'JOINT'
                               ELSE 'UNCLASSIFIED'
                           END AS candidate_type,
                           row_number() OVER (
                               PARTITION BY "WeddingId",
                               CASE
                                   WHEN "Name" = 'Tiệc nhà trai' THEN 'GROOM'
                                   WHEN "Name" = 'Tiệc nhà gái' THEN 'BRIDE'
                                   WHEN "Name" = 'Tiệc chung' THEN 'JOINT'
                                   ELSE 'UNCLASSIFIED'
                               END
                               ORDER BY "CreatedAt", "Id"
                           ) AS rn
                    FROM inviteme.wedding_receptions
                )
                UPDATE inviteme.wedding_receptions AS r
                SET "Type" = CASE WHEN mapped.rn = 1 THEN mapped.candidate_type ELSE 'UNCLASSIFIED' END,
                    "IsLegacy" = CASE WHEN mapped.rn = 1 AND mapped.candidate_type <> 'UNCLASSIFIED' THEN r."IsLegacy" ELSE TRUE END
                FROM mapped
                WHERE r."Id" = mapped."Id";
                """);

            migrationBuilder.AlterColumn<string>(
                name: "Type",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(16)",
                oldMaxLength: 16,
                oldNullable: true);

            migrationBuilder.DropIndex(
                name: "IX_wedding_receptions_WeddingId_Status_StartsAt",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_name",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_welcome",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "InvitationTitle",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "MapUrl",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "Name",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "WelcomeAt",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.AlterColumn<string>(
                name: "reception_type_snapshot",
                schema: "inviteme",
                table: "thank_you_send_batches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(120)",
                oldMaxLength: 120,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_wedding_receptions_WeddingId_Type",
                schema: "inviteme",
                table: "wedding_receptions",
                columns: new[] { "WeddingId", "Type" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_type",
                schema: "inviteme",
                table: "wedding_receptions",
                sql: "\"Type\" IN ('UNCLASSIFIED','GROOM','BRIDE','JOINT') AND (\"Type\" <> 'UNCLASSIFIED' OR \"IsLegacy\")");
        }
    }
}

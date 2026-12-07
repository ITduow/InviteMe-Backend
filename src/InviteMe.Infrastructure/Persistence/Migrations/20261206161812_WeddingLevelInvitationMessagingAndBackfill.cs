using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WeddingLevelInvitationMessagingAndBackfill : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "party_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_party_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "party_id", "channel" },
                unique: true,
                filter: "party_id IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_send_jobs_parties_party_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                column: "party_id",
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.Sql("""
                WITH best_reception_design AS (
                    SELECT DISTINCT ON ("WeddingId")
                        "WeddingId",
                        "DraftDocumentJson",
                        "PublishedSnapshotJson",
                        "Status",
                        "Version"
                    FROM inviteme.wedding_reception_invitations
                    WHERE "DraftDocumentJson" IS NOT NULL
                    ORDER BY "WeddingId",
                        CASE WHEN "Status" = 'PUBLISHED' THEN 0 ELSE 1 END,
                        "PublishedAt" DESC NULLS LAST,
                        "Version" DESC
                )
                UPDATE inviteme.wedding_settings ws
                SET invitation_draft_document_json = brd."DraftDocumentJson",
                    invitation_published_snapshot_json = CASE
                        WHEN brd."Status" = 'PUBLISHED' AND brd."PublishedSnapshotJson" IS NOT NULL THEN brd."PublishedSnapshotJson"
                        ELSE NULL
                    END,
                    invitation_design_status = CASE
                        WHEN brd."Status" = 'PUBLISHED' AND brd."PublishedSnapshotJson" IS NOT NULL THEN 'PUBLISHED'
                        ELSE 'DRAFT'
                    END,
                    invitation_design_version = GREATEST(ws.invitation_design_version, brd."Version", 1)
                FROM best_reception_design brd
                WHERE ws.wedding_id = brd."WeddingId"
                  AND ws.invitation_draft_document_json IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_invitation_send_jobs_parties_party_id",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropIndex(
                name: "uq_invitation_send_jobs_party_channel",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropColumn(
                name: "party_id",
                schema: "inviteme",
                table: "invitation_send_jobs");
        }
    }
}

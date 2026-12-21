using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EqualPartyMembers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropIndex(
                name: "uq_invitation_send_jobs_party_channel",
                schema: "inviteme",
                table: "invitation_send_jobs");

            // Move missing individual details before retiring the old relationship.
            migrationBuilder.Sql("""
                UPDATE inviteme.guests g SET
                    "Honorific" = coalesce(g."Honorific", p."Honorific"),
                    "Phone" = coalesce(g."Phone", p."Phone"),
                    "Email" = coalesce(g."Email", p."Email")
                FROM inviteme.parties p WHERE g."Id" = p."LeaderGuestId"
                    AND g."PartyId" = p."Id" AND g."WeddingId" = p."WeddingId";
                UPDATE inviteme.invitation_slots SET "Role" = 'MEMBER'
                    WHERE "Role" IN ('PRIMARY','COMPANION') AND "PersonGuestId" IS NOT NULL;
                WITH roster AS (
                    SELECT "PartyId", count(*) AS n,
                        string_agg("FullName", ' & ' ORDER BY "FullName" COLLATE "C") AS label,
                        CASE WHEN count(*)=1 THEN min("Honorific") END AS title,
                        CASE WHEN count(DISTINCT lower("Email"))=1 THEN min("Email") END AS email,
                        CASE WHEN count(DISTINCT "Phone")=1 THEN min("Phone") END AS phone
                    FROM inviteme.guests WHERE "ArchivedAt" IS NULL GROUP BY "PartyId"
                )
                UPDATE inviteme.parties p SET "RecipientName" = CASE WHEN length(r.label)<=150 THEN r.label ELSE 'Nhóm '||r.n||' khách' END,
                    "Honorific"=r.title, "Email"=r.email, "Phone"=r.phone
                FROM roster r WHERE p."Id"=r."PartyId";
                """);

            migrationBuilder.DropColumn(
                name: "LeaderGuestId",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.AddColumn<Guid>(
                name: "member_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "reception_invitation_id", "channel", "recipient" },
                unique: true,
                filter: "reception_invitation_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_party_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "party_id", "channel", "recipient" },
                unique: true,
                filter: "party_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropIndex(
                name: "uq_invitation_send_jobs_party_channel",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropColumn(
                name: "member_id",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.AddColumn<Guid>(
                name: "LeaderGuestId",
                schema: "inviteme",
                table: "parties",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "reception_invitation_id", "channel" },
                unique: true,
                filter: "reception_invitation_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_party_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "party_id", "channel" },
                unique: true,
                filter: "party_id IS NOT NULL");
        }
    }
}

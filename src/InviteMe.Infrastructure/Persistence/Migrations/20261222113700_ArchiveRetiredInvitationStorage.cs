using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InviteMe.Infrastructure.Persistence.Migrations;

[DbContext(typeof(InviteMeDbContext))]
[Migration("20261222113700_ArchiveRetiredInvitationStorage")]
public sealed class ArchiveRetiredInvitationStorage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            -- Populate direct ownership for old single-reception invitations that did not store a reception id.
            WITH members AS (
                SELECT DISTINCT ON (s."PersonGuestId") s."PersonGuestId", s."InvitationId", s."Position", s."AttendanceStatus"
                FROM inviteme.invitation_slots s
                JOIN inviteme.reception_invitations i ON i."Id" = s."InvitationId"
                WHERE s."PersonGuestId" IS NOT NULL AND s."ArchivedAt" IS NULL AND i."ArchivedAt" IS NULL
                ORDER BY s."PersonGuestId", s."ReceptionId" NULLS LAST, s."Position", s."Id"
            )
            UPDATE inviteme.guests AS p
            SET "ReceptionInvitationId" = m."InvitationId", "InvitationOrder" = m."Position", "AttendanceStatus" = m."AttendanceStatus"
            FROM members AS m
            WHERE p."Id" = m."PersonGuestId" AND p."ReceptionInvitationId" IS NULL AND p."ArchivedAt" IS NULL;

            UPDATE inviteme.seat_assignments AS a
            SET old_place_id = a."PlaceId", "PlaceId" = p."Id", "PersonGuestId" = p."Id"
            FROM inviteme.invitation_slots AS s
            JOIN inviteme.guests AS p ON p."Id" = s."PersonGuestId" AND p."ReceptionInvitationId" = s."InvitationId"
            WHERE a."PlaceId" = s."Id" AND a."PersonGuestId" IS NULL AND s."ArchivedAt" IS NULL;

            UPDATE inviteme.guest_check_ins
            SET legacy_place_id = "PlaceId", legacy_participant_id = "ParticipantId",
                "PlaceId" = "PersonGuestId", "ParticipantId" = "PersonGuestId"
            WHERE legacy_place_id IS NULL AND "PersonGuestId" IS NOT NULL AND "PlaceId" <> "PersonGuestId";

            -- Keep the complete historical records, including rows that never had a named guest.
            ALTER TABLE inviteme.invitation_slots RENAME TO archived_invitation_slots;
            ALTER TABLE inviteme.slot_dietary_notes RENAME TO archived_slot_dietary_notes;

            -- Archived rows are snapshots. They cannot prevent normal changes to live guests and invitations.
            ALTER TABLE inviteme.archived_invitation_slots
                DROP CONSTRAINT "FK_invitation_slots_guests_WeddingId_PartyId_PersonGuestId",
                DROP CONSTRAINT "FK_invitation_slots_reception_invitations_WeddingId_PartyId_In~";
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new System.NotSupportedException("Retired invitation storage cannot be restored as live storage after Guest-based writes.");
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations;

public partial class UnifySeatAssignmentGuestId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            LOCK TABLE inviteme.seat_assignments IN ACCESS EXCLUSIVE MODE;

            -- 1. Drop orphaned seat assignments whose guest no longer exists in inviteme.guests.
            DELETE FROM inviteme.seat_assignments s
            WHERE NOT EXISTS (
                SELECT 1 FROM inviteme.guests g
                WHERE g."Id" = COALESCE(s."PersonGuestId", s."PlaceId")
            )
            AND NOT EXISTS (
                SELECT 1 FROM inviteme.guests g
                WHERE g."Id" = s."PlaceId"
            );

            -- 2. Backfill NULL PersonGuestId from PlaceId when PlaceId is a valid guest.
            UPDATE inviteme.seat_assignments s
            SET "PersonGuestId" = s."PlaceId"
            WHERE s."PersonGuestId" IS NULL
              AND EXISTS (SELECT 1 FROM inviteme.guests g WHERE g."Id" = s."PlaceId");

            -- 3. Align stale PersonGuestId to PlaceId when only PlaceId references an existing guest.
            UPDATE inviteme.seat_assignments s
            SET "PersonGuestId" = s."PlaceId"
            WHERE s."PersonGuestId" IS DISTINCT FROM s."PlaceId"
              AND NOT EXISTS (SELECT 1 FROM inviteme.guests g WHERE g."Id" = s."PersonGuestId")
              AND EXISTS (SELECT 1 FROM inviteme.guests g WHERE g."Id" = s."PlaceId");

            -- 4. Reconcile mismatched rows where PersonGuestId references a valid guest distinct from PlaceId.
            DELETE FROM inviteme.seat_assignments s
            WHERE s."PersonGuestId" IS DISTINCT FROM s."PlaceId"
              AND EXISTS (
                  SELECT 1 FROM inviteme.seat_assignments existing
                  WHERE existing."PlaceId" = s."PersonGuestId"
              );

            DELETE FROM inviteme.seat_assignments a
            USING inviteme.seat_assignments b
            WHERE a."PersonGuestId" IS NOT NULL
              AND a."PersonGuestId" = b."PersonGuestId"
              AND a."PlaceId" <> b."PlaceId"
              AND a."PlaceId" > b."PlaceId";

            UPDATE inviteme.seat_assignments s
            SET "PlaceId" = s."PersonGuestId"
            WHERE s."PersonGuestId" IS DISTINCT FROM s."PlaceId"
              AND EXISTS (SELECT 1 FROM inviteme.guests g WHERE g."Id" = s."PersonGuestId");

            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1 FROM inviteme.seat_assignments s
                    WHERE s."PersonGuestId" IS DISTINCT FROM s."PlaceId"
                       OR NOT EXISTS (SELECT 1 FROM inviteme.guests g WHERE g."Id" = s."PlaceId")
                ) THEN
                    RAISE EXCEPTION 'Missing or conflicting guest identity in seat_assignments';
                END IF;
            END $$;

            ALTER TABLE inviteme.seat_assignments RENAME COLUMN "PlaceId" TO "GuestId";
            ALTER TABLE inviteme.seat_assignments
                ADD CONSTRAINT "FK_seat_assignments_guests_GuestId" FOREIGN KEY ("GuestId")
                REFERENCES inviteme.guests ("Id") ON DELETE CASCADE;
            ALTER TABLE inviteme.seat_assignments DROP COLUMN "PersonGuestId";
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE inviteme.seat_assignments RENAME COLUMN "GuestId" TO "PlaceId";
            ALTER TABLE inviteme.seat_assignments ADD COLUMN "PersonGuestId" uuid;
            UPDATE inviteme.seat_assignments SET "PersonGuestId" = "PlaceId";
            ALTER TABLE inviteme.seat_assignments
                ADD CONSTRAINT "FK_seat_assignments_guests_PersonGuestId" FOREIGN KEY ("PersonGuestId")
                REFERENCES inviteme.guests ("Id") ON DELETE CASCADE,
                DROP CONSTRAINT "FK_seat_assignments_guests_GuestId";
            """);
    }
}

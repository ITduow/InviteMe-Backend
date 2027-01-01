using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations;

public partial class UnifySeatAssignmentGuestId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            LOCK TABLE inviteme.seat_assignments IN ACCESS EXCLUSIVE MODE;
            DO $$
            BEGIN
                IF EXISTS (SELECT FROM inviteme.seat_assignments WHERE "PersonGuestId" IS DISTINCT FROM "PlaceId") THEN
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

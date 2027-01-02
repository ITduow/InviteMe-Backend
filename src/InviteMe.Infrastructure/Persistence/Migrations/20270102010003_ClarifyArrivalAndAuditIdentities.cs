using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations;

public partial class ClarifyArrivalAndAuditIdentities : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE inviteme.reception_arrival_records RENAME CONSTRAINT "FK_reception_arrival_records_reception_invitations_LinkedGuest~"
                TO "FK_reception_arrival_records_reception_invitations_LinkedRecep~";
            """);
        migrationBuilder.RenameColumn("LinkedGuestId", "reception_arrival_records", "LinkedReceptionInvitationId", "inviteme");
        migrationBuilder.RenameColumn("OfficialPlaceIds", "reception_arrival_records", "OfficialGuestIds", "inviteme");
        migrationBuilder.RenameColumn("actor_guest_id", "audit_logs", "legacy_actor_guest_id", "inviteme");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE inviteme.reception_arrival_records RENAME CONSTRAINT "FK_reception_arrival_records_reception_invitations_LinkedRecep~"
                TO "FK_reception_arrival_records_reception_invitations_LinkedGuest~";
            """);
        migrationBuilder.RenameColumn("legacy_actor_guest_id", "audit_logs", "actor_guest_id", "inviteme");
        migrationBuilder.RenameColumn("OfficialGuestIds", "reception_arrival_records", "OfficialPlaceIds", "inviteme");
        migrationBuilder.RenameColumn("LinkedReceptionInvitationId", "reception_arrival_records", "LinkedGuestId", "inviteme");
    }
}

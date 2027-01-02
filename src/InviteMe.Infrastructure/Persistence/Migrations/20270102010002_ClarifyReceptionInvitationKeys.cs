using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations;

public partial class ClarifyReceptionInvitationKeys : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        RenameKeys(migrationBuilder, "guest_id", "reception_invitation_id");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        RenameKeys(migrationBuilder, "reception_invitation_id", "guest_id");

    private static void RenameKeys(MigrationBuilder migrationBuilder, string from, string to)
    {
        foreach (var table in new[]
        {
            "rsvp_responses", "rsvp_change_requests", "invitation_rsvp_locks", "rsvp_reminders",
            "gifts", "gift_proofs", "thank_you_messages", "thank_you_send_jobs"
        })
            migrationBuilder.RenameColumn(name: from, schema: "inviteme", table: table, newName: to);

        migrationBuilder.RenameColumn(name: "actor_" + from, schema: "inviteme",
            table: "rsvp_response_history", newName: "actor_" + to);
    }
}

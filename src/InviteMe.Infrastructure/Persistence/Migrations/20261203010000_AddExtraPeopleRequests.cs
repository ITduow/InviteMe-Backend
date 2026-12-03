using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InviteMe.Infrastructure.Persistence.Migrations;

[DbContext(typeof(InviteMeDbContext))]
[Migration("20261203010000_AddExtraPeopleRequests")]
public sealed class AddExtraPeopleRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint("ck_planning_rsvp_requests_reason", "planning_rsvp_requests", "inviteme");
        migrationBuilder.AddCheckConstraint("ck_planning_rsvp_requests_reason", "planning_rsvp_requests",
            "reason IN ('DEADLINE_PASSED','LOCKED','EXTRA_PEOPLE')", "inviteme");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Preserve requests on rollback without pretending the extension has been approved.
        migrationBuilder.Sql("UPDATE inviteme.planning_rsvp_requests SET reason='LOCKED' WHERE reason='EXTRA_PEOPLE'");
        migrationBuilder.DropCheckConstraint("ck_planning_rsvp_requests_reason", "planning_rsvp_requests", "inviteme");
        migrationBuilder.AddCheckConstraint("ck_planning_rsvp_requests_reason", "planning_rsvp_requests",
            "reason IN ('DEADLINE_PASSED','LOCKED')", "inviteme");
    }
}

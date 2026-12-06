using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EmptyPublicRsvpSelection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvps_status",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps",
                sql: "(status = 'ATTENDING' AND confirmed_party_size >= 0 AND maybe_party_size >= 0) OR (status = 'MAYBE' AND confirmed_party_size = 0 AND maybe_party_size >= 1) OR (status IN ('DECLINED','PENDING') AND confirmed_party_size = 0 AND maybe_party_size = 0)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvps_status",
                schema: "inviteme",
                table: "planning_rsvps",
                sql: "status IN ('PENDING','ATTENDING','MAYBE','DECLINED')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvps_status",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps",
                sql: "(status = 'ATTENDING' AND confirmed_party_size >= 0 AND maybe_party_size >= 0) OR (status = 'MAYBE' AND confirmed_party_size = 0 AND maybe_party_size >= 1) OR (status = 'DECLINED' AND confirmed_party_size = 0 AND maybe_party_size = 0)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvps_status",
                schema: "inviteme",
                table: "planning_rsvps",
                sql: "status IN ('ATTENDING','MAYBE','DECLINED')");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IndividualRsvpResponses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.AddColumn<string>(
                name: "response_payload",
                schema: "inviteme",
                table: "planning_rsvps",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps",
                sql: "(status = 'ATTENDING' AND confirmed_party_size >= 0 AND maybe_party_size >= 0) OR (status = 'MAYBE' AND confirmed_party_size = 0 AND maybe_party_size >= 1) OR (status = 'DECLINED' AND confirmed_party_size = 0 AND maybe_party_size = 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.DropColumn(
                name: "response_payload",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_rsvps_party_size",
                schema: "inviteme",
                table: "planning_rsvps",
                sql: "(status = 'ATTENDING' AND confirmed_party_size >= 0 AND maybe_party_size = 0) OR (status = 'MAYBE' AND confirmed_party_size = 0 AND maybe_party_size >= 1) OR (status = 'DECLINED' AND confirmed_party_size = 0 AND maybe_party_size = 0)");
        }
    }
}

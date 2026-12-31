using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveWalkInAdmittedDualPath : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Reset any legacy two-step WALK_IN_ADMITTED rows back to WAITING before tightening ck_arrival_status.
            migrationBuilder.Sql(
                """
                UPDATE inviteme.reception_arrival_records
                SET "Status" = 'WAITING',
                    "TableId" = NULL,
                    "SeatNumbers" = '{}',
                    "DecidedBy" = NULL,
                    "DecidedAt" = NULL
                WHERE "Status" = 'WALK_IN_ADMITTED';
                """);

            migrationBuilder.DropCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.AddCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records",
                sql: "\"Status\" IN ('WAITING','OFFICIAL','NOT_ADMITTED','EXCEPTION_ENTRY')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.AddCheckConstraint(
                name: "ck_arrival_status",
                schema: "inviteme",
                table: "reception_arrival_records",
                sql: "\"Status\" IN ('WAITING','OFFICIAL','NOT_ADMITTED','EXCEPTION_ENTRY','WALK_IN_ADMITTED')");
        }
    }
}

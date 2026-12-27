using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class NumberInvitationMembersWithoutOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // People added through the guest link were saved without a place number: they come after the numbered ones.
            migrationBuilder.Sql("""
                UPDATE inviteme.guests g SET "InvitationOrder" = n.last + n.position
                FROM (
                    SELECT p."Id",
                        row_number() OVER (PARTITION BY p."ReceptionInvitationId" ORDER BY p."FullName", p."Id") AS position,
                        (SELECT COALESCE(MAX(o."InvitationOrder"), 0) FROM inviteme.guests o
                         WHERE o."ReceptionInvitationId" = p."ReceptionInvitationId" AND o."ArchivedAt" IS NULL) AS last
                    FROM inviteme.guests p
                    WHERE p."InvitationOrder" = 0 AND p."ArchivedAt" IS NULL
                ) n
                WHERE g."Id" = n."Id";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Data only: the numbers stay valid for the previous version.
        }
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReceptionRsvpWindow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PublishedAt",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.AddColumn<bool>(
                name: "RsvpLocked",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RsvpOpensAt",
                schema: "inviteme",
                table: "wedding_receptions",
                type: "timestamp with time zone",
                nullable: true);

            // Existing invitations already accepted public RSVP before this setting existed.
            // Preserve that behavior; newly created receptions start with no opening time.
            migrationBuilder.Sql("""
                UPDATE inviteme.wedding_receptions
                SET "RsvpOpensAt" = CASE WHEN "RsvpDeadline" IS NOT NULL AND "RsvpDeadline" <= CURRENT_TIMESTAMP
                    THEN "RsvpDeadline" - INTERVAL '1 second' ELSE CURRENT_TIMESTAMP END;
                """);
            migrationBuilder.AddCheckConstraint(name: "ck_reception_rsvp_window", schema: "inviteme", table: "wedding_receptions",
                sql: "\"RsvpOpensAt\" IS NULL OR \"RsvpDeadline\" IS NULL OR \"RsvpOpensAt\" < \"RsvpDeadline\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(name: "ck_reception_rsvp_window", schema: "inviteme", table: "wedding_receptions");
            migrationBuilder.DropColumn(
                name: "RsvpLocked",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.DropColumn(
                name: "RsvpOpensAt",
                schema: "inviteme",
                table: "wedding_receptions");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PublishedAt",
                schema: "inviteme",
                table: "reception_invitations",
                type: "timestamp with time zone",
                nullable: true);
        }
    }
}

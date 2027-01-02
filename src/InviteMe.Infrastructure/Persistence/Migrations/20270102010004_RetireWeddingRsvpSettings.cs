using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RetireWeddingRsvpSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Migrate scoped settings first, then propagate any legacy unscoped wedding-wide settings
            // onto receptions that do not yet have an explicit reception_rsvp_policies row.
            migrationBuilder.Sql("""
                INSERT INTO inviteme.reception_rsvp_policies
                    ("WeddingId", "ReceptionId", "AutoApproveExtraLimit", "AutoRemindersEnabled",
                     "RsvpCheckInPolicy", "AllowWalkIns", "Version", "CheckInPolicyLocked")
                SELECT wedding_id, reception_id, auto_approve_extra_limit, auto_reminders_enabled,
                       rsvp_check_in_policy, allow_walk_ins, version, false
                FROM inviteme.wedding_rsvp_settings
                WHERE reception_id IS NOT NULL
                ON CONFLICT ("ReceptionId") DO NOTHING;

                INSERT INTO inviteme.reception_rsvp_policies
                    ("WeddingId", "ReceptionId", "AutoApproveExtraLimit", "AutoRemindersEnabled",
                     "RsvpCheckInPolicy", "AllowWalkIns", "Version", "CheckInPolicyLocked")
                SELECT s.wedding_id, r."Id", s.auto_approve_extra_limit, s.auto_reminders_enabled,
                       s.rsvp_check_in_policy, s.allow_walk_ins, s.version, false
                FROM inviteme.wedding_rsvp_settings s
                JOIN inviteme.wedding_receptions r ON r."WeddingId" = s.wedding_id
                WHERE s.reception_id IS NULL
                ON CONFLICT ("ReceptionId") DO NOTHING;
                """);

            migrationBuilder.DropTable(
                name: "wedding_rsvp_settings",
                schema: "inviteme");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "wedding_rsvp_settings",
                schema: "inviteme",
                columns: table => new
                {
                    wedding_id = table.Column<Guid>(type: "uuid", nullable: false),
                    allow_walk_ins = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    auto_approve_extra_limit = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    auto_reminders_enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    reception_id = table.Column<Guid>(type: "uuid", nullable: true),
                    rsvp_check_in_policy = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false, defaultValue: "REQUIRED"),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wedding_rsvp_settings", x => x.wedding_id);
                    table.CheckConstraint("ck_planning_rsvp_settings_auto_approve_extra", "auto_approve_extra_limit BETWEEN 0 AND 20");
                    table.CheckConstraint("ck_planning_rsvp_settings_checkin_policy", "rsvp_check_in_policy IN ('REQUIRED','OPTIONAL')");
                    table.ForeignKey(
                        name: "FK_wedding_rsvp_settings_wedding_receptions_wedding_id_recepti~",
                        columns: x => new { x.wedding_id, x.reception_id },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_planning_rsvp_settings_wedding",
                        column: x => x.wedding_id,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_wedding_rsvp_settings_wedding_id_reception_id",
                schema: "inviteme",
                table: "wedding_rsvp_settings",
                columns: new[] { "wedding_id", "reception_id" });
        }
    }
}

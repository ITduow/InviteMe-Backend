using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReceptionRsvpPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "reception_rsvp_policies",
                schema: "inviteme",
                columns: table => new
                {
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlusOneLimit = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    AutoRemindersEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    RsvpCheckInPolicy = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AllowWalkIns = table.Column<bool>(type: "boolean", nullable: false),
                    CheckInPolicyLocked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reception_rsvp_policies", x => x.ReceptionId);
                    table.CheckConstraint("ck_reception_rsvp_policy", "\"PlusOneLimit\" BETWEEN 0 AND 20 AND \"RsvpCheckInPolicy\" IN ('REQUIRED','OPTIONAL')");
                    table.ForeignKey(
                        name: "FK_reception_rsvp_policies_wedding_receptions_WeddingId_Recept~",
                        columns: x => new { x.WeddingId, x.ReceptionId },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "reception_rsvp_policies",
                schema: "inviteme");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Sprint6_SharedTemplatePinningAndMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DesignMode",
                schema: "inviteme",
                table: "wedding_reception_invitations",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "SHARED");

            migrationBuilder.AddColumn<int>(
                name: "PinnedSharedVersion",
                schema: "inviteme",
                table: "wedding_reception_invitations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SharedPublishedSnapshotJson",
                schema: "inviteme",
                table: "wedding_reception_invitations",
                type: "jsonb",
                nullable: true);

            migrationBuilder.Sql(@"
UPDATE inviteme.wedding_reception_invitations
SET ""DesignMode"" = CASE
    WHEN ""DraftDocumentJson"" IS NOT NULL OR ""PublishedSnapshotJson"" IS NOT NULL THEN 'CUSTOM'
    ELSE 'SHARED'
END;");

            migrationBuilder.AddCheckConstraint(
                name: "ck_reception_invitation_design_mode",
                schema: "inviteme",
                table: "wedding_reception_invitations",
                sql: "\"DesignMode\" IN ('SHARED','CUSTOM')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_reception_invitation_design_mode",
                schema: "inviteme",
                table: "wedding_reception_invitations");

            migrationBuilder.DropColumn(
                name: "DesignMode",
                schema: "inviteme",
                table: "wedding_reception_invitations");

            migrationBuilder.DropColumn(
                name: "PinnedSharedVersion",
                schema: "inviteme",
                table: "wedding_reception_invitations");

            migrationBuilder.DropColumn(
                name: "SharedPublishedSnapshotJson",
                schema: "inviteme",
                table: "wedding_reception_invitations");
        }
    }
}

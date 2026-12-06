using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WeddingGuestsAndMemberIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_planning_import_tasks_ImportId_GuestId_Kind",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropIndex(
                name: "IX_planning_guests_WeddingId_RecipientName",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_side",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "Email",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "Group",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "Honorific",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "Note",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "Phone",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "RecipientName",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "Side",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.AddColumn<Guid>(
                name: "MemberIdentityId",
                schema: "inviteme",
                table: "planning_participants",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "GuestId",
                schema: "inviteme",
                table: "planning_import_tasks",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "planning_import_tasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "planning_guests",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateTable(
                name: "wedding_guests",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    RecipientName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Honorific = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Side = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Group = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Phone = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                    Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wedding_guests", x => x.Id);
                    table.CheckConstraint("ck_wedding_guest_side", "\"Side\" IN ('BRIDE','GROOM','MUTUAL','UNSPECIFIED')");
                    table.ForeignKey(
                        name: "FK_wedding_guests_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_planning_participants_MemberIdentityId",
                schema: "inviteme",
                table: "planning_participants",
                column: "MemberIdentityId",
                filter: "\"MemberIdentityId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_planning_import_tasks_ImportId_GuestId_Kind",
                schema: "inviteme",
                table: "planning_import_tasks",
                columns: new[] { "ImportId", "GuestId", "Kind" },
                unique: true,
                filter: "\"GuestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_planning_import_tasks_ImportId_WeddingGuestId_Kind",
                schema: "inviteme",
                table: "planning_import_tasks",
                columns: new[] { "ImportId", "WeddingGuestId", "Kind" },
                unique: true,
                filter: "\"WeddingGuestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "uq_planning_guests_wedding_guest_reception",
                schema: "inviteme",
                table: "planning_guests",
                columns: new[] { "WeddingGuestId", "reception_id" },
                unique: true,
                filter: "\"ArchivedAt\" IS NULL AND reception_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_wedding_guests_WeddingId_Email",
                schema: "inviteme",
                table: "wedding_guests",
                columns: new[] { "WeddingId", "Email" },
                filter: "\"Email\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_wedding_guests_WeddingId_Phone",
                schema: "inviteme",
                table: "wedding_guests",
                columns: new[] { "WeddingId", "Phone" },
                filter: "\"Phone\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_wedding_guests_WeddingId_RecipientName",
                schema: "inviteme",
                table: "wedding_guests",
                columns: new[] { "WeddingId", "RecipientName" });

            migrationBuilder.AddForeignKey(
                name: "FK_planning_guests_wedding_guests_WeddingGuestId",
                schema: "inviteme",
                table: "planning_guests",
                column: "WeddingGuestId",
                principalSchema: "inviteme",
                principalTable: "wedding_guests",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_import_tasks_wedding_guests_WeddingGuestId",
                schema: "inviteme",
                table: "planning_import_tasks",
                column: "WeddingGuestId",
                principalSchema: "inviteme",
                principalTable: "wedding_guests",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_planning_guests_wedding_guests_WeddingGuestId",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_import_tasks_wedding_guests_WeddingGuestId",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropTable(
                name: "wedding_guests",
                schema: "inviteme");

            migrationBuilder.DropIndex(
                name: "IX_planning_participants_MemberIdentityId",
                schema: "inviteme",
                table: "planning_participants");

            migrationBuilder.DropIndex(
                name: "IX_planning_import_tasks_ImportId_GuestId_Kind",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropIndex(
                name: "IX_planning_import_tasks_ImportId_WeddingGuestId_Kind",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropIndex(
                name: "uq_planning_guests_wedding_guest_reception",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "MemberIdentityId",
                schema: "inviteme",
                table: "planning_participants");

            migrationBuilder.DropColumn(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropColumn(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.AlterColumn<Guid>(
                name: "GuestId",
                schema: "inviteme",
                table: "planning_import_tasks",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Email",
                schema: "inviteme",
                table: "planning_guests",
                type: "character varying(254)",
                maxLength: 254,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Group",
                schema: "inviteme",
                table: "planning_guests",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Honorific",
                schema: "inviteme",
                table: "planning_guests",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Note",
                schema: "inviteme",
                table: "planning_guests",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Phone",
                schema: "inviteme",
                table: "planning_guests",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RecipientName",
                schema: "inviteme",
                table: "planning_guests",
                type: "character varying(150)",
                maxLength: 150,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Side",
                schema: "inviteme",
                table: "planning_guests",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_planning_import_tasks_ImportId_GuestId_Kind",
                schema: "inviteme",
                table: "planning_import_tasks",
                columns: new[] { "ImportId", "GuestId", "Kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_planning_guests_WeddingId_RecipientName",
                schema: "inviteme",
                table: "planning_guests",
                columns: new[] { "WeddingId", "RecipientName" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_side",
                schema: "inviteme",
                table: "planning_guests",
                sql: "\"Side\" IN ('BRIDE','GROOM','MUTUAL','UNSPECIFIED')");
        }
    }
}

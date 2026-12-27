using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DropPartiesConsolidateIntoReceptionInvitation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Drop legacy Party-based scope guard triggers before removing parties table.
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_enforce_reception_invitation_party_scope ON inviteme.reception_invitations;
                DROP TRIGGER IF EXISTS trg_enforce_party_reception_scope ON inviteme.parties;
                DROP FUNCTION IF EXISTS inviteme.enforce_party_reception_scope();
                """);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "created_at",
                schema: "inviteme",
                table: "reception_invitations",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "NOW()");

            migrationBuilder.AddColumn<string>(
                name: "party_name",
                schema: "inviteme",
                table: "reception_invitations",
                type: "character varying(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "updated_at",
                schema: "inviteme",
                table: "reception_invitations",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "NOW()");

            // Backfill party metadata onto reception_invitations before dropping parties (no-op on empty DB).
            migrationBuilder.Sql("""
                UPDATE inviteme.reception_invitations ri
                SET party_name = COALESCE(NULLIF(BTRIM(p."Name"), ''), NULLIF(BTRIM(p."RecipientName"), '')),
                    created_at = p."CreatedAt",
                    updated_at = p."UpdatedAt"
                FROM inviteme.parties p
                WHERE p."Id" = ri."WeddingGuestId";

                -- Attach any legacy unallocated guests to their party's reception_invitation before enforcing NOT NULL + FK.
                UPDATE inviteme.guests g
                SET "ReceptionInvitationId" = ri."Id"
                FROM (
                    SELECT DISTINCT ON ("WeddingGuestId") "WeddingGuestId", "Id"
                    FROM inviteme.reception_invitations
                    ORDER BY "WeddingGuestId", ("ArchivedAt" IS NULL) DESC, "Id"
                ) ri
                WHERE g."ReceptionInvitationId" IS NULL
                  AND ri."WeddingGuestId" = g."PartyId";
                """);

            // Drop every FK referencing inviteme.parties (handles legacy renamed constraint names across migration history)
            // plus the old ReceptionInvitationId FK on guests and obsolete indexes/unique constraints.
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    r RECORD;
                BEGIN
                    FOR r IN
                        SELECT c.conname, n.nspname, t.relname
                        FROM pg_constraint c
                        JOIN pg_class t ON t.oid = c.conrelid
                        JOIN pg_namespace n ON n.oid = t.relnamespace
                        JOIN pg_class ref ON ref.oid = c.confrelid
                        JOIN pg_namespace refn ON refn.oid = ref.relnamespace
                        WHERE c.contype = 'f'
                          AND refn.nspname = 'inviteme'
                          AND ref.relname = 'parties'
                    LOOP
                        EXECUTE format('ALTER TABLE %I.%I DROP CONSTRAINT %I', r.nspname, r.relname, r.conname);
                    END LOOP;
                END $$;

                ALTER TABLE inviteme.guests DROP CONSTRAINT IF EXISTS "FK_guests_reception_invitations_ReceptionInvitationId";
                DROP TABLE IF EXISTS inviteme.parties;

                DROP INDEX IF EXISTS inviteme.uq_planning_guests_wedding_guest_reception;
                DROP INDEX IF EXISTS inviteme.uq_reception_invitations_active_party;
                DROP INDEX IF EXISTS inviteme.uq_invitation_send_jobs_party_channel;

                ALTER TABLE inviteme.guests DROP CONSTRAINT IF EXISTS "AK_guests_WeddingId_PartyId_Id";
                DROP INDEX IF EXISTS inviteme."IX_guests_WeddingId_PartyId";
                DROP INDEX IF EXISTS inviteme."IX_guest_import_tasks_ImportId_WeddingGuestId_Kind";
                """);

            migrationBuilder.DropColumn(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "party_id",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropColumn(
                name: "PartyId",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "guest_import_tasks");

            migrationBuilder.AlterColumn<Guid>(
                name: "ReceptionInvitationId",
                schema: "inviteme",
                table: "guests",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_reception_invitations_WeddingId_Id",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_guests_WeddingId_ReceptionInvitationId_Id",
                schema: "inviteme",
                table: "guests",
                columns: new[] { "WeddingId", "ReceptionInvitationId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_guests_WeddingId_ReceptionInvitationId",
                schema: "inviteme",
                table: "guests",
                columns: new[] { "WeddingId", "ReceptionInvitationId" });

            migrationBuilder.AddForeignKey(
                name: "FK_guests_reception_invitations_WeddingId_ReceptionInvitationId",
                schema: "inviteme",
                table: "guests",
                columns: new[] { "WeddingId", "ReceptionInvitationId" },
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            // Replacement DB-level scope guard trigger for consolidated reception_invitations <-> guests.
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION inviteme.enforce_guest_invitation_scope()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                DECLARE
                    v_inv_wedding_id uuid;
                    v_inv_reception_id uuid;
                    v_old_reception_id uuid;
                BEGIN
                    IF TG_TABLE_NAME = 'guests' THEN
                        SELECT ri."WeddingId", ri.reception_id
                        INTO v_inv_wedding_id, v_inv_reception_id
                        FROM inviteme.reception_invitations ri
                        WHERE ri."Id" = NEW."ReceptionInvitationId";

                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'ReceptionInvitation % does not exist for guest %', NEW."ReceptionInvitationId", NEW."Id"
                                USING ERRCODE = '23503';
                        END IF;

                        IF v_inv_wedding_id <> NEW."WeddingId" THEN
                            RAISE EXCEPTION 'Cross-wedding Guest assignment forbidden: Guest % belongs to wedding %, invitation % belongs to wedding %',
                                NEW."Id", NEW."WeddingId", NEW."ReceptionInvitationId", v_inv_wedding_id
                                USING ERRCODE = '23514', CONSTRAINT = 'ck_guest_invitation_wedding_scope';
                        END IF;

                        IF TG_OP = 'UPDATE' AND OLD."ReceptionInvitationId" IS DISTINCT FROM NEW."ReceptionInvitationId" THEN
                            SELECT ri.reception_id
                            INTO v_old_reception_id
                            FROM inviteme.reception_invitations ri
                            WHERE ri."Id" = OLD."ReceptionInvitationId";

                            IF v_old_reception_id IS DISTINCT FROM v_inv_reception_id THEN
                                RAISE EXCEPTION 'Cross-reception Guest move forbidden: Guest % cannot move from reception % to reception %',
                                    NEW."Id", v_old_reception_id, v_inv_reception_id
                                    USING ERRCODE = '23514', CONSTRAINT = 'ck_guest_reception_scope';
                            END IF;
                        END IF;
                        RETURN NEW;
                    ELSIF TG_TABLE_NAME = 'reception_invitations' THEN
                        IF OLD."WeddingId" <> NEW."WeddingId" AND EXISTS (
                            SELECT 1 FROM inviteme.guests g WHERE g."ReceptionInvitationId" = NEW."Id"
                        ) THEN
                            RAISE EXCEPTION 'Cannot change ReceptionInvitation % WeddingId while guests are attached',
                                NEW."Id"
                                USING ERRCODE = '23514', CONSTRAINT = 'ck_reception_invitation_wedding_scope';
                        END IF;
                        RETURN NEW;
                    END IF;
                    RETURN NEW;
                END $$;

                DROP TRIGGER IF EXISTS trg_enforce_guest_invitation_scope ON inviteme.guests;
                CREATE TRIGGER trg_enforce_guest_invitation_scope
                BEFORE INSERT OR UPDATE OF "WeddingId", "ReceptionInvitationId"
                ON inviteme.guests
                FOR EACH ROW
                EXECUTE FUNCTION inviteme.enforce_guest_invitation_scope();

                DROP TRIGGER IF EXISTS trg_enforce_reception_invitation_guest_scope ON inviteme.reception_invitations;
                CREATE TRIGGER trg_enforce_reception_invitation_guest_scope
                BEFORE UPDATE OF "WeddingId", reception_id
                ON inviteme.reception_invitations
                FOR EACH ROW
                EXECUTE FUNCTION inviteme.enforce_guest_invitation_scope();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_guests_reception_invitations_WeddingId_ReceptionInvitationId",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_reception_invitations_WeddingId_Id",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_guests_WeddingId_ReceptionInvitationId_Id",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropIndex(
                name: "IX_guests_WeddingId_ReceptionInvitationId",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropColumn(
                name: "created_at",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "party_name",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropColumn(
                name: "updated_at",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.AddColumn<Guid>(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "reception_invitations",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "party_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "ReceptionInvitationId",
                schema: "inviteme",
                table: "guests",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "PartyId",
                schema: "inviteme",
                table: "guests",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "WeddingGuestId",
                schema: "inviteme",
                table: "guest_import_tasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_guests_WeddingId_PartyId_Id",
                schema: "inviteme",
                table: "guests",
                columns: new[] { "WeddingId", "PartyId", "Id" });

            migrationBuilder.CreateTable(
                name: "parties",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Group = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Honorific = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    InvitationToken = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    reception_id = table.Column<Guid>(type: "uuid", nullable: true),
                    RecipientName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Side = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_parties", x => x.Id);
                    table.UniqueConstraint("AK_parties_WeddingId_Id", x => new { x.WeddingId, x.Id });
                    table.CheckConstraint("ck_wedding_guest_side", "\"Side\" IN ('BRIDE','GROOM','MUTUAL','UNSPECIFIED')");
                    table.ForeignKey(
                        name: "FK_parties_wedding_receptions_WeddingId_reception_id",
                        columns: x => new { x.WeddingId, x.reception_id },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_parties_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "uq_planning_guests_wedding_guest_reception",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingGuestId", "reception_id" },
                unique: true,
                filter: "\"ArchivedAt\" IS NULL AND reception_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "uq_reception_invitations_active_party",
                schema: "inviteme",
                table: "reception_invitations",
                column: "WeddingGuestId",
                unique: true,
                filter: "\"ArchivedAt\" IS NULL AND reception_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_party_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "party_id", "channel", "recipient" },
                unique: true,
                filter: "party_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_guests_WeddingId_PartyId",
                schema: "inviteme",
                table: "guests",
                columns: new[] { "WeddingId", "PartyId" });

            migrationBuilder.CreateIndex(
                name: "IX_guest_import_tasks_ImportId_WeddingGuestId_Kind",
                schema: "inviteme",
                table: "guest_import_tasks",
                columns: new[] { "ImportId", "WeddingGuestId", "Kind" },
                unique: true,
                filter: "\"WeddingGuestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_parties_InvitationToken",
                schema: "inviteme",
                table: "parties",
                column: "InvitationToken",
                unique: true,
                filter: "\"InvitationToken\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_parties_wedding_reception_group",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "reception_id", "Group" });

            migrationBuilder.CreateIndex(
                name: "ix_parties_wedding_reception_name",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "reception_id", "RecipientName" });

            migrationBuilder.CreateIndex(
                name: "IX_parties_WeddingId_RecipientName",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "RecipientName" });

            migrationBuilder.AddForeignKey(
                name: "FK_guest_import_tasks_parties_WeddingGuestId",
                schema: "inviteme",
                table: "guest_import_tasks",
                column: "WeddingGuestId",
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_guests_parties_WeddingId_PartyId",
                schema: "inviteme",
                table: "guests",
                columns: new[] { "WeddingId", "PartyId" },
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_guests_reception_invitations_ReceptionInvitationId",
                schema: "inviteme",
                table: "guests",
                column: "ReceptionInvitationId",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_send_jobs_parties_party_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                column: "party_id",
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_reception_invitations_parties_WeddingId_WeddingGuestId",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingId", "WeddingGuestId" },
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }
    }
}

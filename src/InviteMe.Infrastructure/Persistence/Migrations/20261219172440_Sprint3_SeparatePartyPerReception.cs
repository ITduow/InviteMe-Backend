using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Sprint3_SeparatePartyPerReception : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "parties",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "legacy_party_invitation_links",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    token = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    wedding_id = table.Column<Guid>(type: "uuid", nullable: false),
                    original_party_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reception_invitation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    local_party_id = table.Column<Guid>(type: "uuid", nullable: false),
                    guest_id_map_json = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_legacy_party_invitation_links", x => x.Id);
                    table.ForeignKey(
                        name: "FK_legacy_party_invitation_links_parties_wedding_id_local_part~",
                        columns: x => new { x.wedding_id, x.local_party_id },
                        principalSchema: "inviteme",
                        principalTable: "parties",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_legacy_party_invitation_links_reception_invitations_recepti~",
                        column: x => x.reception_invitation_id,
                        principalSchema: "inviteme",
                        principalTable: "reception_invitations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_legacy_party_invitation_links_weddings_wedding_id",
                        column: x => x.wedding_id,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "party_migration_reconciliations",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    wedding_id = table.Column<Guid>(type: "uuid", nullable: false),
                    original_party_id = table.Column<Guid>(type: "uuid", nullable: false),
                    local_party_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reception_id = table.Column<Guid>(type: "uuid", nullable: true),
                    reception_invitation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    details_json = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_party_migration_reconciliations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_party_migration_reconciliations_weddings_wedding_id",
                        column: x => x.wedding_id,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Staged deterministic data backfill & multi-reception Party split before locking unique active-party index & scope triggers.
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    v_fk record;
                    p_rec record;
                    inv_rec record;
                    v_inv_count int;
                    v_distinct_recs int;
                    v_null_rec_invs int;
                    v_single_rec_id uuid;
                    v_shared_token text;
                    v_idx int;
                    v_used_guests uuid[];
                    v_claimed_guests uuid[];
                    v_unalloc_ids uuid[];
                    v_local_party_id uuid;
                    v_local_leader_id uuid;
                    v_gid uuid;
                    v_local_gid uuid;
                    v_guest_map jsonb;
                    v_unalloc_party_id uuid;
                BEGIN
                    FOR v_fk IN
                        SELECT c.conname
                        FROM pg_constraint c
                        WHERE c.conrelid = 'inviteme.invitation_slots'::regclass
                          AND c.contype = 'f'
                          AND c.confrelid IN ('inviteme.reception_invitations'::regclass, 'inviteme.guests'::regclass)
                        ORDER BY c.conname
                    LOOP
                        EXECUTE format('ALTER TABLE inviteme.invitation_slots ALTER CONSTRAINT %I DEFERRABLE INITIALLY IMMEDIATE', v_fk.conname);
                    END LOOP;

                    SET CONSTRAINTS ALL DEFERRED;

                    FOR p_rec IN
                        SELECT *
                        FROM inviteme.parties p
                        WHERE p.reception_id IS NULL
                          AND NOT EXISTS (
                              SELECT 1 FROM inviteme.party_migration_reconciliations pmr
                              WHERE pmr.local_party_id = p."Id" AND pmr.kind IN ('UNALLOCATED_MEMBER_ISOLATED', 'LEGACY_NULL_SCOPE')
                          )
                        ORDER BY p."CreatedAt", p."Id"
                    LOOP
                        SELECT count(*)::int,
                               count(DISTINCT ri.reception_id) FILTER (WHERE ri.reception_id IS NOT NULL)::int,
                               count(*) FILTER (WHERE ri.reception_id IS NULL)::int
                        INTO v_inv_count, v_distinct_recs, v_null_rec_invs
                        FROM inviteme.reception_invitations ri
                        WHERE ri."WeddingId" = p_rec."WeddingId" AND ri."WeddingGuestId" = p_rec."Id";

                        IF v_inv_count = 0 OR (v_distinct_recs = 0 AND v_null_rec_invs > 0) THEN
                            INSERT INTO inviteme.party_migration_reconciliations
                                ("Id", wedding_id, original_party_id, local_party_id, reception_id, reception_invitation_id, kind, details_json, created_at)
                            VALUES
                                (gen_random_uuid(), p_rec."WeddingId", p_rec."Id", p_rec."Id", NULL, NULL, 'LEGACY_NULL_SCOPE',
                                 jsonb_build_object('invitationCount', v_inv_count, 'nullScopeInvitations', v_null_rec_invs), now());
                        ELSIF v_distinct_recs = 1 AND v_null_rec_invs = 0 THEN
                            SELECT DISTINCT ri.reception_id
                            INTO v_single_rec_id
                            FROM inviteme.reception_invitations ri
                            WHERE ri."WeddingId" = p_rec."WeddingId" AND ri."WeddingGuestId" = p_rec."Id"
                            LIMIT 1;

                            UPDATE inviteme.parties
                            SET reception_id = v_single_rec_id
                            WHERE "Id" = p_rec."Id";

                            UPDATE inviteme.reception_invitations ri
                            SET "InvitationToken" = encode(sha256(('s3-single-inv:' || ri."Id"::text || ':' || gen_random_uuid()::text)::bytea), 'hex')
                            WHERE ri."WeddingId" = p_rec."WeddingId"
                              AND ri."WeddingGuestId" = p_rec."Id"
                              AND ri."ArchivedAt" IS NULL
                              AND ri."InvitationToken" IS NULL;

                            INSERT INTO inviteme.party_migration_reconciliations
                                ("Id", wedding_id, original_party_id, local_party_id, reception_id, reception_invitation_id, kind, details_json, created_at)
                            VALUES
                                (gen_random_uuid(), p_rec."WeddingId", p_rec."Id", p_rec."Id", v_single_rec_id, NULL, 'SINGLE_ASSIGNED',
                                 jsonb_build_object('invitationCount', v_inv_count), now());
                        ELSE
                            v_shared_token := p_rec."InvitationToken";
                            IF v_shared_token IS NOT NULL THEN
                                UPDATE inviteme.parties SET "InvitationToken" = NULL WHERE "Id" = p_rec."Id";
                            END IF;

                            v_idx := 0;
                            v_claimed_guests := ARRAY[]::uuid[];

                            FOR inv_rec IN
                                SELECT ri.*
                                FROM inviteme.reception_invitations ri
                                LEFT JOIN inviteme.wedding_receptions wr ON wr."Id" = ri.reception_id
                                WHERE ri."WeddingId" = p_rec."WeddingId" AND ri."WeddingGuestId" = p_rec."Id"
                                ORDER BY (ri."ArchivedAt" IS NOT NULL),
                                         (ri.reception_id IS NULL),
                                         wr."StartsAt" NULLS LAST,
                                         wr."CreatedAt" NULLS LAST,
                                         ri."Id"
                            LOOP
                                v_idx := v_idx + 1;

                                IF inv_rec."ArchivedAt" IS NULL AND inv_rec."InvitationToken" IS NULL THEN
                                    UPDATE inviteme.reception_invitations
                                    SET "InvitationToken" = encode(sha256(('s3-split-inv:' || inv_rec."Id"::text || ':' || gen_random_uuid()::text)::bytea), 'hex')
                                    WHERE "Id" = inv_rec."Id";
                                END IF;

                                SELECT COALESCE(array_agg(g."Id" ORDER BY CASE WHEN g."Id" = p_rec."LeaderGuestId" THEN 0 ELSE 1 END, g."Id"), ARRAY[]::uuid[])
                                INTO v_used_guests
                                FROM inviteme.guests g
                                WHERE g."WeddingId" = p_rec."WeddingId"
                                  AND (g."PartyId" = p_rec."Id" OR g."Id" = ANY(v_claimed_guests))
                                  AND (
                                      g."Id" = p_rec."LeaderGuestId"
                                      OR EXISTS (
                                          SELECT 1 FROM inviteme.invitation_slots s
                                          WHERE s."InvitationId" = inv_rec."Id" AND s."PersonGuestId" = g."Id"
                                      )
                                      OR EXISTS (
                                          SELECT 1 FROM inviteme.rsvp_responses rr
                                          WHERE rr.guest_id = inv_rec."Id"
                                            AND rr.response_payload IS NOT NULL
                                            AND position(g."Id"::text IN rr.response_payload::text) > 0
                                      )
                                      OR EXISTS (
                                          SELECT 1 FROM inviteme.rsvp_change_requests rcr
                                          WHERE rcr.guest_id = inv_rec."Id"
                                            AND position(g."Id"::text IN rcr.payload::text) > 0
                                      )
                                  );

                                IF v_idx = 1 THEN
                                    v_local_party_id := p_rec."Id";
                                    UPDATE inviteme.parties
                                    SET reception_id = inv_rec.reception_id
                                    WHERE "Id" = p_rec."Id";

                                    v_guest_map := '{}'::jsonb;
                                    FOREACH v_gid IN ARRAY v_used_guests
                                    LOOP
                                        v_guest_map := v_guest_map || jsonb_build_object(v_gid::text, v_gid::text);
                                        IF NOT (v_gid = ANY(v_claimed_guests)) THEN
                                            v_claimed_guests := array_append(v_claimed_guests, v_gid);
                                        END IF;
                                    END LOOP;

                                    IF v_shared_token IS NOT NULL THEN
                                        INSERT INTO inviteme.legacy_party_invitation_links
                                            ("Id", token, wedding_id, original_party_id, reception_invitation_id, local_party_id, guest_id_map_json, created_at)
                                        VALUES
                                            (gen_random_uuid(), v_shared_token, p_rec."WeddingId", p_rec."Id", inv_rec."Id", v_local_party_id, v_guest_map, now());
                                    END IF;

                                    INSERT INTO inviteme.party_migration_reconciliations
                                        ("Id", wedding_id, original_party_id, local_party_id, reception_id, reception_invitation_id, kind, details_json, created_at)
                                    VALUES
                                        (gen_random_uuid(), p_rec."WeddingId", p_rec."Id", v_local_party_id, inv_rec.reception_id, inv_rec."Id", 'SPLIT_PRIMARY',
                                         jsonb_build_object('memberCount', COALESCE(array_length(v_used_guests, 1), 0)), now());
                                ELSE
                                    v_local_party_id := gen_random_uuid();
                                    INSERT INTO inviteme.parties
                                        ("Id", "WeddingId", reception_id, "LeaderGuestId", "RecipientName", "Honorific", "Side", "Group", "Phone", "Email", "Note", "InvitationToken", "Version", "ArchivedAt", "CreatedAt", "UpdatedAt")
                                    VALUES
                                        (v_local_party_id, p_rec."WeddingId", inv_rec.reception_id, NULL, p_rec."RecipientName", p_rec."Honorific", p_rec."Side", p_rec."Group", p_rec."Phone", p_rec."Email", p_rec."Note", NULL, p_rec."Version", p_rec."ArchivedAt", p_rec."CreatedAt", p_rec."UpdatedAt");

                                    v_guest_map := '{}'::jsonb;
                                    v_local_leader_id := NULL;

                                    FOREACH v_gid IN ARRAY v_used_guests
                                    LOOP
                                        IF NOT (v_gid = ANY(v_claimed_guests)) THEN
                                            UPDATE inviteme.guests
                                            SET "PartyId" = v_local_party_id
                                            WHERE "Id" = v_gid;
                                            v_local_gid := v_gid;
                                            v_claimed_guests := array_append(v_claimed_guests, v_gid);
                                        ELSE
                                            v_local_gid := gen_random_uuid();
                                            INSERT INTO inviteme.guests
                                                ("Id", "WeddingId", "PartyId", "FullName", "Phone", "Email", "Version", "ArchivedAt")
                                            SELECT v_local_gid, "WeddingId", v_local_party_id, "FullName", "Phone", "Email", "Version", "ArchivedAt"
                                            FROM inviteme.guests
                                            WHERE "Id" = v_gid;

                                            UPDATE inviteme.rsvp_responses
                                            SET response_payload = replace(response_payload::text, v_gid::text, v_local_gid::text)::jsonb
                                            WHERE guest_id = inv_rec."Id"
                                              AND response_payload IS NOT NULL
                                              AND position(v_gid::text IN response_payload::text) > 0;

                                            UPDATE inviteme.rsvp_change_requests
                                            SET payload = replace(payload::text, v_gid::text, v_local_gid::text)::jsonb
                                            WHERE guest_id = inv_rec."Id"
                                              AND position(v_gid::text IN payload::text) > 0;
                                        END IF;

                                        v_guest_map := v_guest_map || jsonb_build_object(v_gid::text, v_local_gid::text);
                                        IF v_gid = p_rec."LeaderGuestId" THEN
                                            v_local_leader_id := v_local_gid;
                                        END IF;
                                    END LOOP;

                                    UPDATE inviteme.parties
                                    SET "LeaderGuestId" = v_local_leader_id
                                    WHERE "Id" = v_local_party_id;

                                    UPDATE inviteme.reception_invitations
                                    SET "WeddingGuestId" = v_local_party_id
                                    WHERE "Id" = inv_rec."Id";

                                    UPDATE inviteme.invitation_slots s
                                    SET "PartyId" = v_local_party_id,
                                        "PersonGuestId" = CASE
                                            WHEN s."PersonGuestId" IS NOT NULL AND (v_guest_map ? (s."PersonGuestId"::text))
                                                THEN (v_guest_map ->> (s."PersonGuestId"::text))::uuid
                                            ELSE s."PersonGuestId"
                                        END
                                    WHERE s."InvitationId" = inv_rec."Id";

                                    UPDATE inviteme.invitation_send_jobs
                                    SET party_id = v_local_party_id
                                    WHERE wedding_id = p_rec."WeddingId"
                                      AND (reception_invitation_id = inv_rec."Id"
                                           OR (party_id = p_rec."Id" AND reception_id IS NOT DISTINCT FROM inv_rec.reception_id));

                                    UPDATE inviteme.guest_import_tasks
                                    SET "WeddingGuestId" = v_local_party_id
                                    WHERE "WeddingId" = p_rec."WeddingId"
                                      AND ("GuestId" = inv_rec."Id"
                                           OR ("WeddingGuestId" = p_rec."Id" AND reception_id IS NOT DISTINCT FROM inv_rec.reception_id));

                                    IF v_shared_token IS NOT NULL THEN
                                        INSERT INTO inviteme.legacy_party_invitation_links
                                            ("Id", token, wedding_id, original_party_id, reception_invitation_id, local_party_id, guest_id_map_json, created_at)
                                        VALUES
                                            (gen_random_uuid(), v_shared_token, p_rec."WeddingId", p_rec."Id", inv_rec."Id", v_local_party_id, v_guest_map, now());
                                    END IF;

                                    INSERT INTO inviteme.party_migration_reconciliations
                                        ("Id", wedding_id, original_party_id, local_party_id, reception_id, reception_invitation_id, kind, details_json, created_at)
                                    VALUES
                                        (gen_random_uuid(), p_rec."WeddingId", p_rec."Id", v_local_party_id, inv_rec.reception_id, inv_rec."Id", 'SPLIT_CLONED',
                                         jsonb_build_object('memberCount', COALESCE(array_length(v_used_guests, 1), 0)), now());
                                END IF;
                            END LOOP;

                            SELECT array_agg(g."Id" ORDER BY g."Id")
                            INTO v_unalloc_ids
                            FROM inviteme.guests g
                            WHERE g."WeddingId" = p_rec."WeddingId"
                              AND g."PartyId" = p_rec."Id"
                              AND NOT (g."Id" = ANY(v_claimed_guests));

                            IF v_unalloc_ids IS NOT NULL AND array_length(v_unalloc_ids, 1) > 0 THEN
                                v_unalloc_party_id := gen_random_uuid();
                                INSERT INTO inviteme.parties
                                    ("Id", "WeddingId", reception_id, "LeaderGuestId", "RecipientName", "Honorific", "Side", "Group", "Phone", "Email", "Note", "InvitationToken", "Version", "ArchivedAt", "CreatedAt", "UpdatedAt")
                                VALUES
                                    (v_unalloc_party_id, p_rec."WeddingId", NULL, v_unalloc_ids[1], p_rec."RecipientName", p_rec."Honorific", p_rec."Side", p_rec."Group", p_rec."Phone", p_rec."Email", '[LEGACY_UNALLOCATED_MEMBERS]', NULL, 1, p_rec."ArchivedAt", p_rec."CreatedAt", now());

                                UPDATE inviteme.guests
                                SET "PartyId" = v_unalloc_party_id
                                WHERE "Id" = ANY(v_unalloc_ids);

                                INSERT INTO inviteme.party_migration_reconciliations
                                    ("Id", wedding_id, original_party_id, local_party_id, reception_id, reception_invitation_id, kind, details_json, created_at)
                                VALUES
                                    (gen_random_uuid(), p_rec."WeddingId", p_rec."Id", v_unalloc_party_id, NULL, NULL, 'UNALLOCATED_MEMBER_ISOLATED',
                                     jsonb_build_object('isolatedGuestIds', to_jsonb(v_unalloc_ids)), now());
                            END IF;
                        END IF;
                    END LOOP;

                    SET CONSTRAINTS ALL IMMEDIATE;
                END $$;
                """);

            migrationBuilder.CreateIndex(
                name: "uq_reception_invitations_active_party",
                schema: "inviteme",
                table: "reception_invitations",
                column: "WeddingGuestId",
                unique: true,
                filter: "\"ArchivedAt\" IS NULL AND reception_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_parties_wedding_reception_email",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "reception_id", "Email" },
                filter: "\"Email\" IS NOT NULL");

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
                name: "ix_parties_wedding_reception_phone",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "reception_id", "Phone" },
                filter: "\"Phone\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_legacy_party_links_token",
                schema: "inviteme",
                table: "legacy_party_invitation_links",
                column: "token");

            migrationBuilder.CreateIndex(
                name: "ix_legacy_party_links_wedding_party",
                schema: "inviteme",
                table: "legacy_party_invitation_links",
                columns: new[] { "wedding_id", "local_party_id" });

            migrationBuilder.CreateIndex(
                name: "uq_legacy_party_links_token_invitation",
                schema: "inviteme",
                table: "legacy_party_invitation_links",
                columns: new[] { "token", "reception_invitation_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_party_migration_reconciliations_wedding_kind",
                schema: "inviteme",
                table: "party_migration_reconciliations",
                columns: new[] { "wedding_id", "kind" });

            migrationBuilder.AddForeignKey(
                name: "FK_parties_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            // Database-level cross-reception scope guard triggers on reception_invitations and parties.
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION inviteme.enforce_party_reception_scope()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                DECLARE
                    v_party_wedding_id uuid;
                    v_party_reception_id uuid;
                BEGIN
                    IF TG_TABLE_NAME = 'reception_invitations' THEN
                        SELECT p."WeddingId", p.reception_id
                        INTO v_party_wedding_id, v_party_reception_id
                        FROM inviteme.parties p
                        WHERE p."Id" = NEW."WeddingGuestId";

                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'Party % does not exist for reception_invitation %', NEW."WeddingGuestId", NEW."Id"
                                USING ERRCODE = '23503';
                        END IF;

                        IF v_party_wedding_id <> NEW."WeddingId" OR v_party_reception_id IS DISTINCT FROM NEW.reception_id THEN
                            RAISE EXCEPTION 'Cross-reception Party assignment forbidden: Party % belongs to reception %, invitation % belongs to reception %',
                                NEW."WeddingGuestId", v_party_reception_id, NEW."Id", NEW.reception_id
                                USING ERRCODE = '23514', CONSTRAINT = 'ck_reception_invitation_party_scope';
                        END IF;
                        RETURN NEW;
                    ELSIF TG_TABLE_NAME = 'parties' THEN
                        IF EXISTS (
                            SELECT 1
                            FROM inviteme.reception_invitations ri
                            WHERE ri."WeddingGuestId" = NEW."Id"
                              AND (ri."WeddingId" <> NEW."WeddingId" OR ri.reception_id IS DISTINCT FROM NEW.reception_id)
                        ) THEN
                            RAISE EXCEPTION 'Cannot change Party % scope to reception % while linked reception_invitations belong to another reception',
                                NEW."Id", NEW.reception_id
                                USING ERRCODE = '23514', CONSTRAINT = 'ck_party_reception_scope';
                        END IF;
                        RETURN NEW;
                    END IF;
                    RETURN NEW;
                END $$;

                DROP TRIGGER IF EXISTS trg_enforce_reception_invitation_party_scope ON inviteme.reception_invitations;
                CREATE TRIGGER trg_enforce_reception_invitation_party_scope
                BEFORE INSERT OR UPDATE OF "WeddingId", "WeddingGuestId", reception_id
                ON inviteme.reception_invitations
                FOR EACH ROW
                EXECUTE FUNCTION inviteme.enforce_party_reception_scope();

                DROP TRIGGER IF EXISTS trg_enforce_party_reception_scope ON inviteme.parties;
                CREATE TRIGGER trg_enforce_party_reception_scope
                BEFORE UPDATE OF "WeddingId", reception_id
                ON inviteme.parties
                FOR EACH ROW
                EXECUTE FUNCTION inviteme.enforce_party_reception_scope();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM inviteme.parties WHERE reception_id IS NOT NULL)
                       OR EXISTS (SELECT 1 FROM inviteme.legacy_party_invitation_links) THEN
                        RAISE EXCEPTION 'Sprint3_SeparatePartyPerReception cannot be rolled back automatically without data loss once A+ reception-scoped Party records exist. Restore the pre-migration PostgreSQL backup or apply a forward-fix migration.';
                    END IF;
                END $$;

                DROP TRIGGER IF EXISTS trg_enforce_reception_invitation_party_scope ON inviteme.reception_invitations;
                DROP TRIGGER IF EXISTS trg_enforce_party_reception_scope ON inviteme.parties;
                DROP FUNCTION IF EXISTS inviteme.enforce_party_reception_scope();
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_parties_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropTable(
                name: "legacy_party_invitation_links",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "party_migration_reconciliations",
                schema: "inviteme");

            migrationBuilder.DropIndex(
                name: "uq_reception_invitations_active_party",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropIndex(
                name: "ix_parties_wedding_reception_email",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropIndex(
                name: "ix_parties_wedding_reception_group",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropIndex(
                name: "ix_parties_wedding_reception_name",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropIndex(
                name: "ix_parties_wedding_reception_phone",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "parties");
        }
    }
}

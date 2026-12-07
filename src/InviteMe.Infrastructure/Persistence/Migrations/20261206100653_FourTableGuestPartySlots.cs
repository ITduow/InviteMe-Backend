using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FourTableGuestPartySlots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_invitation_send_jobs_planning_guests_planning_guest_id",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_check_ins_guest",
                schema: "inviteme",
                table: "planning_check_ins");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_check_ins_participant",
                schema: "inviteme",
                table: "planning_check_ins");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_check_ins_place",
                schema: "inviteme",
                table: "planning_check_ins");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_dietary_notes_participant",
                schema: "inviteme",
                table: "planning_dietary_notes");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_gift_proofs_guest",
                schema: "inviteme",
                table: "planning_gift_proofs");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_gifts_guest",
                schema: "inviteme",
                table: "planning_gifts");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_gifts_participant",
                schema: "inviteme",
                table: "planning_gifts");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_import_tasks_planning_guests_GuestId",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_import_tasks_wedding_guests_WeddingGuestId",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_rsvp_history_guest",
                schema: "inviteme",
                table: "planning_rsvp_history");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_rsvp_locks_guest",
                schema: "inviteme",
                table: "planning_rsvp_locks");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_rsvp_reminders_guest",
                schema: "inviteme",
                table: "planning_rsvp_reminders");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_rsvp_requests_guest",
                schema: "inviteme",
                table: "planning_rsvp_requests");

            migrationBuilder.DropForeignKey(
                name: "fk_planning_rsvps_guest",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_seat_assignments_planning_places_PlaceId",
                schema: "inviteme",
                table: "planning_seat_assignments");

            migrationBuilder.DropForeignKey(
                name: "FK_reception_arrival_records_planning_guests_LinkedGuestId",
                schema: "inviteme",
                table: "reception_arrival_records");

            migrationBuilder.DropForeignKey(
                name: "fk_thank_you_messages_guest",
                schema: "inviteme",
                table: "thank_you_messages");

            migrationBuilder.DropForeignKey(
                name: "fk_thank_you_send_jobs_guest",
                schema: "inviteme",
                table: "thank_you_send_jobs");

            migrationBuilder.RenameTable(name: "planning_places", schema: "inviteme", newName: "_legacy_planning_places");

            migrationBuilder.RenameTable(name: "planning_participants", schema: "inviteme", newName: "_legacy_planning_participants");

            migrationBuilder.RenameTable(name: "planning_guests", schema: "inviteme", newName: "_legacy_planning_guests");

            migrationBuilder.RenameTable(name: "wedding_guests", schema: "inviteme", newName: "_legacy_wedding_guests");

            migrationBuilder.Sql("ALTER INDEX inviteme.uq_planning_guests_wedding_guest_reception RENAME TO uq_legacy_party_reception;");

            migrationBuilder.CreateTable(
                name: "parties",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    LeaderGuestId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecipientName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Honorific = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Side = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Group = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Phone = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                    Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    InvitationToken = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_parties", x => x.Id);
                    table.CheckConstraint("ck_wedding_guest_side", "\"Side\" IN ('BRIDE','GROOM','MUTUAL','UNSPECIFIED')");
                    table.ForeignKey(
                        name: "FK_parties_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "guests",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartyId = table.Column<Guid>(type: "uuid", nullable: false),
                    FullName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Phone = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    Email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_guests", x => x.Id);
                    table.UniqueConstraint("AK_guests_WeddingId_PartyId_Id", x => new { x.WeddingId, x.PartyId, x.Id });
                    table.CheckConstraint("ck_person_name", "length(trim(\"FullName\")) > 0");
                    table.ForeignKey(
                        name: "FK_guests_parties_PartyId",
                        column: x => x.PartyId,
                        principalSchema: "inviteme",
                        principalTable: "parties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_guests_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "reception_invitations",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingGuestId = table.Column<Guid>(type: "uuid", nullable: false),
                    InvitationToken = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    GiftTransferCode = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: true),
                    thank_you_identity_id = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reception_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reception_invitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_reception_invitations_parties_WeddingGuestId",
                        column: x => x.WeddingGuestId,
                        principalSchema: "inviteme",
                        principalTable: "parties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reception_invitations_wedding_receptions_WeddingId_receptio~",
                        columns: x => new { x.WeddingId, x.reception_id },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reception_invitations_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "invitation_slots",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    PartyId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: true),
                    InvitationId = table.Column<Guid>(type: "uuid", nullable: false),
                    PersonGuestId = table.Column<Guid>(type: "uuid", nullable: true),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    ParticipantId = table.Column<Guid>(type: "uuid", nullable: true),
                    LegacyParticipantId = table.Column<Guid>(type: "uuid", nullable: true),
                    DisplayLabel = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Role = table.Column<string>(type: "text", nullable: false),
                    AttendanceStatus = table.Column<string>(type: "text", nullable: false),
                    ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_invitation_slots", x => x.Id);
                    table.CheckConstraint("ck_slot_attendance", "\"AttendanceStatus\" IN ('PENDING','ATTENDING','DECLINED','MAYBE')");
                    table.CheckConstraint("ck_slot_position", "\"Position\" > 0");
                    table.CheckConstraint("ck_slot_registration", "\"ParticipantId\" IS NULL OR \"ParticipantId\" = \"Id\"");
                    table.ForeignKey(
                        name: "FK_invitation_slots_guests_WeddingId_PartyId_PersonGuestId",
                        columns: x => new { x.WeddingId, x.PartyId, x.PersonGuestId },
                        principalSchema: "inviteme",
                        principalTable: "guests",
                        principalColumns: new[] { "WeddingId", "PartyId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_invitation_slots_reception_invitations_InvitationId",
                        column: x => x.InvitationId,
                        principalSchema: "inviteme",
                        principalTable: "reception_invitations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.Sql("""
                -- Preserve stable invitation/place IDs; identity reuse is based only on explicit markers.
                INSERT INTO inviteme.parties
                ("Id","WeddingId","RecipientName","Honorific","Side","Group","Phone","Email","Note","InvitationToken","Version","ArchivedAt","CreatedAt","UpdatedAt")
                SELECT "Id","WeddingId","RecipientName","Honorific","Side","Group","Phone","Email","Note","InvitationToken","Version","ArchivedAt","CreatedAt","UpdatedAt"
                FROM inviteme._legacy_wedding_guests;
                
                CREATE TEMP TABLE guest_identity_map (
                    party_id uuid NOT NULL, identity_key text NOT NULL, guest_id uuid NOT NULL DEFAULT gen_random_uuid(),
                    PRIMARY KEY(party_id,identity_key)
                ) ON COMMIT DROP;
                INSERT INTO guest_identity_map(party_id,identity_key)
                SELECT "Id",'leader' FROM inviteme.parties;
                INSERT INTO guest_identity_map(party_id,identity_key)
                SELECT DISTINCT g."WeddingGuestId", COALESCE('marker:'||p."MemberIdentityId"::text,'participant:'||p."Id"::text)
                FROM inviteme._legacy_planning_participants p
                JOIN inviteme._legacy_planning_guests g ON g."Id"=p."GuestId"
                WHERE p."Role"<>'PRIMARY' AND trim(p."FullName")<>''
                AND p."FullName" !~ '^(Khách đi kèm [0-9]+ của |Người đi (cùng|kèm) [0-9]+$)'
                ON CONFLICT DO NOTHING;
                
                INSERT INTO inviteme.guests("Id","WeddingId","PartyId","FullName","Phone","Email","Version","ArchivedAt")
                SELECT m.guest_id,p."WeddingId",p."Id",p."RecipientName",p."Phone",p."Email",p."Version",p."ArchivedAt"
                FROM inviteme.parties p JOIN guest_identity_map m ON m.party_id=p."Id" AND m.identity_key='leader';
                INSERT INTO inviteme.guests("Id","WeddingId","PartyId","FullName","Version","ArchivedAt")
                SELECT DISTINCT ON(m.guest_id) m.guest_id,g."WeddingId",g."WeddingGuestId",p."FullName",1,NULL
                FROM inviteme._legacy_planning_participants p
                JOIN inviteme._legacy_planning_guests g ON g."Id"=p."GuestId"
                JOIN guest_identity_map m ON m.party_id=g."WeddingGuestId"
                AND m.identity_key=COALESCE('marker:'||p."MemberIdentityId"::text,'participant:'||p."Id"::text)
                WHERE p."Role"<>'PRIMARY'
                ORDER BY m.guest_id,p."Id";
                UPDATE inviteme.parties p SET "LeaderGuestId"=m.guest_id
                FROM guest_identity_map m WHERE m.party_id=p."Id" AND m.identity_key='leader';
                
                INSERT INTO inviteme.reception_invitations
                ("Id","WeddingId","WeddingGuestId","InvitationToken","GiftTransferCode",thank_you_identity_id,"Version","ArchivedAt",reception_id)
                SELECT "Id","WeddingId","WeddingGuestId","InvitationToken","GiftTransferCode",thank_you_identity_id,"Version","ArchivedAt",reception_id
                FROM inviteme._legacy_planning_guests;
                
                INSERT INTO inviteme.invitation_slots
                ("Id","WeddingId","PartyId","ReceptionId","InvitationId","PersonGuestId","Position","ParticipantId","LegacyParticipantId","DisplayLabel","Role","AttendanceStatus","ArchivedAt")
                SELECT place."Id",g."WeddingId",g."WeddingGuestId",g.reception_id,g."Id",m.guest_id,place."Position",
                CASE WHEN p."Id" IS NULL THEN NULL ELSE place."Id" END,p."Id",COALESCE(p."FullName",''),COALESCE(p."Role",'UNASSIGNED'),
                COALESCE((SELECT a->>'decision' FROM jsonb_array_elements(COALESCE(r.response_payload->'attendees','[]'::jsonb)) a
                    WHERE a->>'participantId'=p."Id"::text LIMIT 1),
                    CASE WHEN p."AttendanceStatus"='PENDING' AND r.status='MAYBE' THEN 'MAYBE' ELSE p."AttendanceStatus" END,'PENDING'),NULL
                FROM inviteme._legacy_planning_places place
                JOIN inviteme._legacy_planning_guests g ON g."Id"=place."GuestId"
                LEFT JOIN inviteme._legacy_planning_participants p ON p."Id"=place."ParticipantId"
                LEFT JOIN inviteme.planning_rsvps r ON r.guest_id=g."Id"
                LEFT JOIN guest_identity_map m ON m.party_id=g."WeddingGuestId" AND m.identity_key=
                CASE WHEN p."Role"='PRIMARY' THEN 'leader' ELSE COALESCE('marker:'||p."MemberIdentityId"::text,'participant:'||p."Id"::text) END;
                
                -- Participants that never held a place remain recoverable; declined/pending historical entries do not grant extra seats.
                INSERT INTO inviteme.invitation_slots
                ("Id","WeddingId","PartyId","ReceptionId","InvitationId","PersonGuestId","Position","ParticipantId","LegacyParticipantId","DisplayLabel","Role","AttendanceStatus","ArchivedAt")
                SELECT p."Id",g."WeddingId",g."WeddingGuestId",g.reception_id,g."Id",m.guest_id,
                COALESCE((SELECT max(s."Position") FROM inviteme.invitation_slots s WHERE s."InvitationId"=g."Id"),0)
                    +row_number() OVER(PARTITION BY g."Id" ORDER BY p."Id")::integer,
                p."Id",p."Id",p."FullName",p."Role",p."AttendanceStatus",CASE WHEN p."AttendanceStatus"='ATTENDING' THEN NULL ELSE CURRENT_TIMESTAMP END
                FROM inviteme._legacy_planning_participants p
                JOIN inviteme._legacy_planning_guests g ON g."Id"=p."GuestId"
                LEFT JOIN guest_identity_map m ON m.party_id=g."WeddingGuestId" AND m.identity_key=
                CASE WHEN p."Role"='PRIMARY' THEN 'leader' ELSE COALESCE('marker:'||p."MemberIdentityId"::text,'participant:'||p."Id"::text) END
                WHERE NOT EXISTS(SELECT 1 FROM inviteme._legacy_planning_places x WHERE x."ParticipantId"=p."Id");
                
                -- Materialize the old allocation floor; never lose anonymous, confirmed or checked-in reservations.
                INSERT INTO inviteme.invitation_slots
                ("Id","WeddingId","PartyId","ReceptionId","InvitationId","Position","DisplayLabel","Role","AttendanceStatus")
                SELECT gen_random_uuid(),g."WeddingId",g."WeddingGuestId",g.reception_id,g."Id",positions.last_position+n,'','UNASSIGNED','PENDING'
                FROM inviteme._legacy_planning_guests g
                CROSS JOIN LATERAL(SELECT COALESCE(max(s."Position"),0) AS last_position,count(*) FILTER(WHERE s."ArchivedAt" IS NULL)::integer AS allocated
                    FROM inviteme.invitation_slots s WHERE s."InvitationId"=g."Id") positions
                CROSS JOIN LATERAL generate_series(1,GREATEST(0,g."ExpectedPeople"-positions.allocated)) n;
                
                UPDATE inviteme.invitation_slots s SET "ArchivedAt"=g."ArchivedAt"
                FROM inviteme._legacy_planning_guests g WHERE g."Id"=s."InvitationId" AND g."ArchivedAt" IS NOT NULL;

                UPDATE inviteme.planning_check_ins c SET "ParticipantId"=s."Id"
                FROM inviteme.invitation_slots s WHERE c."ParticipantId"=s."LegacyParticipantId";
                UPDATE inviteme.planning_gifts c SET participant_id=s."Id"
                FROM inviteme.invitation_slots s WHERE c.participant_id=s."LegacyParticipantId";
                UPDATE inviteme.planning_dietary_notes c SET participant_id=s."Id"
                FROM inviteme.invitation_slots s WHERE c.participant_id=s."LegacyParticipantId";
                
                -- Historical snapshots are append-only and retain old participant IDs, resolved by LegacyParticipantId.
                DO $$ DECLARE f record; BEGIN
                FOR f IN SELECT p.oid FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                WHERE n.nspname='inviteme' AND p.prokind='f'
                AND (p.prosrc LIKE '%inviteme.planning_guests%' OR p.prosrc LIKE '%inviteme.planning_places%' OR p.prosrc LIKE '%inviteme.planning_participants%')
                LOOP EXECUTE replace(replace(replace(pg_get_functiondef(f.oid),'inviteme.planning_guests','inviteme.reception_invitations'),
                    'inviteme.planning_places','inviteme.invitation_slots'),'inviteme.planning_participants','inviteme.invitation_slots'); END LOOP;
                END $$;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_guests_WeddingId_PartyId",
                schema: "inviteme",
                table: "guests",
                columns: new[] { "WeddingId", "PartyId" });

            migrationBuilder.CreateIndex(
                name: "IX_invitation_slots_InvitationId_Position",
                schema: "inviteme",
                table: "invitation_slots",
                columns: new[] { "InvitationId", "Position" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_invitation_slots_LegacyParticipantId",
                schema: "inviteme",
                table: "invitation_slots",
                column: "LegacyParticipantId",
                unique: true,
                filter: "\"LegacyParticipantId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_invitation_slots_WeddingId_ReceptionId_PersonGuestId",
                schema: "inviteme",
                table: "invitation_slots",
                columns: new[] { "WeddingId", "ReceptionId", "PersonGuestId" },
                unique: true,
                filter: "\"ArchivedAt\" IS NULL AND \"PersonGuestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_parties_InvitationToken",
                schema: "inviteme",
                table: "parties",
                column: "InvitationToken",
                unique: true,
                filter: "\"InvitationToken\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_parties_WeddingId_Email",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "Email" },
                filter: "\"Email\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_parties_WeddingId_Phone",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "Phone" },
                filter: "\"Phone\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_parties_WeddingId_RecipientName",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "RecipientName" });

            migrationBuilder.CreateIndex(
                name: "IX_reception_invitations_InvitationToken",
                schema: "inviteme",
                table: "reception_invitations",
                column: "InvitationToken",
                unique: true,
                filter: "\"InvitationToken\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_reception_invitations_thank_you_identity",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingId", "thank_you_identity_id" });

            migrationBuilder.CreateIndex(
                name: "IX_reception_invitations_WeddingId_reception_id",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "uq_planning_guests_wedding_guest_reception",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingGuestId", "reception_id" },
                unique: true,
                filter: "\"ArchivedAt\" IS NULL AND reception_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "uq_reception_invitations_gift_transfer_code",
                schema: "inviteme",
                table: "reception_invitations",
                column: "GiftTransferCode",
                unique: true,
                filter: "\"GiftTransferCode\" IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_send_jobs_reception_invitations_planning_guest_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                column: "planning_guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_check_ins_guest",
                schema: "inviteme",
                table: "planning_check_ins",
                column: "GuestId",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_check_ins_participant",
                schema: "inviteme",
                table: "planning_check_ins",
                column: "ParticipantId",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_check_ins_place",
                schema: "inviteme",
                table: "planning_check_ins",
                column: "PlaceId",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_dietary_notes_participant",
                schema: "inviteme",
                table: "planning_dietary_notes",
                column: "participant_id",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_gift_proofs_guest",
                schema: "inviteme",
                table: "planning_gift_proofs",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_gifts_guest",
                schema: "inviteme",
                table: "planning_gifts",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_gifts_participant",
                schema: "inviteme",
                table: "planning_gifts",
                column: "participant_id",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_import_tasks_parties_WeddingGuestId",
                schema: "inviteme",
                table: "planning_import_tasks",
                column: "WeddingGuestId",
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_import_tasks_reception_invitations_GuestId",
                schema: "inviteme",
                table: "planning_import_tasks",
                column: "GuestId",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_rsvp_history_guest",
                schema: "inviteme",
                table: "planning_rsvp_history",
                column: "actor_guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_rsvp_locks_guest",
                schema: "inviteme",
                table: "planning_rsvp_locks",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_rsvp_reminders_guest",
                schema: "inviteme",
                table: "planning_rsvp_reminders",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_rsvp_requests_guest",
                schema: "inviteme",
                table: "planning_rsvp_requests",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_planning_rsvps_guest",
                schema: "inviteme",
                table: "planning_rsvps",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_seat_assignments_invitation_slots_PlaceId",
                schema: "inviteme",
                table: "planning_seat_assignments",
                column: "PlaceId",
                principalSchema: "inviteme",
                principalTable: "invitation_slots",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_reception_arrival_records_reception_invitations_LinkedGuest~",
                schema: "inviteme",
                table: "reception_arrival_records",
                column: "LinkedGuestId",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_thank_you_messages_guest",
                schema: "inviteme",
                table: "thank_you_messages",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_thank_you_send_jobs_guest",
                schema: "inviteme",
                table: "thank_you_send_jobs",
                column: "guest_id",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
            migrationBuilder.DropTable(name: "_legacy_planning_places", schema: "inviteme");
            migrationBuilder.DropTable(name: "_legacy_planning_participants", schema: "inviteme");
            migrationBuilder.DropTable(name: "_legacy_planning_guests", schema: "inviteme");
            migrationBuilder.DropTable(name: "_legacy_wedding_guests", schema: "inviteme");
            migrationBuilder.Sql("""
                ALTER TABLE inviteme.parties ADD CONSTRAINT fk_party_leader
                    FOREIGN KEY ("WeddingId","Id","LeaderGuestId") REFERENCES inviteme.guests("WeddingId","PartyId","Id")
                    DEFERRABLE INITIALLY DEFERRED;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Restore a verified pre-migration backup to downgrade the four-table guest model; slot identity history cannot be reconstructed losslessly.");
        }
    }
}

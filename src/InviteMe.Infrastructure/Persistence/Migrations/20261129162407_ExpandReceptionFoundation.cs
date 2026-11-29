using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ExpandReceptionFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_tables",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_seating_plans",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvps",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_settings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_requests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_reminders",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_locks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_request_receipts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_import_tasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_guests",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_check_ins",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_wording_settings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_send_batches",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_drafts",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "invitation_delivery_consumption",
                schema: "inviteme",
                columns: table => new
                {
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ProviderName = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    ProviderMessageId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    RecipientCorrelation = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true),
                    ProviderStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ProviderStatusUpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_invitation_delivery_consumption", x => x.JobId);
                    table.CheckConstraint("ck_delivery_consumption_channel", "\"Channel\" IN ('EMAIL','SMS')");
                    table.ForeignKey(
                        name: "FK_invitation_delivery_consumption_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "reception_deletion_operations",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    RequestHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Stage = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    LeaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastProgressAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reception_deletion_operations", x => x.Id);
                    table.CheckConstraint("ck_reception_deletion_completed", "(\"Stage\" = 'COMPLETED') = (\"CompletedAt\" IS NOT NULL)");
                    table.CheckConstraint("ck_reception_deletion_stage", "\"Stage\" IN ('REQUESTED','DRAINING','AWAITING_RECONCILIATION','PURGE_RETRY','CLEANUP_PENDING','NEEDS_REVIEW','COMPLETED')");
                    table.ForeignKey(
                        name: "FK_reception_deletion_operations_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "retired_gift_references",
                schema: "inviteme",
                columns: table => new
                {
                    Code = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceGuestId = table.Column<Guid>(type: "uuid", nullable: false),
                    GiverNameSnapshot = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    RetiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_retired_gift_references", x => x.Code);
                    table.ForeignKey(
                        name: "FK_retired_gift_references_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "revoked_invitation_tokens",
                schema: "inviteme",
                columns: table => new
                {
                    TokenDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_revoked_invitation_tokens", x => x.TokenDigest);
                });

            migrationBuilder.CreateTable(
                name: "wedding_receptions",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    IsLegacy = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StartsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Timezone = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    VenueName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    VenueAddress = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RsvpDeadline = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MaxCapacity = table.Column<int>(type: "integer", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wedding_receptions", x => x.Id);
                    table.UniqueConstraint("AK_wedding_receptions_WeddingId_Id", x => new { x.WeddingId, x.Id });
                    table.CheckConstraint("ck_reception_capacity", "\"MaxCapacity\" IS NULL OR \"MaxCapacity\" > 0");
                    table.CheckConstraint("ck_reception_dates", "(\"EndsAt\" IS NULL OR (\"StartsAt\" IS NOT NULL AND \"EndsAt\" > \"StartsAt\")) AND (\"RsvpDeadline\" IS NULL OR \"StartsAt\" IS NULL OR \"RsvpDeadline\" <= \"StartsAt\")");
                    table.CheckConstraint("ck_reception_status", "\"Status\" IN ('ACTIVE','DELETING')");
                    table.CheckConstraint("ck_reception_type", "\"Type\" IN ('UNCLASSIFIED','GROOM','BRIDE','JOINT') AND (\"Type\" <> 'UNCLASSIFIED' OR \"IsLegacy\")");
                    table.ForeignKey(
                        name: "FK_wedding_receptions_weddings_WeddingId",
                        column: x => x.WeddingId,
                        principalSchema: "inviteme",
                        principalTable: "weddings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "reception_deletion_outbox",
                schema: "inviteme",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ProcessedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reception_deletion_outbox", x => x.Id);
                    table.ForeignKey(
                        name: "FK_reception_deletion_outbox_reception_deletion_operations_Ope~",
                        column: x => x.OperationId,
                        principalSchema: "inviteme",
                        principalTable: "reception_deletion_operations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "wedding_reception_invitations",
                schema: "inviteme",
                columns: table => new
                {
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    WeddingId = table.Column<Guid>(type: "uuid", nullable: false),
                    DraftDocumentJson = table.Column<string>(type: "jsonb", nullable: true),
                    PublishedSnapshotJson = table.Column<string>(type: "jsonb", nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    PublishedBy = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wedding_reception_invitations", x => x.ReceptionId);
                    table.CheckConstraint("ck_reception_invitation_publication", "(\"Status\" = 'DRAFT' AND \"PublishedSnapshotJson\" IS NULL) OR (\"Status\" = 'PUBLISHED' AND \"PublishedSnapshotJson\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_wedding_reception_invitations_wedding_receptions_WeddingId_~",
                        columns: x => new { x.WeddingId, x.ReceptionId },
                        principalSchema: "inviteme",
                        principalTable: "wedding_receptions",
                        principalColumns: new[] { "WeddingId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_planning_tables_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_tables",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_seating_plans_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_seating_plans",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_rsvps_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvps",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_rsvp_settings_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_settings",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_rsvp_requests_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_requests",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_rsvp_reminders_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_reminders",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_rsvp_locks_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_locks",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_request_receipts_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_request_receipts",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_import_tasks_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_import_tasks",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_guests_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_guests",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_planning_check_ins_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_check_ins",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_invitation_wording_settings_WeddingId_reception_id",
                schema: "inviteme",
                table: "invitation_wording_settings",
                columns: new[] { "WeddingId", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_invitation_send_jobs_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_invitation_send_batches_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_send_batches",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_invitation_drafts_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_drafts",
                columns: new[] { "wedding_id", "reception_id" });

            migrationBuilder.CreateIndex(
                name: "IX_invitation_delivery_consumption_WeddingId_Channel",
                schema: "inviteme",
                table: "invitation_delivery_consumption",
                columns: new[] { "WeddingId", "Channel" });

            migrationBuilder.CreateIndex(
                name: "IX_reception_deletion_operations_WeddingId_IdempotencyKey",
                schema: "inviteme",
                table: "reception_deletion_operations",
                columns: new[] { "WeddingId", "IdempotencyKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_reception_deletion_outbox_ProcessedAt_CreatedAt",
                schema: "inviteme",
                table: "reception_deletion_outbox",
                columns: new[] { "ProcessedAt", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_wedding_receptions_WeddingId_Type",
                schema: "inviteme",
                table: "wedding_receptions",
                columns: new[] { "WeddingId", "Type" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_drafts_wedding_receptions_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_drafts",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_send_batches_wedding_receptions_wedding_id_recep~",
                schema: "inviteme",
                table: "invitation_send_batches",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_send_jobs_wedding_receptions_wedding_id_receptio~",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_wording_settings_wedding_receptions_WeddingId_re~",
                schema: "inviteme",
                table: "invitation_wording_settings",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_check_ins_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_check_ins",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_guests_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_guests",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_import_tasks_wedding_receptions_WeddingId_receptio~",
                schema: "inviteme",
                table: "planning_import_tasks",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_request_receipts_wedding_receptions_WeddingId_rece~",
                schema: "inviteme",
                table: "planning_request_receipts",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_rsvp_locks_wedding_receptions_wedding_id_reception~",
                schema: "inviteme",
                table: "planning_rsvp_locks",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_rsvp_reminders_wedding_receptions_wedding_id_recep~",
                schema: "inviteme",
                table: "planning_rsvp_reminders",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_rsvp_requests_wedding_receptions_wedding_id_recept~",
                schema: "inviteme",
                table: "planning_rsvp_requests",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_rsvp_settings_wedding_receptions_wedding_id_recept~",
                schema: "inviteme",
                table: "planning_rsvp_settings",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_rsvps_wedding_receptions_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvps",
                columns: new[] { "wedding_id", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_seating_plans_wedding_receptions_WeddingId_recepti~",
                schema: "inviteme",
                table: "planning_seating_plans",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_planning_tables_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_tables",
                columns: new[] { "WeddingId", "reception_id" },
                principalSchema: "inviteme",
                principalTable: "wedding_receptions",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_invitation_drafts_wedding_receptions_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_drafts");

            migrationBuilder.DropForeignKey(
                name: "FK_invitation_send_batches_wedding_receptions_wedding_id_recep~",
                schema: "inviteme",
                table: "invitation_send_batches");

            migrationBuilder.DropForeignKey(
                name: "FK_invitation_send_jobs_wedding_receptions_wedding_id_receptio~",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropForeignKey(
                name: "FK_invitation_wording_settings_wedding_receptions_WeddingId_re~",
                schema: "inviteme",
                table: "invitation_wording_settings");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_check_ins_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_check_ins");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_guests_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_import_tasks_wedding_receptions_WeddingId_receptio~",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_request_receipts_wedding_receptions_WeddingId_rece~",
                schema: "inviteme",
                table: "planning_request_receipts");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_rsvp_locks_wedding_receptions_wedding_id_reception~",
                schema: "inviteme",
                table: "planning_rsvp_locks");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_rsvp_reminders_wedding_receptions_wedding_id_recep~",
                schema: "inviteme",
                table: "planning_rsvp_reminders");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_rsvp_requests_wedding_receptions_wedding_id_recept~",
                schema: "inviteme",
                table: "planning_rsvp_requests");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_rsvp_settings_wedding_receptions_wedding_id_recept~",
                schema: "inviteme",
                table: "planning_rsvp_settings");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_rsvps_wedding_receptions_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_seating_plans_wedding_receptions_WeddingId_recepti~",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.DropForeignKey(
                name: "FK_planning_tables_wedding_receptions_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_tables");

            migrationBuilder.DropTable(
                name: "invitation_delivery_consumption",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "reception_deletion_outbox",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "retired_gift_references",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "revoked_invitation_tokens",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "wedding_reception_invitations",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "reception_deletion_operations",
                schema: "inviteme");

            migrationBuilder.DropTable(
                name: "wedding_receptions",
                schema: "inviteme");

            migrationBuilder.DropIndex(
                name: "IX_planning_tables_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_tables");

            migrationBuilder.DropIndex(
                name: "IX_planning_seating_plans_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.DropIndex(
                name: "IX_planning_rsvps_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.DropIndex(
                name: "IX_planning_rsvp_settings_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_settings");

            migrationBuilder.DropIndex(
                name: "IX_planning_rsvp_requests_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_requests");

            migrationBuilder.DropIndex(
                name: "IX_planning_rsvp_reminders_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_reminders");

            migrationBuilder.DropIndex(
                name: "IX_planning_rsvp_locks_wedding_id_reception_id",
                schema: "inviteme",
                table: "planning_rsvp_locks");

            migrationBuilder.DropIndex(
                name: "IX_planning_request_receipts_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_request_receipts");

            migrationBuilder.DropIndex(
                name: "IX_planning_import_tasks_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropIndex(
                name: "IX_planning_guests_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropIndex(
                name: "IX_planning_check_ins_WeddingId_reception_id",
                schema: "inviteme",
                table: "planning_check_ins");

            migrationBuilder.DropIndex(
                name: "IX_invitation_wording_settings_WeddingId_reception_id",
                schema: "inviteme",
                table: "invitation_wording_settings");

            migrationBuilder.DropIndex(
                name: "IX_invitation_send_jobs_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropIndex(
                name: "IX_invitation_send_batches_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_send_batches");

            migrationBuilder.DropIndex(
                name: "IX_invitation_drafts_wedding_id_reception_id",
                schema: "inviteme",
                table: "invitation_drafts");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_tables");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_seating_plans");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvps");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_settings");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_requests");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_reminders");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_rsvp_locks");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_request_receipts");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_import_tasks");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_guests");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "planning_check_ins");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_wording_settings");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_send_batches");

            migrationBuilder.DropColumn(
                name: "reception_id",
                schema: "inviteme",
                table: "invitation_drafts");
        }
    }
}

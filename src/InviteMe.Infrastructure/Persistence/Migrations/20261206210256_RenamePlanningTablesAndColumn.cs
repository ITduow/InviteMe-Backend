using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RenamePlanningTablesAndColumn : Migration
    {
        private static readonly (string OldName, string NewName)[] TableRenames =
        [
            ("planning_request_receipts", "idempotency_receipts"),
            ("planning_import_tasks", "guest_import_tasks"),
            ("planning_rsvps", "rsvp_responses"),
            ("planning_rsvp_requests", "rsvp_change_requests"),
            ("planning_rsvp_locks", "invitation_rsvp_locks"),
            ("planning_rsvp_reminders", "rsvp_reminders"),
            ("planning_seating_plans", "seating_plans"),
            ("planning_tables", "seating_tables"),
            ("planning_seat_assignments", "seat_assignments"),
            ("planning_check_ins", "guest_check_ins"),
            ("planning_rsvp_history", "rsvp_response_history"),
            ("planning_dietary_notes", "slot_dietary_notes"),
            ("planning_rsvp_settings", "wedding_rsvp_settings"),
            ("planning_gift_accounts", "gift_bank_accounts"),
            ("planning_gift_bank_hubs", "gift_bank_hubs"),
            ("planning_gifts", "gifts"),
            ("planning_gift_proofs", "gift_proofs"),
            ("planning_gift_transactions", "gift_transactions"),
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var (oldName, newName) in TableRenames)
            {
                migrationBuilder.RenameTable(
                    name: oldName,
                    schema: "inviteme",
                    newName: newName,
                    newSchema: "inviteme");
            }

            migrationBuilder.DropIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.RenameColumn(
                name: "planning_guest_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                newName: "reception_invitation_id");

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "reception_invitation_id", "channel" },
                unique: true,
                filter: "reception_invitation_id IS NOT NULL");

            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION inviteme.rsvp_history_append_only()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $function$
                BEGIN
                    IF TG_OP = 'DELETE' AND current_setting('inviteme.allow_wedding_purge', true) = 'on' THEN RETURN OLD; END IF;
                    IF TG_OP = 'DELETE' AND EXISTS (
                        SELECT 1 FROM inviteme.reception_deletion_operations op
                        JOIN inviteme.wedding_receptions reception ON reception."Id" = op."ReceptionId" AND reception."WeddingId" = op."WeddingId"
                        JOIN inviteme.weddings wedding ON wedding.id = op."WeddingId" AND wedding.owner_user_id = op."RequestedBy"
                        JOIN inviteme.rsvp_responses rsvp ON rsvp.id = OLD.rsvp_id AND rsvp.wedding_id = op."WeddingId" AND rsvp.reception_id = op."ReceptionId"
                        WHERE op."Id" = NULLIF(current_setting('inviteme.reception_purge_operation', true), '')::uuid
                            AND op."Stage" = 'DRAINING' AND reception."Status" = 'DELETING'
                    ) THEN RETURN OLD; END IF;
                    RAISE EXCEPTION 'rsvp_history is append-only: % is not allowed', TG_OP USING ERRCODE = 'restrict_violation';
                END;
                $function$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION inviteme.rsvp_history_append_only()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $function$
                BEGIN
                    IF TG_OP = 'DELETE' AND current_setting('inviteme.allow_wedding_purge', true) = 'on' THEN RETURN OLD; END IF;
                    IF TG_OP = 'DELETE' AND EXISTS (
                        SELECT 1 FROM inviteme.reception_deletion_operations op
                        JOIN inviteme.wedding_receptions reception ON reception."Id" = op."ReceptionId" AND reception."WeddingId" = op."WeddingId"
                        JOIN inviteme.weddings wedding ON wedding.id = op."WeddingId" AND wedding.owner_user_id = op."RequestedBy"
                        JOIN inviteme.planning_rsvps rsvp ON rsvp.id = OLD.rsvp_id AND rsvp.wedding_id = op."WeddingId" AND rsvp.reception_id = op."ReceptionId"
                        WHERE op."Id" = NULLIF(current_setting('inviteme.reception_purge_operation', true), '')::uuid
                            AND op."Stage" = 'DRAINING' AND reception."Status" = 'DELETING'
                    ) THEN RETURN OLD; END IF;
                    RAISE EXCEPTION 'rsvp_history is append-only: % is not allowed', TG_OP USING ERRCODE = 'restrict_violation';
                END;
                $function$;
                """);

            migrationBuilder.DropIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs");

            migrationBuilder.RenameColumn(
                name: "reception_invitation_id",
                schema: "inviteme",
                table: "invitation_send_jobs",
                newName: "planning_guest_id");

            migrationBuilder.CreateIndex(
                name: "uq_invitation_send_jobs_guest_channel",
                schema: "inviteme",
                table: "invitation_send_jobs",
                columns: new[] { "batch_id", "planning_guest_id", "channel" },
                unique: true,
                filter: "planning_guest_id IS NOT NULL");

            for (var i = TableRenames.Length - 1; i >= 0; i--)
            {
                var (oldName, newName) = TableRenames[i];
                migrationBuilder.RenameTable(
                    name: newName,
                    schema: "inviteme",
                    newName: oldName,
                    newSchema: "inviteme");
            }
        }
    }
}

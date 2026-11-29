using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReceptionDeletionSafety : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION inviteme.rsvp_history_append_only()
                RETURNS TRIGGER LANGUAGE plpgsql AS $$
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
                END; $$;
                """);

            migrationBuilder.AddColumn<Guid>(
                name: "source_guest_id",
                schema: "inviteme",
                table: "planning_gifts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "source_participant_id",
                schema: "inviteme",
                table: "planning_gifts",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM inviteme.reception_deletion_operations) THEN
                        RAISE EXCEPTION 'Deletion history exists. A reviewed forward migration is required to preserve retained evidence.';
                    END IF;
                END $$;
                CREATE OR REPLACE FUNCTION inviteme.rsvp_history_append_only()
                RETURNS TRIGGER LANGUAGE plpgsql AS $$ BEGIN
                    IF TG_OP = 'DELETE' AND current_setting('inviteme.allow_wedding_purge', true) = 'on' THEN RETURN OLD; END IF;
                    RAISE EXCEPTION 'rsvp_history is append-only: % is not allowed', TG_OP USING ERRCODE = 'restrict_violation';
                END; $$;
                """);

            migrationBuilder.DropColumn(
                name: "source_guest_id",
                schema: "inviteme",
                table: "planning_gifts");

            migrationBuilder.DropColumn(
                name: "source_participant_id",
                schema: "inviteme",
                table: "planning_gifts");
        }
    }
}

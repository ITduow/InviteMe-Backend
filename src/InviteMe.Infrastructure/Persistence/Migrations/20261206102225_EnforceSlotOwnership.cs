using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EnforceSlotOwnership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_guests_parties_PartyId",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropForeignKey(
                name: "FK_invitation_slots_reception_invitations_InvitationId",
                schema: "inviteme",
                table: "invitation_slots");

            migrationBuilder.DropForeignKey(
                name: "FK_reception_invitations_parties_WeddingGuestId",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.AddUniqueConstraint(
                name: "AK_reception_invitations_WeddingId_WeddingGuestId_Id",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingId", "WeddingGuestId", "Id" });

            migrationBuilder.AddUniqueConstraint(
                name: "AK_parties_WeddingId_Id",
                schema: "inviteme",
                table: "parties",
                columns: new[] { "WeddingId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_invitation_slots_InvitationId_PersonGuestId",
                schema: "inviteme",
                table: "invitation_slots",
                columns: new[] { "InvitationId", "PersonGuestId" },
                unique: true,
                filter: "\"ArchivedAt\" IS NULL AND \"PersonGuestId\" IS NOT NULL");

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
                name: "FK_invitation_slots_reception_invitations_WeddingId_PartyId_In~",
                schema: "inviteme",
                table: "invitation_slots",
                columns: new[] { "WeddingId", "PartyId", "InvitationId" },
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumns: new[] { "WeddingId", "WeddingGuestId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_reception_invitations_parties_WeddingId_WeddingGuestId",
                schema: "inviteme",
                table: "reception_invitations",
                columns: new[] { "WeddingId", "WeddingGuestId" },
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumns: new[] { "WeddingId", "Id" },
                onDelete: ReferentialAction.Restrict);
            migrationBuilder.Sql("""
                CREATE FUNCTION inviteme.validate_slot_scope() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE invitation inviteme.reception_invitations%ROWTYPE;
                BEGIN
                    SELECT * INTO invitation FROM inviteme.reception_invitations WHERE "Id"=NEW."InvitationId";
                    IF NOT FOUND OR NEW."WeddingId"<>invitation."WeddingId" OR NEW."PartyId"<>invitation."WeddingGuestId"
                        OR NEW."ReceptionId" IS DISTINCT FROM invitation.reception_id THEN
                        RAISE EXCEPTION 'Slot belongs to another wedding, party or reception' USING ERRCODE='23503';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE CONSTRAINT TRIGGER check_slot_scope AFTER INSERT OR UPDATE ON inviteme.invitation_slots
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION inviteme.validate_slot_scope();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER check_slot_scope ON inviteme.invitation_slots; DROP FUNCTION inviteme.validate_slot_scope();");
            migrationBuilder.DropForeignKey(
                name: "FK_guests_parties_WeddingId_PartyId",
                schema: "inviteme",
                table: "guests");

            migrationBuilder.DropForeignKey(
                name: "FK_invitation_slots_reception_invitations_WeddingId_PartyId_In~",
                schema: "inviteme",
                table: "invitation_slots");

            migrationBuilder.DropForeignKey(
                name: "FK_reception_invitations_parties_WeddingId_WeddingGuestId",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_reception_invitations_WeddingId_WeddingGuestId_Id",
                schema: "inviteme",
                table: "reception_invitations");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_parties_WeddingId_Id",
                schema: "inviteme",
                table: "parties");

            migrationBuilder.DropIndex(
                name: "IX_invitation_slots_InvitationId_PersonGuestId",
                schema: "inviteme",
                table: "invitation_slots");

            migrationBuilder.AddForeignKey(
                name: "FK_guests_parties_PartyId",
                schema: "inviteme",
                table: "guests",
                column: "PartyId",
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_invitation_slots_reception_invitations_InvitationId",
                schema: "inviteme",
                table: "invitation_slots",
                column: "InvitationId",
                principalSchema: "inviteme",
                principalTable: "reception_invitations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_reception_invitations_parties_WeddingGuestId",
                schema: "inviteme",
                table: "reception_invitations",
                column: "WeddingGuestId",
                principalSchema: "inviteme",
                principalTable: "parties",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}

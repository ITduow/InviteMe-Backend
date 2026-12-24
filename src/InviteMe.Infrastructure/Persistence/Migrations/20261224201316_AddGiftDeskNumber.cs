using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddGiftDeskNumber : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_gifts_item",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.AddColumn<int>(
                name: "desk_number",
                schema: "inviteme",
                table: "gifts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_gifts_item",
                schema: "inviteme",
                table: "gifts",
                sql: "(method = 'ITEM') = (item_name IS NOT NULL) AND (method <> 'ITEM' OR ((status IN ('PAID','CANCELLED') OR declared_by_guest) AND amount_expected IS NULL AND amount_received IS NULL AND item_quantity BETWEEN 1 AND 1000 AND (item_value IS NULL OR item_value >= 0)))");

            // Envelopes already recorded keep the number the desk showed so far: oldest first, without cancelled gifts and
            // presents still waiting to be handed over.
            migrationBuilder.Sql("""
                UPDATE inviteme.gifts g SET desk_number = n.rn
                FROM (SELECT id, row_number() OVER (PARTITION BY wedding_id, reception_id ORDER BY created_at, id) AS rn
                      FROM inviteme.gifts
                      WHERE status <> 'CANCELLED' AND NOT (declared_by_guest AND status = 'PENDING')
                        AND (method IN ('CASH', 'ITEM') OR (method = 'TRANSFER' AND (proof_id IS NOT NULL OR claimed_at IS NOT NULL)))) n
                WHERE g.id = n.id;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The old rule has no cancelled presents: they were received entries before.
            migrationBuilder.Sql("DELETE FROM inviteme.gifts WHERE method = 'ITEM' AND status = 'CANCELLED' AND NOT declared_by_guest;");
            migrationBuilder.DropCheckConstraint(
                name: "ck_planning_gifts_item",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.DropColumn(
                name: "desk_number",
                schema: "inviteme",
                table: "gifts");

            migrationBuilder.AddCheckConstraint(
                name: "ck_planning_gifts_item",
                schema: "inviteme",
                table: "gifts",
                sql: "(method = 'ITEM') = (item_name IS NOT NULL) AND (method <> 'ITEM' OR ((status = 'PAID' OR declared_by_guest) AND amount_expected IS NULL AND amount_received IS NULL AND item_quantity BETWEEN 1 AND 1000 AND (item_value IS NULL OR item_value >= 0)))");
        }
    }
}

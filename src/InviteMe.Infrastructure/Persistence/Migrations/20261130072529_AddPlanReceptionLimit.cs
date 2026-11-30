using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Plans limit how many receptions (groom, bride, joint) one wedding manages: FREE 1, BASIC 2, PREMIUM 3.
    /// A value an admin already set is kept.
    /// </summary>
    public partial class AddPlanReceptionLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || jsonb_build_object('receptions',
                    CASE code WHEN 'FREE' THEN 1 WHEN 'BASIC' THEN 2 WHEN 'PREMIUM' THEN 3 END)
                WHERE code IN ('FREE', 'BASIC', 'PREMIUM')
                  AND NOT (COALESCE(limits_json, '{}'::jsonb) ? 'receptions');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE inviteme.plans SET limits_json = limits_json - 'receptions' WHERE limits_json ? 'receptions';");
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OpenAllTemplatesOnAllPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"premiumTemplates":true}'::jsonb
                WHERE code IN ('FREE', 'BASIC', 'PREMIUM');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"premiumTemplates":false}'::jsonb
                WHERE code = 'FREE';
                """);
        }
    }
}

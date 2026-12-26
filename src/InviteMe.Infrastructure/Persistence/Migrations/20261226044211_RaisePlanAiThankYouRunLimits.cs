using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Raises the default AI thank-you run quota for paid plans: BASIC 1 -> 15, PREMIUM 5 -> 50.
    /// Higher limits or unlimited (null) configured by an admin are preserved.
    /// </summary>
    public partial class RaisePlanAiThankYouRunLimits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"aiThankYouRuns":15}'::jsonb
                WHERE code = 'BASIC'
                  AND (
                    NOT (COALESCE(limits_json, '{}'::jsonb) ? 'aiThankYouRuns')
                    OR (
                      jsonb_typeof(COALESCE(limits_json, '{}'::jsonb)->'aiThankYouRuns') = 'number'
                      AND (COALESCE(limits_json, '{}'::jsonb)->>'aiThankYouRuns')::int < 15
                    )
                  );
                """);

            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"aiThankYouRuns":50}'::jsonb
                WHERE code = 'PREMIUM'
                  AND (
                    NOT (COALESCE(limits_json, '{}'::jsonb) ? 'aiThankYouRuns')
                    OR (
                      jsonb_typeof(COALESCE(limits_json, '{}'::jsonb)->'aiThankYouRuns') = 'number'
                      AND (COALESCE(limits_json, '{}'::jsonb)->>'aiThankYouRuns')::int < 50
                    )
                  );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"aiThankYouRuns":1}'::jsonb
                WHERE code = 'BASIC'
                  AND jsonb_typeof(COALESCE(limits_json, '{}'::jsonb)->'aiThankYouRuns') = 'number'
                  AND (COALESCE(limits_json, '{}'::jsonb)->>'aiThankYouRuns')::int = 15;
                """);

            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"aiThankYouRuns":5}'::jsonb
                WHERE code = 'PREMIUM'
                  AND jsonb_typeof(COALESCE(limits_json, '{}'::jsonb)->'aiThankYouRuns') = 'number'
                  AND (COALESCE(limits_json, '{}'::jsonb)->>'aiThankYouRuns')::int = 50;
                """);
        }
    }
}

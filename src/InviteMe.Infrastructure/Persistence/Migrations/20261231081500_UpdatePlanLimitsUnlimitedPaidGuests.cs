using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InviteMe.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Aligns the 3 ONE_TIME plans with feature + messaging-tier monetization:
    /// - FREE: 50 guests, 1 reception, 5 tables, 50 emails, 15 images, 14d public link.
    /// - BASIC: commercially unlimited guests (enforced by 5,000 technical safety ceiling), 3 receptions, 500 emails, 100 SMS, 2 reminder rounds, 80 images, 2 co-hosts, 15 AI runs, 180d public link.
    /// - PREMIUM: commercially unlimited guests & receptions, 2,000 emails, 500 SMS, unlimited reminder rounds, 250 images, 10 co-hosts, 50 AI runs, 730d public link.
    /// </summary>
    public partial class UpdatePlanLimitsUnlimitedPaidGuests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"guestPlaces":50,"receptions":1,"seatingTables":5,"emailInvites":50,"smsInvites":0,"reminderRounds":0,"mediaImages":15,"coHosts":0,"aiThankYouRuns":0,"checkin":false,"giftQr":false,"giftExport":false,"publicSeatLookup":false,"customSlug":false,"brandingBadge":true,"publicLinkDaysAfterWedding":14,"retentionDaysAfterWedding":30}'::jsonb
                WHERE code = 'FREE';
                """);

            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"guestPlaces":null,"receptions":3,"seatingTables":null,"emailInvites":500,"smsInvites":100,"reminderRounds":2,"mediaImages":80,"coHosts":2,"aiThankYouRuns":15,"checkin":true,"giftQr":true,"giftExport":true,"publicSeatLookup":true,"customSlug":true,"brandingBadge":false,"publicLinkDaysAfterWedding":180,"retentionDaysAfterWedding":365}'::jsonb
                WHERE code = 'BASIC';
                """);

            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"guestPlaces":null,"receptions":null,"seatingTables":null,"emailInvites":2000,"smsInvites":500,"reminderRounds":null,"mediaImages":250,"coHosts":10,"aiThankYouRuns":50,"checkin":true,"giftQr":true,"giftExport":true,"publicSeatLookup":true,"customSlug":true,"brandingBadge":false,"publicLinkDaysAfterWedding":730,"retentionDaysAfterWedding":730}'::jsonb
                WHERE code = 'PREMIUM';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"guestPlaces":50,"receptions":1,"seatingTables":5,"emailInvites":50,"smsInvites":0,"reminderRounds":0,"mediaImages":10,"coHosts":0,"aiThankYouRuns":0,"publicLinkDaysAfterWedding":7,"retentionDaysAfterWedding":30}'::jsonb
                WHERE code = 'FREE';
                """);

            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"guestPlaces":300,"receptions":1,"seatingTables":null,"emailInvites":600,"smsInvites":100,"reminderRounds":2,"mediaImages":60,"coHosts":2,"aiThankYouRuns":15,"publicLinkDaysAfterWedding":183,"retentionDaysAfterWedding":365}'::jsonb
                WHERE code = 'BASIC';
                """);

            migrationBuilder.Sql(
                """
                UPDATE inviteme.plans
                SET limits_json = COALESCE(limits_json, '{}'::jsonb) || '{"guestPlaces":1000,"receptions":null,"seatingTables":null,"emailInvites":2000,"smsInvites":500,"reminderRounds":null,"mediaImages":200,"coHosts":10,"aiThankYouRuns":50,"publicLinkDaysAfterWedding":730,"retentionDaysAfterWedding":730}'::jsonb
                WHERE code = 'PREMIUM';
                """);
        }
    }
}

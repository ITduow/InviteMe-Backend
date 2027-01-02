using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InviteMe.UnitTests;

public sealed class MigrationSafetyTests
{
    private static InviteMeDbContext CreateModelOnlyContext()
    {
        var options = new DbContextOptionsBuilder<InviteMeDbContext>()
            .UseNpgsql("Host=localhost;Database=model_only;Username=unused;Password=unused")
            .Options;
        return new InviteMeDbContext(options);
    }

    [Fact]
    public void UnifySeatAssignmentMigration_ReconcilesOrphansNullsAndConflictsBeforeInvariantCheck()
    {
        using var db = CreateModelOnlyContext();
        var script = db.GetService<IMigrator>().GenerateScript(
            fromMigration: "20270101155041_SimplifyGuestCheckInToSingleGuestId",
            toMigration: "20270102010000_UnifySeatAssignmentGuestId");

        var deleteOrphansIndex = script.IndexOf("DELETE FROM inviteme.seat_assignments", StringComparison.Ordinal);
        var backfillNullIndex = script.IndexOf("SET \"PersonGuestId\" = s.\"PlaceId\"", StringComparison.Ordinal);
        var remapConflictIndex = script.IndexOf("SET \"PlaceId\" = s.\"PersonGuestId\"", StringComparison.Ordinal);
        var invariantCheckIndex = script.IndexOf("Missing or conflicting guest identity in seat_assignments", StringComparison.Ordinal);
        var renameColumnIndex = script.IndexOf("RENAME COLUMN \"PlaceId\" TO \"GuestId\"", StringComparison.Ordinal);

        Assert.True(deleteOrphansIndex > 0, "Expected migration to delete orphaned seat_assignments rows before checking invariant.");
        Assert.True(backfillNullIndex > deleteOrphansIndex, "Expected migration to backfill NULL PersonGuestId from valid PlaceId.");
        Assert.True(remapConflictIndex > backfillNullIndex, "Expected migration to remap conflicting PersonGuestId to PlaceId.");
        Assert.True(invariantCheckIndex > remapConflictIndex, "Expected invariant check to run after reconciliation.");
        Assert.True(renameColumnIndex > invariantCheckIndex, "Expected column rename to run after invariant check.");
    }

    [Fact]
    public void RetireWeddingRsvpSettingsMigration_PropagatesUnscopedSettingsInsteadOfAborting()
    {
        using var db = CreateModelOnlyContext();
        var script = db.GetService<IMigrator>().GenerateScript(
            fromMigration: "20270102010003_ClarifyArrivalAndAuditIdentities",
            toMigration: "20270102010004_RetireWeddingRsvpSettings");

        Assert.DoesNotContain("Reconcile unscoped wedding_rsvp_settings", script, StringComparison.Ordinal);
        Assert.Contains("WHERE reception_id IS NOT NULL", script, StringComparison.Ordinal);
        Assert.Contains("WHERE s.reception_id IS NULL", script, StringComparison.Ordinal);
        Assert.Contains("JOIN inviteme.wedding_receptions r ON r.\"WeddingId\" = s.wedding_id", script, StringComparison.Ordinal);
        Assert.Contains("ON CONFLICT (\"ReceptionId\") DO NOTHING", script, StringComparison.Ordinal);
    }
}

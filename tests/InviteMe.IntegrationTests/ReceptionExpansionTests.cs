using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionExpansionTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RetiringSettingsRefusesAmbiguousPoliciesAndKeepsReceptionOverrides() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.GetService<IMigrator>().MigrateAsync("20270102010003_ClarifyArrivalAndAuditIdentities");
        var owner = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.users(id,email,full_name) VALUES ({owner},'policy@example.test','Owner');
            INSERT INTO inviteme.weddings(id,owner_user_id,title,slug) VALUES
                ({first},{owner},'First','first'),({second},{owner},'Second','second');
            """);
        var a = WeddingReception.Create(first, "A", DateTimeOffset.UtcNow);
        var b = WeddingReception.Create(second, "B", DateTimeOffset.UtcNow);
        var existing = new Domain.Rsvps.ReceptionRsvpPolicy { WeddingId = second, ReceptionId = b.Id };
        existing.LockCheckInPolicy();
        db.AddRange(a, b, existing);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.wedding_rsvp_settings(wedding_id, reception_id, allow_walk_ins, version)
            VALUES ({first}, NULL, true, 3), ({second}, {b.Id}, true, 2);
            """);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());
        Assert.Contains("Reconcile unscoped", failure.MessageText);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE inviteme.wedding_rsvp_settings SET reception_id = {a.Id} WHERE wedding_id = {first}
            """);
        await db.Database.MigrateAsync();
        var policies = await db.Set<Domain.Rsvps.ReceptionRsvpPolicy>().AsNoTracking().ToDictionaryAsync(x => x.ReceptionId);
        Assert.True(policies[a.Id].AllowWalkIns);
        Assert.Equal(3, policies[a.Id].Version);
        Assert.False(policies[b.Id].AllowWalkIns);
        Assert.True(policies[b.Id].CheckInPolicyLocked);
    });

    private const string PreviousMigration = "20261119161951_AddBankDirectoryCache";

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ExpansionPreservesPopulatedLegacyKeysDataAndWriters() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        var wedding = Guid.NewGuid(); var owner = Guid.NewGuid(); var guest = Guid.NewGuid(); var token = new string('a', 64);
        var storyJson = """{"fixture":"story"}""";
        var draftJson = """{"fixture":"draft"}""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.users(id,email,full_name) VALUES ({owner},'expansion@example.test','Expansion Owner');
            INSERT INTO inviteme.weddings(id,owner_user_id,title,slug) VALUES ({wedding},{owner},'Expansion','expansion');
            INSERT INTO inviteme.wedding_settings(wedding_id,main_event_at,venue_name,website_draft_json,invitation_draft_document_json)
                VALUES ({wedding},'2027-01-01T10:00:00Z','Shared venue',{storyJson}::jsonb,{draftJson}::jsonb);
            INSERT INTO inviteme.planning_guests("Id","WeddingId","RecipientName","ExpectedPeople","Side","Group","Version","InvitationToken")
                VALUES ({guest},{wedding},'Legacy guest',3,'BRIDE','FAMILY',4,{token});
            INSERT INTO inviteme.planning_seating_plans("WeddingId","Version") VALUES ({wedding},7);
            """);
        var before = await Scalar<string>(db, $"SELECT (to_jsonb(g)-'reception_id')::text FROM inviteme.planning_guests g WHERE \"Id\"='{guest}'");
        var settings = await Scalar<string>(db, $"SELECT to_jsonb(s)::text FROM inviteme.wedding_settings s WHERE wedding_id='{wedding}'");
        var keys = await Keys(db);
        // Verify the expansion contract at its own migration boundary first.
        await db.GetService<IMigrator>().MigrateAsync("20261129162407_ExpandReceptionFoundation");
        Assert.Equal(before, await Scalar<string>(db, $"SELECT (to_jsonb(g)-'reception_id')::text FROM inviteme.planning_guests g WHERE \"Id\"='{guest}'"));
        Assert.Equal(settings, await Scalar<string>(db, $"SELECT to_jsonb(s)::text FROM inviteme.wedding_settings s WHERE wedding_id='{wedding}'"));
        var afterKeys = await Keys(db);
        foreach (var (name, definition) in keys) Assert.Equal(definition, afterKeys[name]);
        Assert.Equal(0L, await Scalar<long>(db, "SELECT count(*) FROM inviteme.wedding_receptions"));
        Assert.True(await Scalar<bool>(db, $"SELECT reception_id IS NULL FROM inviteme.planning_guests WHERE \"Id\"='{guest}'"));
        // A writer at the expansion version can still omit reception_id.
        var next = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.planning_guests("Id","WeddingId","RecipientName","ExpectedPeople","Side","Group","Version")
            VALUES ({next},{wedding},'Old writer',2,'GROOM','OTHER',1);
            """);
        Assert.Equal(5L, await Scalar<long>(db, $"SELECT sum(\"ExpectedPeople\") FROM inviteme.planning_guests WHERE \"WeddingId\"='{wedding}'"));
        Assert.Equal(7, await Scalar<int>(db, $"SELECT \"Version\" FROM inviteme.planning_seating_plans WHERE \"WeddingId\"='{wedding}'"));
        // Both historical writers must also survive the complete upgrade to the final schema.
        await db.Database.MigrateAsync();
        // Each old invitation keeps its one known person; without a reception its unnamed places are not carried over.
        Assert.Equal(2, await db.Set<Guest>().CountAsync(x => x.WeddingId == wedding));
        Assert.Equal(0, await db.Set<ReceptionInvitation>().CountAsync(x => x.WeddingId == wedding && x.AdditionalGuestLimitOverride != null));
        Assert.Equal(2, await db.Set<ReceptionInvitation>().CountAsync(x => x.WeddingId == wedding));
        Assert.Equal("Legacy guest", (await db.Set<ReceptionInvitation>().Include(x => x.Members).SingleAsync(x => x.Id == guest)).RecipientName);
        Assert.Equal(token, (await db.Set<ReceptionInvitation>().SingleAsync(x => x.Id == guest)).InvitationToken);
        Assert.Equal(7, await Scalar<int>(db, $"SELECT \"Version\" FROM inviteme.seating_plans WHERE \"WeddingId\"='{wedding}'"));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NewConstraintsRejectForeignOwnershipAndRollBackAtomicWrites() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        var owner = Guid.NewGuid(); var firstWedding = Guid.NewGuid(); var otherWedding = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.users(id,email,full_name) VALUES ({owner},'ownership@example.test','Owner');
            INSERT INTO inviteme.weddings(id,owner_user_id,title,slug) VALUES ({firstWedding},{owner},'First','first'),({otherWedding},{owner},'Other','other');
            """);
        var groom = WeddingReception.Create(firstWedding, "Tiệc ở quê", DateTimeOffset.UtcNow);
        var other = WeddingReception.Create(otherWedding, "Tiệc ở quê", DateTimeOffset.UtcNow);
        db.AddRange(groom, other); await db.SaveChangesAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Add(WeddingReception.Create(firstWedding, "Tiệc bạn bè", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            db.Add(new ReceptionInvitationDesign { WeddingId = firstWedding, ReceptionId = other.Id });
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Set<WeddingReception>().CountAsync());
        // Duplicate names within the same wedding are allowed in A+, while blank names violate ck_reception_name.
        db.Add(WeddingReception.Create(firstWedding, "Tiệc ở quê", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        Assert.Equal(3, await db.Set<WeddingReception>().CountAsync());
        await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE inviteme.wedding_receptions SET \"Name\" = '   ' WHERE \"Id\" = {groom.Id}"));
        db.ChangeTracker.Clear();
        var guest = new ReceptionInvitation { Id = Guid.NewGuid(), WeddingId = firstWedding, PartyName = "Foreign reception", AdditionalGuestLimitOverride = 1 };
        db.Add(guest); db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue = other.Id;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Set<ReceptionInvitation>().ToListAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ReceptionConcurrencyAndRetainedEvidenceAreIndependentOfLiveParent() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        var owner = Guid.NewGuid(); var wedding = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.users(id,email,full_name) VALUES ({owner},'concurrency@example.test','Owner');
            INSERT INTO inviteme.weddings(id,owner_user_id,title,slug) VALUES ({wedding},{owner},'Reception','reception');
            """);
        var reception = WeddingReception.Create(wedding, "Tiệc chung", DateTimeOffset.UtcNow);
        db.Add(reception); await db.SaveChangesAsync();
        await using var concurrent = new InviteMeDbContext(new DbContextOptionsBuilder<InviteMeDbContext>().UseNpgsql(db.Database.GetConnectionString()).Options);
        var stale = await concurrent.Set<WeddingReception>().SingleAsync();
        reception.Configure(null, null, "UTC", "Updated", null, null, 100, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        stale.Configure(null, null, "UTC", "Stale", null, null, 200, DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrent.SaveChangesAsync());
        var jobId = Guid.NewGuid();
        db.Add(new InvitationDeliveryConsumption { JobId = jobId, WeddingId = wedding, ReceptionId = reception.Id, Channel = "EMAIL", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        // Only the new empty foundation row is removed here, not the future production deletion workflow.
        db.Remove(reception); await db.SaveChangesAsync();
        Assert.Equal(jobId, (await db.Set<InvitationDeliveryConsumption>().SingleAsync()).JobId);
        Assert.True(await db.Weddings.AnyAsync(x => x.Id == wedding));
    });

    private static async Task<T> Scalar<T>(InviteMeDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync();
        await using var cmd = db.Database.GetDbConnection().CreateCommand(); cmd.CommandText = sql;
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
    private static async Task<Dictionary<string, string>> Keys(InviteMeDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = "SELECT c.conrelid::regclass::text || ':' || c.conname, pg_get_constraintdef(c.oid) FROM pg_constraint c JOIN pg_namespace n ON n.oid=c.connamespace WHERE n.nspname='inviteme' AND c.contype IN ('p','u','f','c')";
        await using var reader = await cmd.ExecuteReaderAsync(); var result = new Dictionary<string, string>();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0), reader.GetString(1));
        return result;
    }
}

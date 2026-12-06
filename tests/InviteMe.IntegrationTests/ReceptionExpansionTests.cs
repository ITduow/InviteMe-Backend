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
        await db.Database.MigrateAsync();
        // Later additive migrations may append nullable guest columns; the legacy data itself must be unchanged.
        Assert.Equal(before, await Scalar<string>(db, $"SELECT (to_jsonb(g)-'reception_id'-'thank_you_identity_id')::text FROM inviteme.planning_guests g WHERE \"Id\"='{guest}'"));
        Assert.True(await Scalar<bool>(db, $"SELECT thank_you_identity_id IS NULL FROM inviteme.planning_guests WHERE \"Id\"='{guest}'"));
        Assert.Equal(settings, await Scalar<string>(db, $"SELECT to_jsonb(s)::text FROM inviteme.wedding_settings s WHERE wedding_id='{wedding}'"));
        var afterKeys = await Keys(db);
        foreach (var (name, definition) in keys)
            if (name.EndsWith(":PK_planning_seating_plans", StringComparison.Ordinal)) Assert.Equal("PRIMARY KEY (\"Id\")", afterKeys[name]);
            else if (name.EndsWith(":ck_planning_rsvp_requests_reason", StringComparison.Ordinal))
                Assert.Equal(definition.Replace("'LOCKED'::character varying", "'LOCKED'::character varying, 'EXTRA_PEOPLE'::character varying", StringComparison.Ordinal), afterKeys[name]);
            else if (name.EndsWith(":ck_planning_rsvps_party_size", StringComparison.Ordinal))
                Assert.Equal(definition.Replace("(confirmed_party_size >= 0) AND (maybe_party_size = 0)", "(confirmed_party_size >= 0) AND (maybe_party_size >= 0)", StringComparison.Ordinal), afterKeys[name]);
            else Assert.Equal(definition, afterKeys[name]);
        Assert.Equal(0L, await db.Set<WeddingReception>().LongCountAsync()); // No implicit backfill.
        Assert.Null(db.Entry(await db.Set<PlanningGuest>().SingleAsync()).Property<Guid?>("ReceptionId").CurrentValue);
        // Simulate an old writer omitting reception_id after expansion.
        var next = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.planning_guests("Id","WeddingId","RecipientName","ExpectedPeople","Side","Group","Version")
            VALUES ({next},{wedding},'Old writer',2,'GROOM','OTHER',1);
            """);
        Assert.Equal(5, await db.Set<PlanningGuest>().SumAsync(x => x.ExpectedPeople));
        Assert.Equal(7, await Scalar<int>(db, $"SELECT \"Version\" FROM inviteme.planning_seating_plans WHERE \"WeddingId\"='{wedding}'"));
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
        var groom = WeddingReception.Create(firstWedding, WeddingReceptionType.GROOM, DateTimeOffset.UtcNow);
        var other = WeddingReception.Create(otherWedding, WeddingReceptionType.GROOM, DateTimeOffset.UtcNow);
        db.AddRange(groom, other); await db.SaveChangesAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Add(WeddingReception.Create(firstWedding, WeddingReceptionType.BRIDE, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            db.Add(new WeddingReceptionInvitation { WeddingId = firstWedding, ReceptionId = other.Id });
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Set<WeddingReception>().CountAsync());
        db.Add(WeddingReception.Create(firstWedding, WeddingReceptionType.GROOM, DateTimeOffset.UtcNow));
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(duplicate.InnerException).SqlState);
        db.ChangeTracker.Clear();
        var guest = new PlanningGuest { Id = Guid.NewGuid(), WeddingId = firstWedding, RecipientName = "Foreign reception", ExpectedPeople = 1 };
        db.Add(guest); db.Entry(guest).Property<Guid?>("ReceptionId").CurrentValue = other.Id;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Set<PlanningGuest>().ToListAsync());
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
        var reception = WeddingReception.Create(wedding, WeddingReceptionType.JOINT, DateTimeOffset.UtcNow);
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

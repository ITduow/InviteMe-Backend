using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

internal static class ReceptionFixture
{
    internal static Task WithApi(Func<InviteMeDbContext, DatabaseApiFactory, Task> action) =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = Api(db);
            await action(db, factory);
        });

    internal static DatabaseApiFactory Api(InviteMeDbContext db) => new(db.Database.GetConnectionString()!,
        additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

    internal static async Task<ReceptionRsvpPolicy> Add(InviteMeDbContext db, Wedding wedding,
        string checkIn = ReceptionRsvpPolicy.CheckInRequired, bool walkIns = false)
    {
        var reception = await Create(db, wedding.Id);
        var policy = new ReceptionRsvpPolicy { WeddingId = wedding.Id, ReceptionId = reception.Id };
        policy.Update(checkIn, walkIns);
        db.Add(policy);
        await db.SaveChangesAsync();
        return policy;
    }

    internal static async Task<WeddingReception> Create(InviteMeDbContext db, Guid weddingId,
        string timezone = "Asia/Ho_Chi_Minh", DateTimeOffset? deadline = null, bool openRsvp = true)
    {
        var wedding = await db.Weddings.FindAsync(weddingId) ?? throw new InvalidOperationException();
        var now = DateTimeOffset.UtcNow;
        var reception = WeddingReception.Create(wedding.Id, "Reception", now);
        var start = deadline?.AddDays(1) ?? now.AddDays(2);
        reception.Configure(start, start.AddHours(3), timezone, null, null, deadline, wedding.MaxCapacity, now);
        if (openRsvp) reception.ConfigureRsvp(now.AddMinutes(-5), deadline, false, now);
        db.Add(reception);
        await db.SaveChangesAsync();
        return reception;
    }

    internal static async Task<InviteMeDbContext> ForWedding(InviteMeDbContext setup, Guid weddingId, bool openRsvp = true)
    {
        var reception = await Create(setup, weddingId, openRsvp: openRsvp);
        return Scoped(setup, weddingId, reception.Id);
    }

    internal static InviteMeDbContext Scoped(InviteMeDbContext db, ReceptionRsvpPolicy policy) =>
        Scoped(db, policy.WeddingId, policy.ReceptionId);

    internal static InviteMeDbContext Scoped(InviteMeDbContext db, Guid weddingId, Guid receptionId)
    {
        var scope = new ReceptionExecutionContext(true);
        scope.Bind(weddingId, receptionId);
        return new InviteMeDbContext(new DbContextOptionsBuilder<InviteMeDbContext>()
            .UseNpgsql(db.Database.GetConnectionString()).Options, scope);
    }
}

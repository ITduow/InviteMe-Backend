using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class ReceptionGuestPersistence
{
    private const string Attending = "ATTENDING";

    public static IQueryable<PlanningGuest> Active(InviteMeDbContext db) => db.Set<PlanningGuest>().IgnoreQueryFilters()
        .Where(g => g.ArchivedAt == null && (EF.Property<Guid?>(g, "ReceptionId") == null ||
            db.Set<WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(g, "ReceptionId") &&
                r.WeddingId == g.WeddingId && r.Status == WeddingReceptionStatus.ACTIVE)));

    public static async Task RequireActive(InviteMeDbContext db, Guid weddingId, Guid? guestId, CancellationToken ct)
    {
        if (guestId.HasValue && !await Active(db).AnyAsync(g => g.WeddingId == weddingId && g.Id == guestId, ct))
            throw PlanningPersistence.Missing("GUEST_NOT_FOUND");
    }

    public static Task<int?> CapacityAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct) =>
        db.CurrentReceptionId is { } receptionId
            ? db.Set<WeddingReception>().Where(x => x.WeddingId == weddingId && x.Id == receptionId).Select(x => x.MaxCapacity).SingleAsync(ct)
            : db.Weddings.Where(x => x.Id == weddingId).Select(x => x.MaxCapacity).SingleAsync(ct);

    // Venue places committed by ATTENDING people plus un-RSVPed/MAYBE places already checked in under OPTIONAL.
    public static async Task<long> CommittedCountAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct, PlanningGroupKind[]? groups = null)
    {
        var attending = await (from p in db.Set<PlanningParticipant>()
                               join g in db.Set<PlanningGuest>() on p.GuestId equals g.Id
                               where g.WeddingId == weddingId && g.ArchivedAt == null && p.AttendanceStatus == Attending
                                     && (groups == null || g.Group.HasValue && groups.Contains(g.Group.Value))
                               select p).LongCountAsync(ct);
        var counterVerifiedExtra = await (from c in db.Set<PlanningCheckIn>()
                                          join g in db.Set<PlanningGuest>() on c.GuestId equals g.Id
                                          where c.WeddingId == weddingId && g.WeddingId == weddingId && g.ArchivedAt == null
                                                && (groups == null || g.Group.HasValue && groups.Contains(g.Group.Value))
                                          join p in db.Set<PlanningParticipant>() on c.ParticipantId equals (Guid?)p.Id into people
                                          from p in people.DefaultIfEmpty()
                                          where p == null || p.AttendanceStatus != Attending
                                          select c).LongCountAsync(ct);
        return attending + counterVerifiedExtra;
    }

    // Physical arrivals currently checked in for active guests of the current wedding / reception scope.
    public static Task<int> ArrivedCountAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct) =>
        (from c in db.Set<PlanningCheckIn>()
         join g in db.Set<PlanningGuest>() on c.GuestId equals g.Id
         where c.WeddingId == weddingId && g.WeddingId == weddingId && g.ArchivedAt == null
         select c).CountAsync(ct);
}

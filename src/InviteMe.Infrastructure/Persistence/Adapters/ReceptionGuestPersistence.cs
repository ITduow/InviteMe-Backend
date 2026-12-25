using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal sealed record HallUsage(int? Max, int Entered, int Kept);

internal static class ReceptionGuestPersistence
{
    private const string Attending = "ATTENDING";

    public static IQueryable<ReceptionInvitation> Active(InviteMeDbContext db) => db.Set<ReceptionInvitation>().IgnoreQueryFilters()
        .Where(g => g.ArchivedAt == null && (EF.Property<Guid?>(g, "ReceptionId") == null ||
            db.Set<WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(g, "ReceptionId") &&
                r.WeddingId == g.WeddingId && r.Status == WeddingReceptionStatus.ACTIVE)));

    public static IQueryable<ReceptionInvitation> ActiveOrFinalized(InviteMeDbContext db) => db.Set<ReceptionInvitation>().IgnoreQueryFilters()
        .Where(g => g.ArchivedAt == null && (EF.Property<Guid?>(g, "ReceptionId") == null ||
            db.Set<WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(g, "ReceptionId") &&
                r.WeddingId == g.WeddingId && (r.Status == WeddingReceptionStatus.ACTIVE || r.Status == WeddingReceptionStatus.FINALIZED))));

    public static async Task RequireActive(InviteMeDbContext db, Guid weddingId, Guid? guestId, CancellationToken ct)
    {
        if (guestId.HasValue && !await Active(db).AnyAsync(g => g.WeddingId == weddingId && g.Id == guestId, ct))
            throw PlanningPersistence.Missing("GUEST_NOT_FOUND");
    }

    public static async Task RequireActiveOrFinalized(InviteMeDbContext db, Guid weddingId, Guid? guestId, CancellationToken ct)
    {
        if (guestId.HasValue && !await ActiveOrFinalized(db).AnyAsync(g => g.WeddingId == weddingId && g.Id == guestId, ct))
            throw PlanningPersistence.Missing("GUEST_NOT_FOUND");
    }

    public static Task<int?> CapacityAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct) =>
        db.CurrentReceptionId is { } receptionId
            ? db.Set<WeddingReception>().Where(x => x.WeddingId == weddingId && x.Id == receptionId).Select(x => x.MaxCapacity).SingleAsync(ct)
            : db.Weddings.Where(x => x.Id == weddingId).Select(x => x.MaxCapacity).SingleAsync(ct);

    // Venue places committed by ATTENDING people plus un-RSVPed/MAYBE places already checked in under OPTIONAL.
    public static async Task<long> CommittedCountAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct, GuestGroupKind[]? groups = null)
    {
            var invitations = db.Set<ReceptionInvitation>().Where(g => g.WeddingId == weddingId && g.ArchivedAt == null &&
                (groups == null || g.Party!.Members.All(p => p.ArchivedAt != null || groups.Contains(p.Group))));
            var attendingPeople = from person in db.Set<Guest>()
                                  join invitation in invitations on person.ReceptionInvitationId equals (Guid?)invitation.Id
                                  where person.ArchivedAt == null && person.AttendanceStatus == Attending && person.SeatReleasedAt == null
                                  select person.Id;
            var extra = from checkIn in db.Set<GuestCheckIn>()
                        join invitation in invitations on checkIn.GuestId equals invitation.Id
                        where checkIn.PersonGuestId == null || !attendingPeople.Contains(checkIn.PersonGuestId.Value)
                        select checkIn.Id;
            return await attendingPeople.LongCountAsync(ct) + await extra.LongCountAsync(ct);
    }

    // Entered: people inside now, including groups let in by the older two-step desk and exception entries.
    // Kept: those people plus confirmed guests still expected. Max is null when the reception has no capacity.
    public static async Task<HallUsage> HallUsageAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var letIn = await db.Set<ReceptionArrivalRecord>()
            .Where(a => a.WeddingId == weddingId && a.DeletedAt == null &&
                (a.Status == ReceptionArrivalRecord.WalkInAdmitted || a.Status == ReceptionArrivalRecord.ExceptionEntry))
            .SumAsync(a => a.PeopleCount, ct);
        return new(await CapacityAsync(db, weddingId, ct), await ArrivedCountAsync(db, weddingId, ct) + letIn,
            (int)await CommittedCountAsync(db, weddingId, ct) + letIn);
    }

    // Physical arrivals currently checked in for active guests of the current wedding / reception scope.
    public static Task<int> ArrivedCountAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct) =>
        (from c in db.Set<GuestCheckIn>()
         join g in db.Set<ReceptionInvitation>() on c.GuestId equals g.Id
         where c.WeddingId == weddingId && g.WeddingId == weddingId && g.ArchivedAt == null
         select c).CountAsync(ct);
}

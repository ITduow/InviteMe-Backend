using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class ReceptionGuestPersistence
{
    public static IQueryable<PlanningGuest> Active(InviteMeDbContext db) => db.Set<PlanningGuest>().IgnoreQueryFilters()
        .Where(g => g.ArchivedAt == null && (EF.Property<Guid?>(g, "ReceptionId") == null ||
            db.Set<WeddingReception>().Any(r => r.Id == EF.Property<Guid?>(g, "ReceptionId") &&
                r.WeddingId == g.WeddingId && r.Status == WeddingReceptionStatus.ACTIVE)));

    public static async Task RequireActive(InviteMeDbContext db, Guid weddingId, Guid? guestId, CancellationToken ct)
    {
        if (guestId.HasValue && !await Active(db).AnyAsync(g => g.WeddingId == weddingId && g.Id == guestId, ct))
            throw PlanningPersistence.Missing("GUEST_NOT_FOUND");
    }
}

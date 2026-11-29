using InviteMe.Domain.Invitations;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class ReceptionInvitationPersistence
{
    // Callers hold the Wedding lock before creating or changing this side-by-side aggregate.
    public static async Task<WeddingReceptionInvitation?> Find(InviteMeDbContext db, Guid weddingId, CancellationToken ct, bool tracking = false) =>
        await (tracking ? db.Set<WeddingReceptionInvitation>() : db.Set<WeddingReceptionInvitation>().AsNoTracking()).SingleOrDefaultAsync(x =>
            x.WeddingId == weddingId && x.ReceptionId == db.CurrentReceptionId, ct);

    public static async Task<WeddingReceptionInvitation> GetOrCreate(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var receptionId = db.CurrentReceptionId ?? throw new InvalidOperationException("A reception scope is required.");
        var row = await Find(db, weddingId, ct, tracking: true);
        if (row is null)
        {
            row = new() { WeddingId = weddingId, ReceptionId = receptionId };
            db.Add(row);
        }
        return row;
    }
}

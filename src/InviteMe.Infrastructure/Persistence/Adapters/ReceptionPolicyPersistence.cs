using InviteMe.Application.Features.Guests.Access;
using InviteMe.Domain.Rsvps;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class ReceptionPolicyPersistence
{
    public static async Task<ReceptionPolicyDto> Read(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId is { } receptionId)
        {
            var policy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
            return new(policy?.RsvpCheckInPolicy ?? PlanningRsvpSettings.CheckInRequired, policy?.AllowWalkIns ?? false);
        }
        var legacy = await db.Set<PlanningRsvpSettings>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId, ct);
        return new(legacy?.RsvpCheckInPolicy ?? PlanningRsvpSettings.CheckInRequired, legacy?.AllowWalkIns ?? false);
    }

    public static async Task Lock(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        if (db.CurrentReceptionId is not { } receptionId) return;
        var policy = await db.Set<ReceptionRsvpPolicy>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
        if (policy is null) { policy = new() { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
        policy.LockCheckInPolicy();
    }
}

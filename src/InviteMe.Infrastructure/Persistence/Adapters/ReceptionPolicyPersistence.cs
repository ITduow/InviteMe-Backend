using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Domain.Rsvps;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

internal static class ReceptionPolicyPersistence
{
    public static async Task<ReceptionPolicyDto> Read(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var receptionId = RequireReception(db);
        var policy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
        return new(policy?.RsvpCheckInPolicy ?? ReceptionRsvpPolicy.CheckInRequired, policy?.AllowWalkIns ?? false);
    }

    public static Guid RequireReception(InviteMeDbContext db) => db.CurrentReceptionId
        ?? throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_SCOPE_REQUIRED", "Vui lòng chọn buổi tiệc.");

    public static async Task Lock(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var receptionId = RequireReception(db);
        var policy = await db.Set<ReceptionRsvpPolicy>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.ReceptionId == receptionId, ct);
        if (policy is null) { policy = new() { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
        policy.LockCheckInPolicy();
    }
}

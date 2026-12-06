using InviteMe.Application.Common.Errors;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

// Writers must hold the wedding row lock before checking and allocating places.
internal static class GuestCapacity
{
    internal static async Task<Dictionary<Guid, int>> Allocations(InviteMeDbContext db, Guid weddingId,
        CancellationToken ct, bool weddingWide = false, bool includeArchived = false)
    {
        var guests = db.Set<PlanningGuest>().IgnoreQueryFilters().Where(g => g.WeddingId == weddingId);
        if (!weddingWide) guests = guests.Where(g => EF.Property<Guid?>(g, "ReceptionId") == db.CurrentReceptionId);
        if (!includeArchived) guests = guests.Where(g => g.ArchivedAt == null);
        var rows = await guests.Select(g => new
        {
            g.Id, g.ExpectedPeople,
            Attending = db.Set<PlanningParticipant>().IgnoreQueryFilters().Count(p => p.GuestId == g.Id && p.AttendanceStatus == "ATTENDING"),
            ExtraCheckIns = db.Set<PlanningCheckIn>().IgnoreQueryFilters().Count(c => c.GuestId == g.Id &&
                (c.ParticipantId == null || !db.Set<PlanningParticipant>().IgnoreQueryFilters().Any(p => p.Id == c.ParticipantId && p.AttendanceStatus == "ATTENDING"))),
            Confirmed = db.Set<PlanningRsvp>().IgnoreQueryFilters().Where(r => r.GuestId == g.Id).Select(r => (int?)r.ConfirmedPartySize).FirstOrDefault() ?? 0
        }).ToListAsync(ct);
        return rows.ToDictionary(g => g.Id, g => Math.Max(g.ExpectedPeople, Math.Max(g.Confirmed, g.Attending + g.ExtraCheckIns)));
    }

    internal static async Task<int?> Limit(InviteMeDbContext db, Guid weddingId, CancellationToken ct) =>
        db.CurrentReceptionId is { } receptionId
            ? await db.Set<WeddingReception>().Where(r => r.WeddingId == weddingId && r.Id == receptionId).Select(r => r.MaxCapacity).SingleAsync(ct)
            : await db.Weddings.Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleAsync(ct);

    internal static async Task<int?> Remaining(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var limit = await Limit(db, weddingId, ct);
        return limit is null ? null : limit - (await Allocations(db, weddingId, ct)).Values.Sum();
    }

    internal static async Task<Dictionary<Guid, int?>> RemainingByReceptionAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var receptions = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == WeddingReceptionStatus.ACTIVE)
            .Select(r => new { r.Id, r.MaxCapacity })
            .ToListAsync(ct);
        var guests = await db.Set<PlanningGuest>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") != null)
            .Select(g => new
            {
                g.Id,
                ReceptionId = EF.Property<Guid?>(g, "ReceptionId")!.Value,
                g.ExpectedPeople,
                Attending = db.Set<PlanningParticipant>().IgnoreQueryFilters().Count(p => p.GuestId == g.Id && p.AttendanceStatus == "ATTENDING"),
                ExtraCheckIns = db.Set<PlanningCheckIn>().IgnoreQueryFilters().Count(c => c.GuestId == g.Id &&
                    (c.ParticipantId == null || !db.Set<PlanningParticipant>().IgnoreQueryFilters().Any(p => p.Id == c.ParticipantId && p.AttendanceStatus == "ATTENDING"))),
                Confirmed = db.Set<PlanningRsvp>().IgnoreQueryFilters().Where(r => r.GuestId == g.Id).Select(r => (int?)r.ConfirmedPartySize).FirstOrDefault() ?? 0
            }).ToListAsync(ct);
        var usedByReception = guests.GroupBy(x => x.ReceptionId)
            .ToDictionary(grp => grp.Key, grp => grp.Sum(g => Math.Max(g.ExpectedPeople, Math.Max(g.Confirmed, g.Attending + g.ExtraCheckIns))));
        return receptions.ToDictionary(r => r.Id, r => r.MaxCapacity is { } max ? (int?)(max - usedByReception.GetValueOrDefault(r.Id)) : null);
    }

    internal static async Task RequireForReceptionsAsync(InviteMeDbContext db, Guid weddingId,
        IReadOnlyDictionary<Guid, int> deltasByReception, CancellationToken ct)
    {
        if (deltasByReception.Values.All(d => d <= 0)) return;
        var remainingByReception = await RemainingByReceptionAsync(db, weddingId, ct);
        var limits = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == WeddingReceptionStatus.ACTIVE)
            .ToDictionaryAsync(r => r.Id, r => r.MaxCapacity ?? 0, ct);
        foreach (var (receptionId, delta) in deltasByReception)
        {
            if (delta <= 0) continue;
            if (!remainingByReception.TryGetValue(receptionId, out var remaining)) continue;
            if (remaining is { } available && delta > available)
            {
                var limit = limits.GetValueOrDefault(receptionId);
                throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_EXCEEDED",
                    $"Tiệc không đủ sức chứa: còn {Math.Max(0, available)} suất, cần thêm {delta} suất, vượt {delta - available} suất. Vui lòng giảm số suất hoặc tăng sức chứa tiệc.")
                { Extensions = new Dictionary<string, object?> { ["feature"] = "receptionCapacity", ["receptionId"] = receptionId, ["limit"] = limit, ["used"] = limit - available, ["requested"] = delta } };
            }
        }
    }

    internal static async Task Require(InviteMeDbContext db, Guid weddingId, int delta, CancellationToken ct)
    {
        if (delta <= 0) return;
        var remaining = await Remaining(db, weddingId, ct);
        if (remaining is { } available && delta > available)
        {
            var limit = await Limit(db, weddingId, ct) ?? 0;
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_EXCEEDED",
                $"Tiệc không đủ sức chứa: còn {Math.Max(0, available)} suất, cần thêm {delta} suất, vượt {delta - available} suất. Vui lòng giảm số suất hoặc tăng sức chứa tiệc.")
            { Extensions = new Dictionary<string, object?> { ["feature"] = "receptionCapacity", ["limit"] = limit, ["used"] = limit - available, ["requested"] = delta } };
        }
    }
}

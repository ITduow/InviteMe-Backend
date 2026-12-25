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
        CancellationToken ct, bool weddingWide = false, bool includeArchived = false, bool excludeReleased = false)
    {
        var guests = db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.WeddingId == weddingId);
        if (!weddingWide) guests = guests.Where(g => EF.Property<Guid?>(g, "ReceptionId") == db.CurrentReceptionId);
        if (!includeArchived) guests = guests.Where(g => g.ArchivedAt == null);
        var addedAtCounter = AddedWhileReceiving(db, weddingId);
        var rows = await guests.Select(g => new { g.Id, Allocated = db.Set<Guest>()
            .Count(p => p.ReceptionInvitationId == g.Id && p.ArchivedAt == null && (!excludeReleased || p.SeatReleasedAt == null)
                && !addedAtCounter.Contains(p.Id)) }).ToListAsync(ct);
        return rows.ToDictionary(g => g.Id, g => g.Allocated);
    }

    // People the counter added after the reception started use the hall, not the invited places or the plan.
    // Anyone added earlier still counts, otherwise the walk-in form would be a way around the plan.
    internal static IQueryable<Guid> AddedWhileReceiving(InviteMeDbContext db, Guid weddingId) =>
        from checkIn in db.Set<GuestCheckIn>().IgnoreQueryFilters()
        join reception in db.Set<WeddingReception>() on EF.Property<Guid?>(checkIn, "ReceptionId") equals (Guid?)reception.Id
        where checkIn.WeddingId == weddingId && checkIn.PersonGuestId != null &&
            (checkIn.Kind == CheckInKind.WalkIn || checkIn.Kind == CheckInKind.InvitedCompanion) &&
            checkIn.CheckedInAt >= reception.ReceptionStartedAt
        select checkIn.PersonGuestId!.Value;

    internal static async Task<int?> Limit(InviteMeDbContext db, Guid weddingId, CancellationToken ct) =>
        db.CurrentReceptionId is { } receptionId
            ? await db.Set<WeddingReception>().Where(r => r.WeddingId == weddingId && r.Id == receptionId).Select(r => r.MaxCapacity).SingleAsync(ct)
            : await db.Weddings.Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleAsync(ct);

    // Room in the hall: people the counter settled as absent no longer take a place. The plan quota still counts them.
    internal static async Task<int?> Remaining(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var limit = await Limit(db, weddingId, ct);
        return limit is null ? null : limit - (await Allocations(db, weddingId, ct, excludeReleased: true)).Values.Sum();
    }

    internal static async Task<Dictionary<Guid, int?>> RemainingByReceptionAsync(InviteMeDbContext db, Guid weddingId, CancellationToken ct)
    {
        var receptions = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == WeddingReceptionStatus.ACTIVE)
            .Select(r => new { r.Id, r.MaxCapacity })
            .ToListAsync(ct);
        var addedAtCounter = AddedWhileReceiving(db, weddingId);
        var guests = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") != null)
            .Select(g => new
            {
                g.Id,
                ReceptionId = EF.Property<Guid?>(g, "ReceptionId")!.Value,
                Allocated = db.Set<Guest>().Count(p => p.ReceptionInvitationId == g.Id && p.ArchivedAt == null && p.SeatReleasedAt == null
                    && !addedAtCounter.Contains(p.Id))
            }).ToListAsync(ct);
        var usedByReception = guests.GroupBy(x => x.ReceptionId)
            .ToDictionary(grp => grp.Key, grp => grp.Sum(g => g.Allocated));
        return receptions.ToDictionary(r => r.Id, r => r.MaxCapacity is { } max ? (int?)(max - usedByReception.GetValueOrDefault(r.Id)) : null);
    }

    internal static async Task RequireForReceptionsAsync(InviteMeDbContext db, Guid weddingId,
        IReadOnlyDictionary<Guid, int> deltasByReception, CancellationToken ct, bool distinguishWeddingCapacity = false)
    {
        if (deltasByReception.Values.All(d => d <= 0)) return;
        var weddingMaxCapacity = await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleOrDefaultAsync(ct);
        var receptionMeta = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status == WeddingReceptionStatus.ACTIVE)
            .Select(r => new { r.Id, r.Name, r.MaxCapacity, r.IsLegacy })
            .ToDictionaryAsync(r => r.Id, ct);
        var existingByReception = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") != null)
            .GroupBy(g => EF.Property<Guid?>(g, "ReceptionId")!.Value)
            .Select(grp => new { ReceptionId = grp.Key, Count = grp.Count() })
            .ToDictionaryAsync(x => x.ReceptionId, x => x.Count, ct);
        var remainingByReception = await RemainingByReceptionAsync(db, weddingId, ct);
        foreach (var (receptionId, delta) in deltasByReception)
        {
            if (delta <= 0) continue;
            if (receptionMeta.TryGetValue(receptionId, out var meta) &&
                meta.MaxCapacity is null && weddingMaxCapacity is null && !meta.IsLegacy &&
                existingByReception.GetValueOrDefault(receptionId) == 0)
            {
                throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_REQUIRED",
                    $"Vui lòng thiết lập sức chứa hợp lệ cho \"{meta.Name}\" trước khi phân bổ khách mời mới.")
                { Extensions = new Dictionary<string, object?> { ["receptionId"] = receptionId } };
            }
            if (!remainingByReception.TryGetValue(receptionId, out var remaining)) continue;
            if (remaining is { } available && delta > available)
            {
                var limit = receptionMeta.TryGetValue(receptionId, out var rec) ? (rec.MaxCapacity ?? 0) : 0;
                throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_EXCEEDED",
                    $"Tiệc không đủ sức chứa: còn {Math.Max(0, available)} suất, cần thêm {delta} suất, vượt {delta - available} suất. Vui lòng giảm số suất hoặc tăng sức chứa tiệc.")
                { Extensions = new Dictionary<string, object?> { ["feature"] = "receptionCapacity", ["receptionId"] = receptionId, ["limit"] = limit, ["used"] = limit - available, ["requested"] = delta } };
            }
        }
        var totalDelta = deltasByReception.Values.Where(d => d > 0).Sum();
        await RequireWeddingCapacityAsync(db, weddingId, totalDelta, ct, distinguishWeddingCapacity);
    }

    internal static async Task Require(InviteMeDbContext db, Guid weddingId, int delta, CancellationToken ct, bool distinguishWeddingCapacity = false)
    {
        if (delta <= 0) return;
        if (db.CurrentReceptionId is { } receptionId)
        {
            var weddingMaxCapacity = await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleOrDefaultAsync(ct);
            var rec = await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => r.WeddingId == weddingId && r.Id == receptionId)
                .Select(r => new { r.Name, r.MaxCapacity, r.IsLegacy })
                .SingleOrDefaultAsync(ct);
            if (rec is not null && rec.MaxCapacity is null && weddingMaxCapacity is null && !rec.IsLegacy)
            {
                var hasExisting = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    .AnyAsync(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId, ct);
                if (!hasExisting)
                {
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_REQUIRED",
                        $"Vui lòng thiết lập sức chứa hợp lệ cho \"{rec.Name}\" trước khi phân bổ khách mời mới.")
                    { Extensions = new Dictionary<string, object?> { ["receptionId"] = receptionId } };
                }
            }
        }
        var remaining = await Remaining(db, weddingId, ct);
        if (remaining is { } available && delta > available)
        {
            var limit = await Limit(db, weddingId, ct) ?? 0;
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_EXCEEDED",
                $"Tiệc không đủ sức chứa: còn {Math.Max(0, available)} suất, cần thêm {delta} suất, vượt {delta - available} suất. Vui lòng giảm số suất hoặc tăng sức chứa tiệc.")
            { Extensions = new Dictionary<string, object?> { ["feature"] = "receptionCapacity", ["limit"] = limit, ["used"] = limit - available, ["requested"] = delta } };
        }
        if (db.CurrentReceptionId.HasValue)
            await RequireWeddingCapacityAsync(db, weddingId, delta, ct, distinguishWeddingCapacity);
    }

    private static async Task RequireWeddingCapacityAsync(InviteMeDbContext db, Guid weddingId, int delta, CancellationToken ct, bool distinguishWeddingCapacity)
    {
        if (delta <= 0) return;
        var weddingLimit = await db.Weddings.Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleAsync(ct);
        if (weddingLimit is not { } max) return;
        var used = (await Allocations(db, weddingId, ct, weddingWide: true)).Values.Sum();
        var available = max - used;
        if (delta > available)
        {
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_EXCEEDED",
                $"Đám cưới không đủ sức chứa tổng: còn {Math.Max(0, available)} suất, cần thêm {delta} suất, vượt {delta - available} suất. Vui lòng giảm số suất hoặc tăng sức chứa đám cưới.")
            { Extensions = new Dictionary<string, object?> { ["feature"] = distinguishWeddingCapacity ? "weddingCapacity" : "receptionCapacity", ["limit"] = max, ["used"] = used, ["requested"] = delta } };
        }
    }
}

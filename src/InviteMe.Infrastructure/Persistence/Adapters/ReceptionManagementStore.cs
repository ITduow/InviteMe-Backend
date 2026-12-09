using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Audit;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class ReceptionManagementStore(InviteMeDbContext db, TimeProvider clock, IWeddingEntitlements entitlements) : IReceptionManagementStore
{
    public async Task<IReadOnlyList<ReceptionDto>> ListAsync(Guid weddingId, CancellationToken ct)
    {
        var common = await CommonDeadline(weddingId, ct);
        var rows = await db.Set<WeddingReception>().AsNoTracking().Where(x => x.WeddingId == weddingId).OrderBy(x => x.Type).ToListAsync(ct);
        var names = await FinalizerNames(rows, ct);
        return rows.Select(row => Dto(row, common, row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null)).ToArray();
    }
    public async Task<ReceptionDto?> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        var row = await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == receptionId, ct);
        if (row is null) return null;
        var names = await FinalizerNames([row], ct);
        return Dto(row, await CommonDeadline(weddingId, ct), row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null);
    }
    public async Task<ReceptionDto> CreateAsync(Guid weddingId, CreateReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actorId, ct);
        if (await db.Set<WeddingReception>().AnyAsync(x => x.WeddingId == weddingId && x.Type == input.Type, ct)) throw Duplicate();
        // The wedding row is locked above, so two requests cannot both pass the plan limit.
        await entitlements.RequireQuotaAsync(weddingId, PlanQuota.Receptions, 1, ct);
        await RequireCapacityWithinPlan(weddingId, input.MaxCapacity, ct);
        var row = WeddingReception.Create(weddingId, input.Type, clock.GetUtcNow());
        row.Configure(input.StartsAt, input.EndsAt, input.Timezone, input.VenueName, input.VenueAddress,
            input.RsvpDeadline, input.MaxCapacity, clock.GetUtcNow(), input.DefaultPartySlots, input.AllowExtraSlotRequests);
        ValidateDeadline(row, input.RsvpDeadline ?? await CommonDeadline(weddingId, ct), input.StartsAt);
        db.Add(row);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RECEPTION_CREATED", actorId));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { throw Duplicate(); }
        await tx.CommitAsync(ct);
        return Dto(row, await CommonDeadline(weddingId, ct));
    }
    public async Task<ReceptionDto> UpdateAsync(Guid weddingId, Guid receptionId, UpdateReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actorId, ct);
        var row = await db.Set<WeddingReception>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == receptionId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        if (row.Status == WeddingReceptionStatus.FINALIZED)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_FINALIZED", "Tiệc đã kết thúc; không thể chỉnh sửa cài đặt.");
        if (row.Status != WeddingReceptionStatus.ACTIVE)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_DELETING", "Reception is being deleted.");
        if (row.Version != input.ExpectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_CONCURRENCY_CONFLICT", "Reception changed. Reload before saving.");
        await RequireCapacityWithinPlan(weddingId, input.MaxCapacity, ct);
        ValidateDeadline(row, input.RsvpDeadline ?? await CommonDeadline(weddingId, ct), input.StartsAt);
        var guests = await GuestCapacity.Allocations(db, weddingId, ct, weddingWide: true);
        var receptionGuestIds = await db.Set<InviteMe.Domain.Guests.ReceptionInvitation>().IgnoreQueryFilters()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId)
            .Select(g => g.Id).ToListAsync(ct);
        var allocated = receptionGuestIds.Sum(id => guests[id]);
        if (input.MaxCapacity is { } limit && limit < allocated)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "CAPACITY_BELOW_ALLOCATED",
                $"Không thể giảm sức chứa xuống {limit} vì tiệc hiện có {allocated} suất đã phân bổ. Vui lòng điều chỉnh danh sách khách trước khi giảm sức chứa.");
        row.Configure(input.StartsAt, input.EndsAt, input.Timezone, input.VenueName, input.VenueAddress,
            input.RsvpDeadline, input.MaxCapacity, clock.GetUtcNow(), input.DefaultPartySlots, input.AllowExtraSlotRequests);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RECEPTION_UPDATED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(row, await CommonDeadline(weddingId, ct));
    }
    public async Task<ReceptionDto> SetRsvpAsync(Guid weddingId, Guid receptionId, SetReceptionRsvp input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actorId, ct);
        var row = await db.Set<WeddingReception>().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Không tìm thấy tiệc.");
        if (row.Status == WeddingReceptionStatus.FINALIZED)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_FINALIZED", "Tiệc đã kết thúc; không thể thay đổi cài đặt RSVP.");
        if (row.Version != input.ExpectedVersion) throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_CONCURRENCY_CONFLICT", "Cài đặt tiệc đã thay đổi. Hãy tải lại trước khi lưu.");
        try { row.ConfigureRsvp(input.OpensAt, input.Deadline, input.Locked, clock.GetUtcNow(), await CommonDeadline(weddingId, ct)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        { throw new ApplicationProblemException(ProblemKind.BusinessRule, "RSVP_WINDOW_INVALID", ex.Message); }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RSVP_WINDOW_UPDATED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(row, await CommonDeadline(weddingId, ct));
    }
    private async Task RequireCapacityWithinPlan(Guid weddingId, int? requested, CancellationToken ct)
    {
        if (requested is not { } capacity) return;
        var plan = await entitlements.GetAsync(weddingId, ct);
        if (plan.Limits.GuestPlaces is not { } limit || capacity <= limit) return;
        var plans = await entitlements.PlansAsync(ct);
        var currentPrice = plans.FirstOrDefault(p => p.Code == plan.PlanCode)?.Price;
        var required = PlanRules.RequiredPlan(plans, l => l.GuestPlaces is null || l.GuestPlaces >= capacity, currentPrice);
        throw PlanRules.Limit(PlanRules.Name(PlanQuota.GuestPlaces), limit, plan.Usage.GuestPlaces, capacity, required,
            $"Gói hiện tại giới hạn {limit} suất. Nâng cấp gói để đặt sức chứa {capacity} người.");
    }
    private async Task LockWedding(Guid weddingId, Guid actorId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        if (wedding.OwnerUserId != actorId) throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the owner can manage receptions.");
        if (!wedding.CanEdit) throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding cannot be edited.");
    }
    private static ApplicationProblemException Duplicate() => new(ProblemKind.Conflict, "RECEPTION_TYPE_EXISTS", "This reception type already exists.");
    private Task<DateTimeOffset?> CommonDeadline(Guid weddingId, CancellationToken ct) => db.WeddingSettings.AsNoTracking().Where(s => s.WeddingId == weddingId).Select(s => s.RsvpDeadline).SingleOrDefaultAsync(ct);
    private static void ValidateDeadline(WeddingReception row, DateTimeOffset? deadline, DateTimeOffset? startsAt)
    {
        if (deadline is not null && (deadline <= row.RsvpOpensAt || deadline > startsAt))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RSVP_WINDOW_INVALID", "Hạn RSVP phải sau giờ mở và trước hoặc bằng giờ bắt đầu tiệc. Hãy chỉnh hạn chung hoặc đặt hạn riêng cho tiệc này.");
    }
    private async Task<Dictionary<Guid, string>> FinalizerNames(IEnumerable<WeddingReception> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.FinalizedBy).Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();
        if (ids.Length == 0) return [];
        return await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.FullName) ? (u.Email ?? "") : u.FullName, ct);
    }

    private ReceptionDto Dto(WeddingReception row, DateTimeOffset? common, string? finalizedByName = null) => new(row.Id, row.WeddingId, row.Type, row.Status,
        row.StartsAt, row.EndsAt, row.Timezone, row.VenueName, row.VenueAddress, row.RsvpDeadline ?? common, row.MaxCapacity, row.Version, row.DefaultPartySlots, row.AllowExtraSlotRequests, row.RsvpOpensAt, row.RsvpLocked, row.RsvpPhase(clock.GetUtcNow(), common), row.RsvpDeadline, common, row.RsvpDeadline is null,
        row.FinalizedAt, row.FinalizedBy, finalizedByName);
}

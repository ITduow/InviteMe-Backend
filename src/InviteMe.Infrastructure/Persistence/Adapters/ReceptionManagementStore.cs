using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class ReceptionManagementStore(InviteMeDbContext db, TimeProvider clock, IWeddingEntitlements entitlements) : IReceptionManagementStore
{
    public async Task<IReadOnlyList<ReceptionDto>> ListAsync(Guid weddingId, CancellationToken ct)
    {
        var common = await CommonDeadline(weddingId, ct);
        var weddingMaxCapacity = await WeddingMaxCapacity(weddingId, ct);
        var rows = await db.Set<WeddingReception>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .OrderBy(x => x.StartsAt == null).ThenBy(x => x.StartsAt).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var names = await FinalizerNames(rows, ct);
        return rows.Select(row => Dto(row, common, weddingMaxCapacity, row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null)).ToArray();
    }
    public async Task<ReceptionDto?> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        var row = await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == receptionId, ct);
        if (row is null) return null;
        var names = await FinalizerNames([row], ct);
        return Dto(row, await CommonDeadline(weddingId, ct), await WeddingMaxCapacity(weddingId, ct), row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null);
    }
    public async Task<ReceptionDto> CreateAsync(Guid weddingId, CreateReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, actorId, ct);
        // The wedding row is locked above, so two concurrent requests cannot both pass the plan limit.
        await entitlements.RequireQuotaAsync(weddingId, PlanQuota.Receptions, 1, ct);
        await RequireCapacityWithinPlan(weddingId, input.MaxCapacity, ct);
        var now = clock.GetUtcNow();
        var row = WeddingReception.Create(weddingId, input.Name, now);
        row.Configure(input.StartsAt, input.EndsAt, input.Timezone, input.VenueName, input.VenueAddress,
            input.RsvpDeadline, input.MaxCapacity, now, input.DefaultPartySlots, input.AllowExtraSlotRequests ?? true,
            name: input.Name,
            invitationTitle: input.InvitationTitle, updateInvitationTitle: true,
            welcomeAt: input.WelcomeAt, updateWelcomeAt: true,
            mapUrl: input.MapUrl, updateMapUrl: true);
        ValidateDeadline(row, input.RsvpDeadline ?? await CommonDeadline(weddingId, ct), input.StartsAt);
        db.Add(row);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RECEPTION_CREATED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(row, await CommonDeadline(weddingId, ct), wedding.MaxCapacity);
    }
    public async Task<ReceptionUpdateImpactDto> PreviewUpdateImpactAsync(Guid weddingId, Guid receptionId, UpdateReception input, CancellationToken ct)
    {
        var row = await db.Set<WeddingReception>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == receptionId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        return await ComputeUpdateImpactAsync(weddingId, row, input, ct);
    }

    public async Task<ReceptionDto> UpdateAsync(Guid weddingId, Guid receptionId, UpdateReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, actorId, ct);
        var row = await db.Set<WeddingReception>().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == receptionId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Reception was not found.");
        if (row.Status == WeddingReceptionStatus.FINALIZED)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_FINALIZED", "Tiệc đã kết thúc; không thể chỉnh sửa cài đặt.");
        if (row.Status != WeddingReceptionStatus.ACTIVE)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_DELETING", "Reception is being deleted.");
        if (row.Version != input.ExpectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_CONCURRENCY_CONFLICT", "Reception changed. Reload before saving.");
        if (input.ConfirmInvitationImpact == false)
        {
            var impact = await ComputeUpdateImpactAsync(weddingId, row, input, ct);
            if (impact.RequiresConfirmation)
            {
                throw new ApplicationProblemException(
                    ProblemKind.Conflict,
                    "RECEPTION_UPDATE_IMPACT_CONFIRMATION_REQUIRED",
                    "Thay đổi thông tin buổi tiệc ảnh hưởng tới thiệp đang hoạt động. Vui lòng xem trước và xác nhận tác động trước khi lưu.");
            }
        }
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
        if (allocated > 0 && input.MaxCapacity is null && row.MaxCapacity is not null && wedding.MaxCapacity is null && !row.IsLegacy)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_REQUIRED",
                "Không thể xóa sức chứa khi tiệc đã có khách được phân bổ.");
        row.Configure(input.StartsAt, input.EndsAt, input.Timezone, input.VenueName, input.VenueAddress,
            input.RsvpDeadline, input.MaxCapacity, clock.GetUtcNow(), input.DefaultPartySlots, input.AllowExtraSlotRequests ?? row.AllowExtraSlotRequests,
            name: input.Name,
            invitationTitle: input.InvitationTitle, updateInvitationTitle: true,
            welcomeAt: input.WelcomeAt, updateWelcomeAt: true,
            mapUrl: input.MapUrl, updateMapUrl: true);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RECEPTION_UPDATED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(row, await CommonDeadline(weddingId, ct), wedding.MaxCapacity);
    }
    public async Task<ReceptionDto> StartAsync(Guid weddingId, Guid receptionId, StartReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, actorId, ct);
        using var scope = db.ReceptionContext is { Enabled: true } execution ? execution.EnterReadScope(weddingId, receptionId) : null;
        var reception = await db.Set<WeddingReception>().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct)
            ?? throw PlanningPersistence.Missing("RECEPTION_NOT_FOUND");
        var now = clock.GetUtcNow();
        if (reception.Status != WeddingReceptionStatus.ACTIVE || reception.EndsAt <= now)
            throw PlanningPersistence.Rule("RECEPTION_CLOSED", "Tiệc đã kết thúc hoặc không còn hoạt động.");
        if (reception.ReceptionStartedAt is null)
        {
            PlanningPersistence.Version(reception.Version, input.ExpectedVersion);
            if (input.EnableWalkIns)
            {
                var policy = await db.Set<InviteMe.Domain.Rsvps.ReceptionRsvpPolicy>().SingleOrDefaultAsync(p => p.WeddingId == weddingId && p.ReceptionId == receptionId, ct);
                if (policy is null) { policy = new() { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
                if (!policy.AllowWalkIns && policy.CheckInPolicyLocked)
                    throw PlanningPersistence.Rule("CHECKIN_POLICY_LOCKED", "Chính sách tiếp nhận đã khóa. Có thể bắt đầu đón khách với chính sách hiện tại.");
                if (!policy.AllowWalkIns) policy.Update(policy.PlusOneLimit, policy.RsvpCheckInPolicy, true);
            }
            reception.StartReception(now);
            var reserveTables = await db.Set<InviteMe.Domain.Seating.SeatingTable>().IgnoreQueryFilters()
                .Where(t => t.WeddingId == weddingId && EF.Property<Guid?>(t, "ReceptionId") == receptionId && t.IsReserve && t.ReserveOpenedAt == null)
                .ToListAsync(ct);
            foreach (var table in reserveTables)
            {
                table.ReserveOpenedAt = now;
                db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "seating_tables", table.Id, "RESERVE_TABLE_OPENED", actorId));
            }
            if (reserveTables.Count > 0)
            {
                var plan = await db.Set<InviteMe.Domain.Seating.SeatingPlan>().IgnoreQueryFilters()
                    .SingleAsync(p => p.WeddingId == weddingId && EF.Property<Guid?>(p, "ReceptionId") == receptionId, ct);
                plan.Version++;
            }
            db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", receptionId, "RECEPTION_STARTED", actorId));
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Dto(reception, await CommonDeadline(weddingId, ct), wedding.MaxCapacity);
    }
    public async Task<ReceptionDto> SetRsvpAsync(Guid weddingId, Guid receptionId, SetReceptionRsvp input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wedding = await LockWedding(weddingId, actorId, ct);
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
        return Dto(row, await CommonDeadline(weddingId, ct), wedding.MaxCapacity);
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
    private async Task<Wedding> LockWedding(Guid weddingId, Guid actorId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        if (wedding.OwnerUserId != actorId) throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the owner can manage receptions.");
        if (!wedding.CanEdit) throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding cannot be edited.");
        return wedding;
    }
    private Task<DateTimeOffset?> CommonDeadline(Guid weddingId, CancellationToken ct) => db.WeddingSettings.AsNoTracking().Where(s => s.WeddingId == weddingId).Select(s => s.RsvpDeadline).SingleOrDefaultAsync(ct);
    private Task<int?> WeddingMaxCapacity(Guid weddingId, CancellationToken ct) => db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleOrDefaultAsync(ct);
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

    public async Task<WeddingOperationalOverviewDto> GetOverviewMetricsAsync(
        Guid weddingId,
        Guid actorId,
        IWeddingAccessReader accessReader,
        CancellationToken ct)
    {
        var baseAccess = await accessReader.FindAsync(weddingId, actorId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Access denied.");
        var isOwner = baseAccess.IsOwner(actorId);
        var weddingMaxCapacity = await WeddingMaxCapacity(weddingId, ct);

        var allReceptions = await db.Set<WeddingReception>().AsNoTracking()
            .Where(r => r.WeddingId == weddingId && r.Status != WeddingReceptionStatus.DELETING)
            .OrderBy(r => r.StartsAt == null).ThenBy(r => r.StartsAt).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .ToListAsync(ct);

        var viewableReceptions = baseAccess.ReceptionIds is null
            ? allReceptions
            : allReceptions.Where(r => baseAccess.AllowsReception(r.Id)).ToList();

        var viewableIds = viewableReceptions.Select(r => r.Id).ToArray();
        var invitations = viewableIds.Length == 0
            ? []
            : await (from inv in db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                     join party in db.Set<Party>().AsNoTracking() on inv.PartyId equals party.Id
                     where inv.WeddingId == weddingId && inv.ArchivedAt == null && party.ArchivedAt == null &&
                           EF.Property<Guid?>(inv, "ReceptionId") != null &&
                           viewableIds.Contains(EF.Property<Guid?>(inv, "ReceptionId")!.Value)
                     select new
                     {
                         inv.Id,
                         inv.PartyId,
                         PartyGroup = party.Group,
                         ReceptionId = EF.Property<Guid?>(inv, "ReceptionId")!.Value
                     }).ToListAsync(ct);

        var invIds = invitations.Select(i => i.Id).ToArray();
        var slots = invIds.Length == 0
            ? []
            : await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .Where(s => invIds.Contains(s.InvitationId) && s.ArchivedAt == null)
                .Select(s => new { s.InvitationId, s.GuestId, s.ParticipantId, s.FullName, s.AttendanceStatus })
                .ToListAsync(ct);
        var respondedInvIds = invIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.WeddingId == weddingId && invIds.Contains(r.GuestId))
                .Select(r => r.GuestId)
                .ToListAsync(ct)).ToHashSet();
        var checkInsByReception = viewableIds.Length == 0
            ? new Dictionary<Guid, int>()
            : await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == weddingId && EF.Property<Guid?>(c, "ReceptionId") != null &&
                            viewableIds.Contains(EF.Property<Guid?>(c, "ReceptionId")!.Value))
                .GroupBy(c => EF.Property<Guid?>(c, "ReceptionId")!.Value)
                .Select(g => new { ReceptionId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ReceptionId, x => x.Count, ct);

        var slotsByInv = slots.ToLookup(s => s.InvitationId);
        var invsByRec = invitations.ToLookup(i => i.ReceptionId);

        var metrics = new List<ReceptionOperationalMetricsDto>(viewableReceptions.Count);
        foreach (var rec in viewableReceptions)
        {
            WeddingAccess recAccess;
            using (db.ReceptionContext is { Enabled: true } execution ? execution.EnterReadScope(weddingId, rec.Id) : null)
            {
                recAccess = await accessReader.FindAsync(weddingId, actorId, ct) ?? baseAccess;
            }

            var canGuest = recAccess.Allows(actorId, WeddingPermission.GUEST_VIEW);
            var canRsvp = recAccess.Allows(actorId, WeddingPermission.RSVP_VIEW);
            var canCheckIn = isOwner ||
                recAccess.IsWeddingWide(actorId, WeddingPermission.CHECKIN_MANAGE) ||
                recAccess.IsWeddingWide(actorId, WeddingPermission.WALK_IN_MANAGE) ||
                recAccess.IsWeddingWide(actorId, WeddingPermission.RSVP_VIEW);

            var recInvs = invsByRec[rec.Id].ToList();
            int? invitedParties = null;
            int? invitedPlaces = null;
            int? namedGuests = null;
            if (canGuest || canRsvp)
            {
                var wideGuest = recAccess.IsWeddingWide(actorId, WeddingPermission.GUEST_VIEW) ||
                                recAccess.IsWeddingWide(actorId, WeddingPermission.RSVP_VIEW);
                var allowedGroups = wideGuest
                    ? null
                    : recAccess.GroupsFor(WeddingPermission.GUEST_VIEW)
                        .Concat(recAccess.GroupsFor(WeddingPermission.RSVP_VIEW))
                        .ToHashSet();
                var scopedInvs = allowedGroups is null
                    ? recInvs
                    : recInvs.Where(i => allowedGroups.Contains(i.PartyGroup)).ToList();
                var scopedSlots = scopedInvs.SelectMany(i => slotsByInv[i.Id]).ToList();

                if (canGuest)
                {
                    invitedParties = scopedInvs.Count;
                    invitedPlaces = scopedSlots.Count;
                    namedGuests = scopedSlots.Count(s =>
                        s.GuestId.HasValue || s.ParticipantId.HasValue || !string.IsNullOrWhiteSpace(s.FullName));
                }
            }

            int? attending = null;
            int? maybe = null;
            int? declined = null;
            int? unrespondedParties = null;
            int? unrespondedPlaces = null;
            if (canRsvp)
            {
                var wideRsvp = recAccess.IsWeddingWide(actorId, WeddingPermission.RSVP_VIEW);
                var rsvpGroups = wideRsvp ? null : recAccess.GroupsFor(WeddingPermission.RSVP_VIEW);
                var rsvpInvs = rsvpGroups is null
                    ? recInvs
                    : recInvs.Where(i => rsvpGroups.Contains(i.PartyGroup)).ToList();
                var rsvpSlots = rsvpInvs.SelectMany(i => slotsByInv[i.Id]).ToList();

                attending = rsvpSlots.Count(s => s.AttendanceStatus == "ATTENDING");
                maybe = rsvpSlots.Count(s => s.AttendanceStatus == "MAYBE");
                declined = rsvpSlots.Count(s => s.AttendanceStatus == "DECLINED");

                // Do not treat empty slots on a responded invitation as responded people OR unresponded invitations.
                var pendingInvs = rsvpInvs.Where(i =>
                    !respondedInvIds.Contains(i.Id) &&
                    !slotsByInv[i.Id].Any(s => s.AttendanceStatus is "ATTENDING" or "MAYBE" or "DECLINED")).ToList();
                unrespondedParties = pendingInvs.Count;
                unrespondedPlaces = pendingInvs.Sum(i => slotsByInv[i.Id].Count());
            }

            int? checkedIn = canCheckIn ? checkInsByReception.GetValueOrDefault(rec.Id, 0) : null;

            metrics.Add(new ReceptionOperationalMetricsDto(
                rec.Id,
                rec.Name,
                rec.InvitationTitle,
                rec.Status,
                rec.StartsAt,
                rec.WelcomeAt,
                rec.EndsAt,
                rec.Timezone,
                rec.VenueName,
                rec.VenueAddress,
                rec.MaxCapacity,
                ReadyForGuests: rec.IsLegacy || rec.MaxCapacity is > 0 || weddingMaxCapacity is > 0,
                ReadyForPublish: rec.IsLegacy || (rec.StartsAt.HasValue && !string.IsNullOrWhiteSpace(rec.VenueName)),
                canGuest,
                canRsvp,
                canCheckIn,
                invitedParties,
                invitedPlaces,
                namedGuests,
                attending,
                maybe,
                declined,
                unrespondedParties,
                unrespondedPlaces,
                checkedIn));
        }

        LegacyUnscopedMetricsDto? legacyUnscoped = null;
        if (isOwner)
        {
            var unscopedInvIds = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == null)
                .Select(g => g.Id)
                .ToListAsync(ct);
            var unscopedPlaces = unscopedInvIds.Count == 0
                ? 0
                : await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                    .CountAsync(s => unscopedInvIds.Contains(s.InvitationId) && s.ArchivedAt == null, ct);
            var unallocatedParties = await db.Set<Party>().AsNoTracking()
                .CountAsync(p => p.WeddingId == weddingId && p.ArchivedAt == null &&
                    !db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(inv => inv.WeddingId == weddingId && inv.PartyId == p.Id && inv.ArchivedAt == null), ct);
            if (unscopedInvIds.Count > 0 || unallocatedParties > 0)
                legacyUnscoped = new LegacyUnscopedMetricsDto(unscopedInvIds.Count, unscopedPlaces, unallocatedParties);
        }

        return new WeddingOperationalOverviewDto(
            metrics,
            metrics.Sum(m => m.InvitedParties ?? 0),
            metrics.Sum(m => m.InvitedPlaces ?? 0),
            metrics.Sum(m => m.NamedGuests ?? 0),
            metrics.Sum(m => m.AttendingRegistrations ?? 0),
            metrics.Sum(m => m.MaybeRegistrations ?? 0),
            metrics.Sum(m => m.DeclinedRegistrations ?? 0),
            metrics.Sum(m => m.UnrespondedParties ?? 0),
            metrics.Sum(m => m.UnrespondedPlaces ?? 0),
            metrics.Sum(m => m.CheckedInCount ?? 0),
            legacyUnscoped);
    }

    private async Task<ReceptionUpdateImpactDto> ComputeUpdateImpactAsync(
        Guid weddingId,
        WeddingReception current,
        UpdateReception input,
        CancellationToken ct)
    {
        var commonDeadline = await CommonDeadline(weddingId, ct);
        var tz = InvitationDynamicResolver.ResolveTimeZone(string.IsNullOrWhiteSpace(input.Timezone) ? current.Timezone : input.Timezone);
        var currentTz = InvitationDynamicResolver.ResolveTimeZone(current.Timezone);

        string? FmtTs(DateTimeOffset? ts, TimeZoneInfo zone) =>
            ts.HasValue ? $"{InvitationDynamicResolver.FormatTime(ts.Value, zone)} · {InvitationDynamicResolver.FormatDate(ts.Value, zone, "dd/MM/yyyy")}" : null;

        var changes = new List<ReceptionFieldChangeDto>();
        void Diff(string field, string label, string? before, string? after)
        {
            var b = string.IsNullOrWhiteSpace(before) ? null : before.Trim();
            var a = string.IsNullOrWhiteSpace(after) ? null : after.Trim();
            if (!string.Equals(b, a, StringComparison.Ordinal))
                changes.Add(new ReceptionFieldChangeDto(field, label, b, a));
        }

        var nextPublicTitle = string.IsNullOrWhiteSpace(input.InvitationTitle) ? input.Name.Trim() : input.InvitationTitle.Trim();
        Diff("invitationTitle", "Tiêu đề hiển thị trên thiệp", current.EffectiveInvitationTitle, nextPublicTitle);
        Diff("welcomeAt", "Giờ đón khách", FmtTs(current.WelcomeAt, currentTz), FmtTs(input.WelcomeAt, tz));
        Diff("startsAt", "Ngày giờ khai tiệc", FmtTs(current.StartsAt, currentTz), FmtTs(input.StartsAt, tz));
        Diff("venueName", "Tên địa điểm", current.VenueName, input.VenueName);
        Diff("venueAddress", "Địa chỉ địa điểm", current.VenueAddress, input.VenueAddress);
        Diff("mapUrl", "Đường dẫn bản đồ", current.MapUrl, input.MapUrl);
        Diff("rsvpDeadline", "Hạn xác nhận RSVP", FmtTs(current.RsvpDeadline ?? commonDeadline, currentTz), FmtTs(input.RsvpDeadline ?? commonDeadline, tz));

        var recDesign = await db.Set<ReceptionInvitationDesign>().AsNoTracking()
            .Where(d => d.WeddingId == weddingId && d.ReceptionId == current.Id)
            .Select(d => new { d.DesignMode, d.Status, d.PublishedSnapshotJson, d.SharedPublishedSnapshotJson, d.PinnedSharedVersion })
            .SingleOrDefaultAsync(ct);
        var weddingPublished = await db.WeddingSettings.AsNoTracking()
            .Where(s => s.WeddingId == weddingId && s.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
            .Select(s => s.InvitationPublishedSnapshotJson)
            .SingleOrDefaultAsync(ct);
        var effectivePublished = !string.IsNullOrWhiteSpace(InvitationDesignStore.EffectiveReceptionSnapshotJson(
            recDesign?.DesignMode,
            recDesign?.Status,
            recDesign?.PublishedSnapshotJson,
            recDesign?.SharedPublishedSnapshotJson,
            recDesign?.PinnedSharedVersion,
            weddingPublished));

        var activeInvs = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && g.Party!.ArchivedAt == null &&
                        EF.Property<Guid?>(g, "ReceptionId") == current.Id)
            .Select(g => new { g.Id, g.PartyId, g.InvitationToken, g.HandDeliveredAt })
            .ToListAsync(ct);

        var activeElectronicCount = activeInvs.Count(g => !string.IsNullOrWhiteSpace(g.InvitationToken));
        var handDeliveredCount = activeInvs.Count(g => g.HandDeliveredAt != null);

        var invIds = activeInvs.Select(g => g.Id).ToArray();
        var partyIds = activeInvs.Select(g => g.PartyId).Distinct().ToArray();
        int sentOnlineCount = 0;
        int queuedJobsCount = 0;
        if (invIds.Length > 0)
        {
            var jobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
                .Where(j => j.WeddingId == weddingId &&
                            ((j.ReceptionInvitationId != null && invIds.Contains(j.ReceptionInvitationId.Value)) ||
                             (j.PartyId != null && partyIds.Contains(j.PartyId.Value))))
                .Select(j => new { j.Status, j.SentAt, j.ProviderAcceptedAt })
                .ToListAsync(ct);
            sentOnlineCount = jobs.Count(j => j.SentAt != null || j.ProviderAcceptedAt != null || j.Status is "SENT" or "DELIVERED");
            queuedJobsCount = jobs.Count(j => j.Status is "PENDING" or "QUEUED" or "PROCESSING");
        }

        var hasPrintedExportAudit = await db.AuditLogs.AsNoTracking()
            .AnyAsync(a => a.WeddingId == weddingId && a.EntityId == current.Id && a.Action == "INVITATION_PRINT_CARDS_EXPORTED", ct);
        var printedOrDeliveredCount = Math.Max(handDeliveredCount, hasPrintedExportAudit ? activeElectronicCount : 0);

        var requiresConfirmation = changes.Count > 0 &&
            (effectivePublished || activeElectronicCount > 0 || sentOnlineCount > 0 || printedOrDeliveredCount > 0 || queuedJobsCount > 0);

        return new ReceptionUpdateImpactDto(
            RequiresConfirmation: requiresConfirmation,
            Changes: changes,
            InvitationDesignPublished: effectivePublished,
            ActiveElectronicInvitationsCount: activeElectronicCount,
            SentOnlineMessagesCount: sentOnlineCount,
            HandDeliveredOrPrintedCount: printedOrDeliveredCount,
            QueuedJobsCount: queuedJobsCount,
            StaticTextWarning: "Các trường dữ liệu động, lịch, đếm ngược và bản đồ liên kết với tiệc sẽ tự cập nhật trên thiệp điện tử đang hoạt động. Văn bản tự gõ tay trong thiết kế thiệp không tự thay đổi — hãy rà soát lại mẫu thiệp nếu bạn có nhập giờ hoặc địa chỉ cố định.",
            SentArtifactNotice: "Email, SMS đã gửi và thiệp giấy/QR đã in hoặc đã phát không tự thay đổi nội dung cũ.",
            QueuedJobsNotice: "Các lượt gửi đang xếp hàng giữ nguyên bản chụp nội dung tại thời điểm tạo đợt gửi, không tự động viết lại ngầm.");
    }

    private ReceptionDto Dto(WeddingReception row, DateTimeOffset? common, int? weddingMaxCapacity = null, string? finalizedByName = null) =>
        new(row.Id, row.WeddingId, row.Name, row.Status,
            row.StartsAt, row.EndsAt, row.Timezone, row.VenueName, row.VenueAddress, row.RsvpDeadline ?? common, row.MaxCapacity, row.Version,
            row.DefaultPartySlots, row.AllowExtraSlotRequests, row.RsvpOpensAt, row.RsvpLocked, row.RsvpPhase(clock.GetUtcNow(), common),
            row.RsvpDeadline, common, row.RsvpDeadline is null,
            row.FinalizedAt, row.FinalizedBy, finalizedByName, row.ReceptionStartedAt,
            row.InvitationTitle, row.WelcomeAt, row.MapUrl, string.IsNullOrWhiteSpace(row.InvitationTitle),
            ReadyForGuests: row.IsLegacy || row.MaxCapacity is > 0 || weddingMaxCapacity is > 0,
            ReadyForPublish: row.IsLegacy || (row.StartsAt.HasValue && !string.IsNullOrWhiteSpace(row.VenueName)));
}

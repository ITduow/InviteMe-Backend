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
        var weddingMaxCapacity = await WeddingMaxCapacity(weddingId, ct);
        var rows = await db.Set<WeddingReception>().AsNoTracking()
            .Where(x => x.WeddingId == weddingId)
            .OrderBy(x => x.StartsAt == null).ThenBy(x => x.StartsAt).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var names = await FinalizerNames(rows, ct);
        return rows.Select(row => Dto(row, weddingMaxCapacity, row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null)).ToArray();
    }
    public async Task<ReceptionDto?> GetAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        var row = await db.Set<WeddingReception>().AsNoTracking().SingleOrDefaultAsync(x => x.WeddingId == weddingId && x.Id == receptionId, ct);
        if (row is null) return null;
        var names = await FinalizerNames([row], ct);
        return Dto(row, await WeddingMaxCapacity(weddingId, ct), row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null);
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
            mapUrl: input.MapUrl, updateMapUrl: true,
            notifyOnReceptionStart: input.NotifyOnReceptionStart ?? true,
            notifyOnVipArrival: input.NotifyOnVipArrival ?? true,
            notifyOnCheckInExceptions: input.NotifyOnCheckInExceptions ?? true);
        ValidateDeadline(row, input.RsvpDeadline, input.StartsAt);
        db.Add(row);
        var shared = await db.WeddingSettings.AsNoTracking()
            .Where(settings => settings.WeddingId == weddingId && settings.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
            .Select(settings => new { settings.InvitationPublishedSnapshotJson, settings.InvitationDesignVersion })
            .SingleOrDefaultAsync(ct);
        if (shared?.InvitationPublishedSnapshotJson is { } snapshot)
        {
            var design = new ReceptionInvitationDesign { WeddingId = weddingId, ReceptionId = row.Id };
            design.PinSharedSnapshot(ReceptionInvitationWidgets.SeedSnapshot(snapshot, row), shared.InvitationDesignVersion);
            db.Add(design);
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RECEPTION_CREATED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(row, wedding.MaxCapacity);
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
        var widgets = await GetWidgetUpdatesAsync(weddingId, row, input, ct);
        var printChanges = await PrintChangesAsync(weddingId, row, input, ct);
        if (widgets.Changes.Count + printChanges.Count > 0 && input.ConfirmInvitationImpact != true)
            throw new ApplicationProblemException(
                ProblemKind.Conflict,
                "RECEPTION_UPDATE_IMPACT_CONFIRMATION_REQUIRED",
                "Xác nhận ảnh hưởng tới thiệp online và thiệp giấy trước khi lưu.");

        await RequireCapacityWithinPlan(weddingId, input.MaxCapacity, ct);
        ValidateDeadline(row, input.RsvpDeadline, input.StartsAt);
        var guests = await GuestCapacity.Allocations(db, weddingId, ct, weddingWide: true);
        var receptionGuestIds = await db.Set<InviteMe.Domain.Guests.ReceptionInvitation>().IgnoreQueryFilters()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId)
            .Select(g => g.Id).ToListAsync(ct);
        var allocated = receptionGuestIds.Sum(id => guests[id]);
        if (input.MaxCapacity is { } limit && limit < allocated)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "CAPACITY_BELOW_ALLOCATED",
                $"Không thể giảm sức chứa xuống {limit} vì tiệc hiện có {allocated} khách đã xếp vào tiệc. Vui lòng điều chỉnh danh sách khách trước khi giảm sức chứa.");
        if (allocated > 0 && input.MaxCapacity is null && row.MaxCapacity is not null && wedding.MaxCapacity is null && !row.IsLegacy)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_CAPACITY_REQUIRED",
                "Không thể xóa sức chứa khi tiệc đã có khách được phân bổ.");
        row.Configure(input.StartsAt, input.EndsAt, input.Timezone, input.VenueName, input.VenueAddress,
            input.RsvpDeadline, input.MaxCapacity, clock.GetUtcNow(), input.DefaultPartySlots, input.AllowExtraSlotRequests ?? row.AllowExtraSlotRequests,
            name: input.Name,
            invitationTitle: input.InvitationTitle, updateInvitationTitle: true,
            welcomeAt: input.WelcomeAt, updateWelcomeAt: true,
            mapUrl: input.MapUrl, updateMapUrl: true,
            notifyOnReceptionStart: input.NotifyOnReceptionStart ?? row.NotifyOnReceptionStart,
            notifyOnVipArrival: input.NotifyOnVipArrival ?? row.NotifyOnVipArrival,
            notifyOnCheckInExceptions: input.NotifyOnCheckInExceptions ?? row.NotifyOnCheckInExceptions);
        if (widgets.Changes.Count > 0)
        {
            var design = widgets.Design;
            if (design is null)
            {
                design = new ReceptionInvitationDesign { WeddingId = weddingId, ReceptionId = receptionId };
                db.Add(design);
            }
            design.UpdateWidgets(widgets.Draft, widgets.Published, widgets.Shared, widgets.SharedVersion);
        }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RECEPTION_UPDATED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Dto(row, wedding.MaxCapacity);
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
            if (input.EnableWalkIns || input.RsvpCheckInPolicy is not null)
            {
                var policy = await db.Set<InviteMe.Domain.Rsvps.ReceptionRsvpPolicy>().SingleOrDefaultAsync(p => p.WeddingId == weddingId && p.ReceptionId == receptionId, ct);
                if (policy is null) { policy = new() { WeddingId = weddingId, ReceptionId = receptionId }; db.Add(policy); }
                // The owner decides both rules here for the whole reception, so an early check-in does not block them.
                var nextPolicy = input.RsvpCheckInPolicy ?? policy.RsvpCheckInPolicy;
                if (policy.RsvpCheckInPolicy != nextPolicy || input.EnableWalkIns && !policy.AllowWalkIns)
                {
                    if (policy.RsvpCheckInPolicy != nextPolicy && nextPolicy == InviteMe.Domain.Rsvps.WeddingRsvpSettings.CheckInRequired)
                        await db.Set<InviteMe.Domain.CheckIn.GuestCheckIn>().IgnoreQueryFilters()
                            .Where(x => x.WeddingId == weddingId && EF.Property<Guid?>(x, "ReceptionId") == receptionId &&
                                x.ExceptionReason == InviteMe.Domain.Common.DemoMarkers.CheckIn && x.OriginalRsvpStatus != InviteMe.Domain.Rsvps.RsvpResponse.Attending)
                            .ExecuteDeleteAsync(ct);
                    policy.Update(policy.PlusOneLimit, nextPolicy, policy.AllowWalkIns || input.EnableWalkIns);
                    db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "reception_rsvp_policies", receptionId, "RSVP_POLICY_CHANGED", actorId));
                }
            }
            reception.StartReception(now);
            // Automatically freeze the pre-reception suggested seating plan as the baseline snapshot
            // BEFORE opening reserve tables so hosts can later compare Planned vs Official seating.
            var preReceptionSnapshot = await SeatingBaselinePersistence.BuildReceptionSnapshotIgnoringFiltersAsync(
                db, weddingId, receptionId, ct);
            await SeatingBaselinePersistence.CaptureCoreAsync(
                db,
                weddingId,
                receptionId,
                true,
                preReceptionSnapshot,
                actorId,
                InviteMe.Domain.Seating.SeatingPlanBaseline.TriggerAutoOnReceptionStart,
                now,
                false,
                ct);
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
        return Dto(reception, wedding.MaxCapacity);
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
        try { row.ConfigureRsvp(input.OpensAt, input.Deadline, input.Locked, clock.GetUtcNow(), input.AllowExtraSlotRequests); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        { throw new ApplicationProblemException(ProblemKind.BusinessRule, "RSVP_WINDOW_INVALID", ex.Message); }
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RSVP_WINDOW_UPDATED", actorId));
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Dto(row, wedding.MaxCapacity);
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
            $"Gói hiện tại giới hạn {limit} khách. Nâng cấp gói để đặt sức chứa {capacity} người.");
    }
    private async Task<Wedding> LockWedding(Guid weddingId, Guid actorId, CancellationToken ct)
    {
        var wedding = await db.Weddings.FromSqlInterpolated($"SELECT * FROM inviteme.weddings WHERE id={weddingId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding was not found.");
        if (wedding.OwnerUserId != actorId) throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Only the owner can manage receptions.");
        if (!wedding.CanEdit) throw new ApplicationProblemException(ProblemKind.BusinessRule, "WEDDING_CLOSED", "Wedding cannot be edited.");
        return wedding;
    }
    private Task<int?> WeddingMaxCapacity(Guid weddingId, CancellationToken ct) => db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.MaxCapacity).SingleOrDefaultAsync(ct);
    private static void ValidateDeadline(WeddingReception row, DateTimeOffset? deadline, DateTimeOffset? startsAt)
    {
        if (deadline is not null && (deadline <= row.RsvpOpensAt || deadline > startsAt))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RSVP_WINDOW_INVALID", "Hạn RSVP phải sau giờ mở và trước hoặc bằng giờ bắt đầu tiệc.");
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
        var rawInvitations = viewableIds.Length == 0
            ? []
            : await db.Set<ReceptionInvitation>().Include(inv => inv.Members).IgnoreQueryFilters().AsNoTracking()
                .Where(inv => inv.WeddingId == weddingId && inv.ArchivedAt == null &&
                              EF.Property<Guid?>(inv, "ReceptionId") != null &&
                              viewableIds.Contains(EF.Property<Guid?>(inv, "ReceptionId")!.Value))
                .Select(inv => new { Invitation = inv, ReceptionId = EF.Property<Guid?>(inv, "ReceptionId")!.Value })
                .ToListAsync(ct);
        var invitations = rawInvitations.Select(row => new
        {
            row.Invitation.Id,
            PartyId = row.Invitation.Id,
            PartyGroup = InvitationProfile.SharedGroup(row.Invitation.Members),
            row.ReceptionId
        }).ToList();

        var invIds = invitations.Select(i => i.Id).ToArray();
        var slots = invIds.Length == 0
            ? []
            : await db.Set<Guest>().AsNoTracking()
                .Where(p => invIds.Contains(p.ReceptionInvitationId) && p.ArchivedAt == null)
                .Select(p => new { p.Id, InvitationId = p.ReceptionInvitationId, p.AttendanceStatus })
                .ToListAsync(ct);
        // Walk-ins and counter-added companions are shown as checked in, not as pre-invited guests.
        var addedAtCounter = (await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.WeddingId == weddingId && c.PersonGuestId != null &&
                (c.Kind == CheckInKind.WalkIn || c.Kind == CheckInKind.InvitedCompanion))
            .Select(c => c.PersonGuestId!.Value)
            .ToListAsync(ct)).ToHashSet();
        var walkInOnly = slots.GroupBy(s => s.InvitationId).Where(g => g.All(s => addedAtCounter.Contains(s.Id))).Select(g => g.Key).ToHashSet();
        slots = slots.Where(s => !addedAtCounter.Contains(s.Id)).ToList();
        invitations = invitations.Where(i => !walkInOnly.Contains(i.Id)).ToList();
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
                    namedGuests = scopedSlots.Count;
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
            metrics.Sum(m => m.CheckedInCount ?? 0));
    }

    private sealed record WidgetUpdates(ReceptionInvitationDesign? Design, string? Draft, string? Published,
        string? Shared, int? SharedVersion, bool IsPublished, IReadOnlyList<ReceptionFieldChangeDto> Changes);

    private async Task<WidgetUpdates> GetWidgetUpdatesAsync(Guid weddingId, WeddingReception current,
        UpdateReception input, CancellationToken ct)
    {
        var timezone = string.IsNullOrWhiteSpace(input.Timezone) ? current.Timezone : input.Timezone;
        var updateCalendar = current.StartsAt != input.StartsAt ||
            (input.StartsAt.HasValue && !string.Equals(current.Timezone, timezone, StringComparison.Ordinal));
        var location = ReceptionInvitationWidgets.Location(input.VenueName, input.VenueAddress);
        var updateMap = !string.Equals(ReceptionInvitationWidgets.Location(current.VenueName, current.VenueAddress),
            location, StringComparison.Ordinal);
        if (!updateCalendar && !updateMap) return new(null, null, null, null, null, false, []);

        var design = await db.Set<ReceptionInvitationDesign>()
            .SingleOrDefaultAsync(d => d.WeddingId == weddingId && d.ReceptionId == current.Id, ct);
        var custom = design?.DesignMode == ReceptionInvitationDesign.ModeCustom;
        var sharedSnapshot = custom ? null : design?.SharedPublishedSnapshotJson;
        var sharedVersion = design?.PinnedSharedVersion;
        if (!custom && sharedSnapshot is null && sharedVersion != 0)
        {
            var shared = await db.WeddingSettings.AsNoTracking()
                .Where(w => w.WeddingId == weddingId && w.InvitationDesignStatus == InvitationPublicationStatus.PUBLISHED)
                .Select(w => new { w.InvitationPublishedSnapshotJson, w.InvitationDesignVersion }).SingleOrDefaultAsync(ct);
            sharedSnapshot = shared?.InvitationPublishedSnapshotJson;
            sharedVersion = shared?.InvitationDesignVersion;
        }

        var draft = ReceptionInvitationWidgets.Rewrite(custom ? design?.DraftDocumentJson : null, false,
            input.StartsAt, timezone, location, updateCalendar, updateMap);
        var published = ReceptionInvitationWidgets.Rewrite(custom ? design?.PublishedSnapshotJson : null, true,
            input.StartsAt, timezone, location, updateCalendar, updateMap);
        var sharedUpdate = ReceptionInvitationWidgets.Rewrite(sharedSnapshot, true, input.StartsAt, timezone, location, updateCalendar, updateMap);
        var changes = published.Changes.Concat(sharedUpdate.Changes).Concat(draft.Changes).Distinct()
            .Select(change => new ReceptionFieldChangeDto(change.Field, change.Label, change.Before, change.After)).ToArray();
        return new(design, draft.Json, published.Json, sharedUpdate.Json, sharedVersion,
            sharedSnapshot is not null || design?.PublishedSnapshotJson is not null, changes);
    }

    private async Task<IReadOnlyList<ReceptionFieldChangeDto>> PrintChangesAsync(Guid weddingId, WeddingReception current,
        UpdateReception input, CancellationToken ct)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var timezone = string.IsNullOrWhiteSpace(input.Timezone) ? current.Timezone : input.Timezone;
        if (current.StartsAt == input.StartsAt && current.Timezone == timezone && Clean(current.VenueName) == Clean(input.VenueName) &&
            Clean(current.VenueAddress) == Clean(input.VenueAddress)) return [];
        if (!await db.Set<ReceptionPrintDesign>().AsNoTracking().AnyAsync(x => x.WeddingId == weddingId && x.ReceptionId == current.Id && x.IsActive, ct))
            return [];
        var printed = await db.Set<PrintedCardRecord>().AsNoTracking().CountAsync(x => x.WeddingId == weddingId && x.ReceptionId == current.Id, ct);
        return [new("PRINT_DESIGN", "Thiệp giấy đã chốt", printed > 0 ? $"Đã xuất {printed} thiệp để in" : "Chưa xuất thiệp nào",
            "Phải chốt lại bản in; thiệp đã in vẫn ghi thông tin cũ")];
    }

    private async Task<ReceptionUpdateImpactDto> ComputeUpdateImpactAsync(
        Guid weddingId, WeddingReception current, UpdateReception input, CancellationToken ct)
    {
        var widgets = await GetWidgetUpdatesAsync(weddingId, current, input, ct);
        var printChanges = await PrintChangesAsync(weddingId, current, input, ct);
        if (widgets.Changes.Count + printChanges.Count == 0)
            return new(false, [], widgets.IsPublished, 0, 0, 0, 0, "", "", "");

        var activeInvs = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null &&
                        EF.Property<Guid?>(g, "ReceptionId") == current.Id)
            .Select(g => new { g.Id, g.InvitationToken, g.HandDeliveredAt })
            .ToListAsync(ct);

        var activeElectronicCount = activeInvs.Count(g => !string.IsNullOrWhiteSpace(g.InvitationToken));
        var handDeliveredCount = activeInvs.Count(g => g.HandDeliveredAt != null);

        var invIds = activeInvs.Select(g => g.Id).ToArray();
        int sentOnlineCount = 0;
        int queuedJobsCount = 0;
        if (invIds.Length > 0)
        {
            var jobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
                .Where(j => j.WeddingId == weddingId &&
                            j.ReceptionInvitationId != null && invIds.Contains(j.ReceptionInvitationId.Value))
                .Select(j => new { j.Status, j.SentAt, j.ProviderAcceptedAt })
                .ToListAsync(ct);
            sentOnlineCount = jobs.Count(j => j.SentAt != null || j.ProviderAcceptedAt != null || j.Status is "SENT" or "DELIVERED");
            queuedJobsCount = jobs.Count(j => j.Status is "PENDING" or "QUEUED" or "PROCESSING");
        }

        var hasPrintedExportAudit = await db.AuditLogs.AsNoTracking()
            .AnyAsync(a => a.WeddingId == weddingId && a.EntityId == current.Id && a.Action == "INVITATION_PRINT_CARDS_EXPORTED", ct);
        var printedOrDeliveredCount = Math.Max(handDeliveredCount, hasPrintedExportAudit ? activeElectronicCount : 0);

        return new ReceptionUpdateImpactDto(
            RequiresConfirmation: true,
            Changes: widgets.Changes.Concat(printChanges).ToArray(),
            InvitationDesignPublished: widgets.IsPublished,
            ActiveElectronicInvitationsCount: activeElectronicCount,
            SentOnlineMessagesCount: sentOnlineCount,
            HandDeliveredOrPrintedCount: printedOrDeliveredCount,
            QueuedJobsCount: queuedJobsCount,
            StaticTextWarning: "Chỉ cập nhật widget có thay đổi nêu trên. Các khối chữ và bố cục giữ nguyên.",
            SentArtifactNotice: "Email, SMS đã gửi và thiệp giấy/QR đã in hoặc đã phát không tự thay đổi nội dung cũ.",
            QueuedJobsNotice: "Các lượt gửi đang xếp hàng giữ nguyên bản chụp nội dung tại thời điểm tạo đợt gửi, không tự động viết lại ngầm.");
    }

    private ReceptionDto Dto(WeddingReception row, int? weddingMaxCapacity = null, string? finalizedByName = null) =>
        new(row.Id, row.WeddingId, row.Name, row.Status,
            row.StartsAt, row.EndsAt, row.Timezone, row.VenueName, row.VenueAddress, row.RsvpDeadline, row.MaxCapacity, row.Version,
            row.DefaultPartySlots, row.AllowExtraSlotRequests, row.RsvpOpensAt, row.RsvpLocked, row.RsvpPhase(clock.GetUtcNow()),
            row.FinalizedAt, row.FinalizedBy, finalizedByName, row.ReceptionStartedAt,
            row.InvitationTitle, row.WelcomeAt, row.MapUrl, string.IsNullOrWhiteSpace(row.InvitationTitle),
            ReadyForGuests: row.IsLegacy || row.MaxCapacity is > 0 || weddingMaxCapacity is > 0,
            ReadyForPublish: row.IsLegacy || (row.StartsAt.HasValue && !string.IsNullOrWhiteSpace(row.VenueName)),
            NotifyOnReceptionStart: row.NotifyOnReceptionStart,
            NotifyOnVipArrival: row.NotifyOnVipArrival,
            NotifyOnCheckInExceptions: row.NotifyOnCheckInExceptions);
}

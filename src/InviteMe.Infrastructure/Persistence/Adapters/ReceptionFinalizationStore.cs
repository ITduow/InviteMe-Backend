using System.Data;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.Infrastructure.Persistence.Adapters;

public sealed partial class ReceptionManagementStore
{
    public async Task<ReceptionFinalizationPreviewDto?> PreviewFinalizeAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        var row = await db.Set<WeddingReception>().AsNoTracking()
            .SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct);
        if (row is null) return null;

        var invitationIds = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId)
            .Select(g => g.Id)
            .ToArrayAsync(ct);

        var pendingRequests = invitationIds.Length == 0
            ? []
            : await db.Set<RsvpChangeRequest>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == weddingId && invitationIds.Contains(c.ReceptionInvitationId) && c.Status == RsvpChangeRequest.Pending)
                .ToListAsync(ct);

        var pendingArrivals = await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.WeddingId == weddingId && a.ReceptionId == receptionId && a.DeletedAt == null && a.Status == ReceptionArrivalRecord.Waiting)
            .Select(a => a.PeopleCount)
            .ToListAsync(ct);

        var pendingJobs = await db.InvitationSendJobs.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(j => j.WeddingId == weddingId && EF.Property<Guid?>(j, "ReceptionId") == receptionId
                && (j.Status == "PENDING" || j.Status == "SENDING"), ct);

        var existingSlots = invitationIds.Length == 0
            ? new Dictionary<Guid, int>()
            : await db.Set<Guest>().AsNoTracking()
                .Where(p => p.WeddingId == weddingId && p.ArchivedAt == null && invitationIds.Contains(p.ReceptionInvitationId))
                .GroupBy(p => p.ReceptionInvitationId)
                .ToDictionaryAsync(g => g.Key, g => g.Count(), ct);

        var extraPlaces = 0;
        foreach (var req in pendingRequests)
        {
            if (req.Reason != RsvpChangeRequest.ExtraPeopleReason) continue;
            var requested = PostReceptionSummaryCalculator.TryReadPartySize(req.Payload);
            var reserved = existingSlots.GetValueOrDefault(req.ReceptionInvitationId);
            if (requested > reserved) extraPlaces += requested - reserved;
        }

        var checkInSnapshot = invitationIds.Length == 0
            ? []
            : await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == weddingId
                    && EF.Property<Guid?>(c, "ReceptionId") == receptionId
                    && c.Guest.ArchivedAt == null
                    && invitationIds.Contains(c.Guest.ReceptionInvitationId))
                .Select(c => new
                {
                    c.GuestId,
                    IsDemo = c.ExceptionReason == DemoMarkers.CheckIn,
                    HasSeat = db.Set<SeatAssignment>().IgnoreQueryFilters().Any(a => a.GuestId == c.GuestId)
                })
                .ToListAsync(ct);

        var demoCheckInCount = checkInSnapshot.Count(c => c.IsDemo);
        var checkedInWithoutSeat = checkInSnapshot.Count(c => !c.IsDemo && !c.HasSeat);

        return new ReceptionFinalizationPreviewDto(
            row.Id,
            row.Name,
            row.Version,
            pendingRequests.Count,
            extraPlaces,
            pendingArrivals.Count,
            pendingArrivals.Sum(),
            pendingJobs,
            row.InvitationTitle,
            checkedInWithoutSeat,
            demoCheckInCount,
            row.ReceptionStartedAt.HasValue);
    }

    public async Task<ReceptionDto> FinalizeAsync(Guid weddingId, Guid receptionId, FinalizeReception input, Guid actorId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockWedding(weddingId, actorId, ct);
        var row = await db.Set<WeddingReception>().SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "RECEPTION_NOT_FOUND", "Không tìm thấy tiệc.");
        if (row.Status == WeddingReceptionStatus.DELETING)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_DELETING", "Tiệc đang được xóa.");
        if (row.Status == WeddingReceptionStatus.FINALIZED)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "RECEPTION_ALREADY_FINALIZED", "Tiệc đã được kết thúc trước đó.");
        if (row.Version != input.ExpectedVersion)
            throw new ApplicationProblemException(ProblemKind.Conflict, "RECEPTION_CONCURRENCY_CONFLICT", "Thông tin tiệc đã thay đổi. Hãy tải lại trước khi kết thúc tiệc.");

        var now = clock.GetUtcNow();
        row.Finalize(actorId, now);
        db.AuditLogs.Add(AuditLog.ForEntity(weddingId, "wedding_receptions", row.Id, "RECEPTION_FINALIZED", actorId));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var names = await FinalizerNames([row], ct);
        return Dto(row, await WeddingMaxCapacity(weddingId, ct), row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null);
    }

    public async Task<PostReceptionSummaryDto?> GetSummaryAsync(Guid weddingId, Guid receptionId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var row = await db.Set<WeddingReception>().AsNoTracking()
            .SingleOrDefaultAsync(r => r.WeddingId == weddingId && r.Id == receptionId, ct);
        if (row is null || row.Status == WeddingReceptionStatus.DELETING) return null;

        var names = await FinalizerNames([row], ct);
        var finalizerName = row.FinalizedBy is { } uid ? names.GetValueOrDefault(uid) : null;

        var invitations = await db.Set<ReceptionInvitation>().Include(g => g.Members).IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.WeddingId == weddingId && g.ArchivedAt == null && EF.Property<Guid?>(g, "ReceptionId") == receptionId)
            .ToListAsync(ct);
        var invitationIds = invitations.Select(i => i.Id).ToArray();

        var guests = invitationIds.Length == 0
            ? []
            : await db.Set<Guest>().AsNoTracking()
                .Where(p => p.WeddingId == weddingId && p.ArchivedAt == null && invitationIds.Contains(p.ReceptionInvitationId))
                .Select(p => new SummaryGuestRow(p.Id, p.ReceptionInvitationId, p.Group, p.AttendanceStatus, p.Origin))
                .ToListAsync(ct);

        var rsvps = invitationIds.Length == 0
            ? []
            : await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.WeddingId == weddingId && invitationIds.Contains(r.ReceptionInvitationId))
                .Select(r => new { r.Id, r.ReceptionInvitationId, r.Status, r.ConfirmedPartySize, r.MaybePartySize })
                .ToListAsync(ct);
        var rsvpIds = rsvps.Select(r => r.Id).ToArray();

        var historyActors = rsvpIds.Length == 0
            ? new Dictionary<Guid, string>()
            : (await db.Set<RsvpResponseHistory>().IgnoreQueryFilters().AsNoTracking()
                .Where(h => rsvpIds.Contains(h.RsvpId))
                .OrderByDescending(h => h.ChangedAt)
                .Select(h => new { h.RsvpId, h.ActorType })
                .ToListAsync(ct))
                .GroupBy(h => h.RsvpId)
                .ToDictionary(g => g.Key, g => g.First().ActorType);

        var rsvpRows = rsvps
            .Select(r => new SummaryRsvpRow(
                r.Id,
                r.ReceptionInvitationId,
                r.Status,
                r.ConfirmedPartySize,
                r.MaybePartySize,
                historyActors.GetValueOrDefault(r.Id, "WEDDING_GUEST")))
            .ToArray();

        var pendingRequests = invitationIds.Length == 0
            ? []
            : await db.Set<RsvpChangeRequest>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == weddingId && invitationIds.Contains(c.ReceptionInvitationId) && c.Status == RsvpChangeRequest.Pending)
                .Select(c => new SummaryPendingRequestRow(c.ReceptionInvitationId, c.Reason, c.Payload))
                .ToListAsync(ct);

        var checkIns = invitationIds.Length == 0
            ? []
            : await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == weddingId
                    && EF.Property<Guid?>(c, "ReceptionId") == receptionId
                    && c.Guest.ArchivedAt == null
                    && invitationIds.Contains(c.Guest.ReceptionInvitationId))
                .Select(c => new SummaryCheckInRow(
                    c.GuestId,
                    c.Guest.ReceptionInvitationId,
                    c.Kind,
                    c.CheckInMethod,
                    c.OriginalRsvpStatus,
                    c.ExceptionReason))
                .ToListAsync(ct);

        var arrivals = await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.WeddingId == weddingId && a.ReceptionId == receptionId && a.DeletedAt == null)
            .Select(a => new SummaryArrivalRow(a.Status, a.PeopleCount))
            .ToListAsync(ct);

        var tables = await db.Set<SeatingTable>().IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.WeddingId == weddingId && EF.Property<Guid?>(t, "ReceptionId") == receptionId)
            .OrderBy(t => t.Row).ThenBy(t => t.Column).ThenBy(t => t.Name)
            .Select(t => new SummaryTableRow(t.Id, t.Name, t.Side, t.Group, t.Capacity, t.IsReserve, t.ReserveOpenedAt, t.IsExtraEmergency, t.EmergencyReserveReason))
            .ToListAsync(ct);
        var tableIds = tables.Select(t => t.Id).ToArray();
        var assignments = tableIds.Length == 0
            ? []
            : await db.Set<SeatAssignment>().IgnoreQueryFilters().AsNoTracking()
                .Where(a => tableIds.Contains(a.TableId))
                .Select(a => new SummarySeatAssignmentRow(a.TableId, a.GuestId))
                .ToListAsync(ct);

        var gifts = await db.Set<Gift>().AsNoTracking()
            .Where(g => g.WeddingId == weddingId
                && (EF.Property<Guid?>(g, "ReceptionId") == receptionId
                    || (EF.Property<Guid?>(g, "ReceptionId") == null && g.ReceptionInvitationId.HasValue && invitationIds.Contains(g.ReceptionInvitationId.Value))))
            .Select(g => new SummaryGiftRow(g.Method, g.Status, g.AmountExpected, g.AmountReceived, g.ExpiresAt))
            .ToListAsync(ct);

        var unmatchedTransactions = await db.Set<GiftTransaction>().AsNoTracking()
            .Where(t => t.WeddingId == weddingId && (t.Status == GiftTransaction.Unmatched || t.Status == GiftTransaction.Duplicate))
            .Select(t => t.Amount)
            .ToListAsync(ct);

        var baseline = await SeatingBaselinePersistence.ReadScopedAsync(db, weddingId, receptionId, true, null, ct);
        InviteMe.Application.Features.Seating.Planning.SeatingComparisonSummaryDto? baselineComparison = null;
        if (baseline is not null)
        {
            var currentSnapshot = await SeatingBaselinePersistence.BuildReceptionSnapshotIgnoringFiltersAsync(db, weddingId, receptionId, ct);
            baselineComparison = InviteMe.Application.Features.Seating.Planning.SeatingComparisonEngine.Compare(baseline, currentSnapshot).Summary;
        }

        var header = new PostReceptionHeaderDto(
            row.Id,
            row.WeddingId,
            row.Name,
            row.Status,
            row.StartsAt,
            row.EndsAt,
            row.Timezone,
            row.VenueName,
            row.VenueAddress,
            row.FinalizedAt,
            row.FinalizedBy,
            finalizerName,
            row.Version,
            row.InvitationTitle,
            row.WelcomeAt,
            row.MapUrl);

        var invitationRows = invitations
            .Select(i => new SummaryInvitationRow(i.Id, InvitationProfile.SharedGroup(i.Members)))
            .ToArray();

        return PostReceptionSummaryCalculator.Compute(new PostReceptionSummaryInput(
            clock.GetUtcNow(),
            header,
            row.MaxCapacity,
            invitationRows,
            guests,
            rsvpRows,
            pendingRequests,
            checkIns,
            arrivals,
            tables,
            assignments,
            gifts,
            unmatchedTransactions,
            baselineComparison));
    }
}

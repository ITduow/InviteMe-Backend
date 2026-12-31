using System.Data;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Audit;
using InviteMe.Domain.CheckIn;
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
                .Where(c => c.WeddingId == weddingId && invitationIds.Contains(c.GuestId) && c.Status == RsvpChangeRequest.Pending)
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
            var requested = TryReadPartySize(req.Payload);
            var reserved = existingSlots.GetValueOrDefault(req.GuestId);
            if (requested > reserved) extraPlaces += requested - reserved;
        }

        return new ReceptionFinalizationPreviewDto(
            row.Id,
            row.Name,
            row.Version,
            pendingRequests.Count,
            extraPlaces,
            pendingArrivals.Count,
            pendingArrivals.Sum(),
            pendingJobs,
            row.InvitationTitle);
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
        var invitationGroup = invitations.ToDictionary(
            i => i.Id,
            i => InvitationProfile.SharedGroup(i.Members));

        var slots = invitationIds.Length == 0
            ? []
            : await db.Set<Guest>().AsNoTracking()
                .Where(p => p.WeddingId == weddingId && p.ArchivedAt == null && invitationIds.Contains(p.ReceptionInvitationId))
                .Select(p => new { p.Id, InvitationId = p.ReceptionInvitationId, ParticipantId = (Guid?)p.Id,
                    Role = db.Set<GuestCheckIn>().IgnoreQueryFilters().Any(c => c.PersonGuestId == p.Id && c.GuestId == p.ReceptionInvitationId && c.Kind == CheckInKind.WalkIn) ? "WALK_IN" : "MEMBER", p.AttendanceStatus })
                .ToListAsync(ct);

        // Walk-ins and counter-added companions are reported as arrived walk-ins, not as invited or unanswered guests.
        var addedAtCounter = (await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.WeddingId == weddingId && c.PersonGuestId != null &&
                (c.Kind == CheckInKind.WalkIn || c.Kind == CheckInKind.InvitedCompanion))
            .Select(c => c.PersonGuestId!.Value)
            .ToListAsync(ct)).ToHashSet();
        var walkInOnly = slots.GroupBy(s => s.InvitationId).Where(g => g.All(s => s.Role == "WALK_IN")).Select(g => g.Key).ToHashSet();
        slots = slots.Where(s => s.Role != "WALK_IN" && !addedAtCounter.Contains(s.Id)).ToList();
        invitations = invitations.Where(i => !walkInOnly.Contains(i.Id)).ToList();

        var rsvps = invitationIds.Length == 0
            ? []
            : await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.WeddingId == weddingId && invitationIds.Contains(r.GuestId))
                .Select(r => new { r.Id, r.GuestId, r.Status, r.ConfirmedPartySize, r.MaybePartySize })
                .ToListAsync(ct);
        var rsvpByInvitation = rsvps.ToDictionary(r => r.GuestId);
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

        var pendingRequests = invitationIds.Length == 0
            ? []
            : await db.Set<RsvpChangeRequest>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == weddingId && invitationIds.Contains(c.GuestId) && c.Status == RsvpChangeRequest.Pending)
                .Select(c => new { c.GuestId, c.Reason, c.Payload })
                .ToListAsync(ct);

        var checkIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.WeddingId == weddingId && EF.Property<Guid?>(c, "ReceptionId") == receptionId)
            .Select(c => new { c.Id, c.GuestId, c.PlaceId, c.ParticipantId, c.Kind, c.CheckInMethod, c.OriginalRsvpStatus, c.PersonGuestId })
            .ToListAsync(ct);

        var arrivals = await db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.WeddingId == weddingId && a.ReceptionId == receptionId && a.DeletedAt == null)
            .Select(a => new { a.Status, a.PeopleCount, a.TableId, a.SeatNumbers })
            .ToListAsync(ct);

        var tables = await db.Set<SeatingTable>().IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.WeddingId == weddingId && EF.Property<Guid?>(t, "ReceptionId") == receptionId)
            .OrderBy(t => t.Row).ThenBy(t => t.Column).ThenBy(t => t.Name)
            .Select(t => new { t.Id, t.Name, t.Side, t.Group, t.Capacity, t.IsReserve, t.ReserveOpenedAt, t.IsExtraEmergency, t.EmergencyReserveReason })
            .ToListAsync(ct);
        var tableIds = tables.Select(t => t.Id).ToArray();
        var assignments = tableIds.Length == 0
            ? []
            : await db.Set<SeatAssignment>().IgnoreQueryFilters().AsNoTracking()
                .Where(a => tableIds.Contains(a.TableId))
                .Select(a => new { a.TableId, a.PlaceId })
                .ToListAsync(ct);

        var gifts = await db.Set<Gift>().AsNoTracking()
            .Where(g => g.WeddingId == weddingId
                && (EF.Property<Guid?>(g, "ReceptionId") == receptionId
                    || (EF.Property<Guid?>(g, "ReceptionId") == null && g.GuestId.HasValue && invitationIds.Contains(g.GuestId.Value))))
            .Select(g => new { g.Method, g.Status, g.AmountExpected, g.AmountReceived })
            .ToListAsync(ct);

        var unmatchedTransactions = await db.Set<GiftTransaction>().AsNoTracking()
            .Where(t => t.WeddingId == weddingId && (t.Status == GiftTransaction.Unmatched || t.Status == GiftTransaction.Duplicate))
            .Select(t => t.Amount)
            .ToListAsync(ct);

        // --- Metrics computation ---
        var slotCountByInvitation = slots.GroupBy(s => s.InvitationId).ToDictionary(g => g.Key, g => g.Count());
        var invitedPlaces = slots.Count;
        var namedInvitedPlaces = slots.Count(s => s.ParticipantId != null);
        var unnamedInvitedPlaces = invitedPlaces - namedInvitedPlaces;

        var attendingPlaces = 0;
        var maybePlaces = 0;
        var declinedPlaces = 0;
        var notRespondedPlaces = 0;
        var attendingParties = 0;
        var maybeParties = 0;
        var declinedParties = 0;
        var notRespondedParties = 0;
        var onlineParties = 0;
        var onlinePlaces = 0;
        var manualParties = 0;
        var manualPlaces = 0;

        foreach (var inv in invitations)
        {
            var invPlaces = slotCountByInvitation.GetValueOrDefault(inv.Id);
            if (!rsvpByInvitation.TryGetValue(inv.Id, out var rsvp) || rsvp.Status == "PENDING")
            {
                notRespondedParties++;
                notRespondedPlaces += invPlaces;
                continue;
            }

            switch (rsvp.Status)
            {
                case "ATTENDING":
                    attendingParties++;
                    var confirmed = Math.Min(invPlaces, Math.Max(0, rsvp.ConfirmedPartySize));
                    var maybe = Math.Min(invPlaces - confirmed, Math.Max(0, rsvp.MaybePartySize));
                    attendingPlaces += confirmed;
                    maybePlaces += maybe;
                    declinedPlaces += Math.Max(0, invPlaces - confirmed - maybe);
                    break;
                case "MAYBE":
                    maybeParties++;
                    var maybeCount = rsvp.MaybePartySize > 0 ? Math.Min(invPlaces, rsvp.MaybePartySize) : invPlaces;
                    maybePlaces += maybeCount;
                    declinedPlaces += Math.Max(0, invPlaces - maybeCount);
                    break;
                case "DECLINED":
                    declinedParties++;
                    declinedPlaces += invPlaces;
                    break;
                default:
                    notRespondedParties++;
                    notRespondedPlaces += invPlaces;
                    break;
            }

            var actorType = historyActors.GetValueOrDefault(rsvp.Id, "WEDDING_GUEST");
            if (actorType == "USER")
            {
                manualParties++;
                manualPlaces += invPlaces;
            }
            else
            {
                onlineParties++;
                onlinePlaces += invPlaces;
            }
        }

        var extraPlacesPending = 0;
        foreach (var req in pendingRequests)
        {
            if (req.Reason != RsvpChangeRequest.ExtraPeopleReason) continue;
            var reserved = slotCountByInvitation.GetValueOrDefault(req.GuestId);
            var requested = TryReadPartySize(req.Payload);
            if (requested > reserved) extraPlacesPending += requested - reserved;
        }

        var checkedInTotal = checkIns.Count;
        var invitedPrimary = checkIns.Count(c => c.Kind == CheckInKind.Invited);
        var invitedCompanion = checkIns.Count(c => c.Kind == CheckInKind.InvitedCompanion);
        var walkIn = checkIns.Count(c => c.Kind == CheckInKind.WalkIn);
        var methodCounterVerified = checkIns.Count(c => c.CheckInMethod == CheckInMethod.CounterVerified);
        var methodNormal = checkedInTotal - methodCounterVerified;
        var unassignedSlotCheckIns = checkIns.Count(c => c.ParticipantId is null);

        var invitedCheckIns = checkIns.Where(c => c.Kind != CheckInKind.WalkIn && !addedAtCounter.Contains(c.PersonGuestId ?? c.PlaceId)).ToArray();
        var confirmedAndCheckedIn = invitedCheckIns.Count(c => c.OriginalRsvpStatus == "ATTENDING");
        var confirmedWithoutCheckIn = Math.Max(0, attendingPlaces - confirmedAndCheckedIn);
        double? confirmedCheckInRate = attendingPlaces > 0 ? Math.Round((double)confirmedAndCheckedIn / attendingPlaces, 4) : null;
        var unplannedFromMaybe = invitedCheckIns.Count(c => c.OriginalRsvpStatus == "MAYBE");
        var unplannedFromNotResponded = invitedCheckIns.Count(c => c.OriginalRsvpStatus is "NOT_RESPONDED" or null);
        var unplannedFromDeclined = invitedCheckIns.Count(c => c.OriginalRsvpStatus == "DECLINED");

        var convertedOfficialArrivalsExcluded = arrivals.Count(a => a.Status == ReceptionArrivalRecord.Official);
        var exceptionEntries = arrivals.Where(a => a.Status == ReceptionArrivalRecord.ExceptionEntry).ToArray();
        var waitingArrivals = arrivals.Where(a => a.Status == ReceptionArrivalRecord.Waiting).ToArray();
        var notAdmittedArrivals = arrivals.Where(a => a.Status == ReceptionArrivalRecord.NotAdmitted).ToArray();
        var exceptionAdmittedPeople = exceptionEntries.Sum(a => a.PeopleCount);

        var arrivalOnly = arrivals.Where(a => a.Status == ReceptionArrivalRecord.WalkInAdmitted).ToArray();
        var arrivalOnlyPeople = arrivalOnly.Sum(a => a.PeopleCount);
        var arrivalSeatsByTable = arrivalOnly.Where(a => a.TableId.HasValue).GroupBy(a => a.TableId!.Value).ToDictionary(g => g.Key, g => g.Sum(a => a.SeatNumbers.Length));
        var arrivalSeats = arrivalSeatsByTable.Values.Sum();
        var actualEnteredTotal = checkedInTotal + exceptionAdmittedPeople + arrivalOnlyPeople;
        double? capacityUtilizationRate = row.MaxCapacity is { } maxCap && maxCap > 0
            ? Math.Round((double)actualEnteredTotal / maxCap, 4)
            : null;
        var varianceVsConfirmed = actualEnteredTotal - attendingPlaces;

        // Seating breakdown
        var checkedInPlaceIds = checkIns.Select(c => c.PersonGuestId ?? c.PlaceId).ToHashSet();
        var assignedPlaceIds = assignments.Select(a => a.PlaceId).ToHashSet();
        var checkedInWithAssignedSeat = checkIns.Count(c => assignedPlaceIds.Contains(c.PersonGuestId ?? c.PlaceId)) + arrivalSeats;
        var checkedInWithoutSeat = checkedInTotal + arrivalOnlyPeople - checkedInWithAssignedSeat;
        var allocatedByTable = assignments.GroupBy(a => a.TableId).ToDictionary(g => g.Key, g => g.Count());
        var checkedInByTable = assignments
            .Where(a => checkedInPlaceIds.Contains(a.PlaceId))
            .GroupBy(a => a.TableId)
            .ToDictionary(g => g.Key, g => g.Count());
        var configuredSeats = tables.Sum(t => t.Capacity);
        var allocatedSeats = assignments.Count + arrivalSeats;
        var tableRows = tables.Select(t => new PostReceptionTableRowDto(
            t.Id,
            t.Name,
            t.Side,
            t.Group,
            t.Capacity,
            allocatedByTable.GetValueOrDefault(t.Id) + arrivalSeatsByTable.GetValueOrDefault(t.Id),
            checkedInByTable.GetValueOrDefault(t.Id) + arrivalSeatsByTable.GetValueOrDefault(t.Id),
            t.IsReserve, t.ReserveOpenedAt.HasValue, arrivalSeatsByTable.GetValueOrDefault(t.Id), t.IsExtraEmergency, t.EmergencyReserveReason)).ToArray();

        // Guest group breakdown
        var checkedInByInvitation = invitedCheckIns
            .GroupBy(c => c.GuestId).ToDictionary(g => g.Key, g => g.Count());
        var groupBuckets = new Dictionary<GuestGroupKind, (int Invited, int Confirmed, int Maybe, int Declined, int NotResponded, int CheckedIn)>();
        foreach (var inv in invitations)
        {
            var grp = invitationGroup[inv.Id];
            var cur = groupBuckets.GetValueOrDefault(grp);
            var invPlaces = slotCountByInvitation.GetValueOrDefault(inv.Id);
            var ci = checkedInByInvitation.GetValueOrDefault(inv.Id);

            int c = 0, m = 0, d = 0, nr = 0;
            if (!rsvpByInvitation.TryGetValue(inv.Id, out var rsvp) || rsvp.Status == "PENDING")
            {
                nr = invPlaces;
            }
            else if (rsvp.Status == "ATTENDING")
            {
                c = Math.Min(invPlaces, Math.Max(0, rsvp.ConfirmedPartySize));
                m = Math.Min(invPlaces - c, Math.Max(0, rsvp.MaybePartySize));
                d = Math.Max(0, invPlaces - c - m);
            }
            else if (rsvp.Status == "MAYBE")
            {
                m = rsvp.MaybePartySize > 0 ? Math.Min(invPlaces, rsvp.MaybePartySize) : invPlaces;
                d = Math.Max(0, invPlaces - m);
            }
            else if (rsvp.Status == "DECLINED")
            {
                d = invPlaces;
            }
            else
            {
                nr = invPlaces;
            }

            groupBuckets[grp] = (
                cur.Invited + invPlaces,
                cur.Confirmed + c,
                cur.Maybe + m,
                cur.Declined + d,
                cur.NotResponded + nr,
                cur.CheckedIn + ci);
        }

        var guestGroupRows = groupBuckets
            .OrderByDescending(kv => kv.Value.Invited)
            .ThenBy(kv => kv.Key)
            .Select(kv => new PostReceptionGroupRowDto(
                kv.Key,
                kv.Value.Invited,
                kv.Value.Confirmed,
                kv.Value.Maybe,
                kv.Value.Declined,
                kv.Value.NotResponded,
                kv.Value.CheckedIn,
                kv.Value.Confirmed > 0 ? Math.Round((double)kv.Value.CheckedIn / kv.Value.Confirmed, 4) : null,
                kv.Value.CheckedIn - kv.Value.Confirmed))
            .ToArray();

        // Gift summary
        var nonCancelledGifts = gifts.Where(g => g.Status != Gift.Cancelled).ToArray();
        var cashOrTransfer = nonCancelledGifts.Count(g => g.Method is Gift.Cash or Gift.Transfer or Gift.Qr);
        var physical = nonCancelledGifts.Count(g => g.Method == Gift.Item);
        var confirmedAmount = nonCancelledGifts.Where(g => g.Status == Gift.Paid)
            .Sum(g => g.AmountReceived ?? g.AmountExpected ?? 0);
        var pendingGifts = nonCancelledGifts.Where(g => g.Status is Gift.Pending or Gift.Claimed).ToArray();
        var pendingAmount = pendingGifts.Sum(g => g.AmountExpected ?? 0);

        var baseline = await SeatingBaselinePersistence.ReadScopedAsync(db, weddingId, receptionId, true, null, ct);
        InviteMe.Application.Features.Seating.Planning.SeatingComparisonSummaryDto? baselineComparison = null;
        if (baseline is not null)
        {
            var currentSnapshot = await SeatingBaselinePersistence.BuildReceptionSnapshotIgnoringFiltersAsync(db, weddingId, receptionId, ct);
            baselineComparison = InviteMe.Application.Features.Seating.Planning.SeatingComparisonEngine.Compare(baseline, currentSnapshot).Summary;
        }

        return new PostReceptionSummaryDto(
            new PostReceptionHeaderDto(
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
                row.MapUrl),
            new PostReceptionOverviewDto(
                row.MaxCapacity,
                invitations.Count,
                invitedPlaces,
                namedInvitedPlaces,
                unnamedInvitedPlaces,
                attendingPlaces,
                checkedInTotal,
                exceptionAdmittedPeople,
                actualEnteredTotal,
                capacityUtilizationRate,
                varianceVsConfirmed,
                confirmedCheckInRate),
            new PostReceptionRsvpDto(
                attendingPlaces,
                maybePlaces,
                declinedPlaces,
                notRespondedPlaces,
                attendingParties,
                maybeParties,
                declinedParties,
                notRespondedParties,
                confirmedAndCheckedIn,
                confirmedWithoutCheckIn,
                confirmedCheckInRate,
                unplannedFromMaybe,
                unplannedFromNotResponded,
                unplannedFromDeclined,
                onlineParties,
                onlinePlaces,
                manualParties,
                manualPlaces,
                notRespondedParties,
                notRespondedPlaces,
                pendingRequests.Count,
                extraPlacesPending),
            new PostReceptionCheckInDto(
                checkedInTotal,
                invitedPrimary,
                invitedCompanion,
                walkIn,
                methodCounterVerified,
                unassignedSlotCheckIns,
                methodNormal,
                methodCounterVerified,
                convertedOfficialArrivalsExcluded,
                exceptionEntries.Length,
                exceptionAdmittedPeople,
                waitingArrivals.Length,
                waitingArrivals.Sum(a => a.PeopleCount),
                notAdmittedArrivals.Length,
                notAdmittedArrivals.Sum(a => a.PeopleCount), arrivalOnlyPeople),
            new PostReceptionSeatingDto(
                tables.Count,
                configuredSeats,
                allocatedSeats,
                Math.Max(0, configuredSeats - allocatedSeats),
                checkedInWithAssignedSeat,
                checkedInWithoutSeat,
                row.MaxCapacity is { } cap ? cap - allocatedSeats : null,
                allocatedSeats - actualEnteredTotal,
                tableRows,
                tables.Count(t => t.IsReserve && !t.IsExtraEmergency),
                tables.Count(t => t.IsReserve && !t.IsExtraEmergency && t.ReserveOpenedAt.HasValue),
                tables.Count(t => t.IsReserve && t.IsExtraEmergency),
                baselineComparison),
            guestGroupRows,
            new PostReceptionGiftDto(
                nonCancelledGifts.Length,
                cashOrTransfer,
                physical,
                confirmedAmount,
                pendingGifts.Length,
                pendingAmount,
                unmatchedTransactions.Count,
                unmatchedTransactions.Sum()));
    }

    private static int TryReadPartySize(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.TryGetProperty("partySize", out var ps) && ps.TryGetInt32(out var v1)) return v1;
            if (root.TryGetProperty("PartySize", out var ps2) && ps2.TryGetInt32(out var v2)) return v2;
        }
        catch (JsonException) { }
        return 0;
    }
}

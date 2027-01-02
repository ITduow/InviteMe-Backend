using System.Text.Json;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;

namespace InviteMe.Application.Features.Weddings.Receptions;

public sealed record SummaryInvitationRow(Guid Id, GuestGroupKind SharedGroup);

public sealed record SummaryGuestRow(
    Guid Id,
    Guid InvitationId,
    GuestGroupKind Group,
    string AttendanceStatus,
    string Origin);

public sealed record SummaryRsvpRow(
    Guid Id,
    Guid InvitationId,
    string Status,
    int ConfirmedPartySize,
    int MaybePartySize,
    string LastActorType);

public sealed record SummaryPendingRequestRow(Guid InvitationId, string Reason, string Payload);

public sealed record SummaryCheckInRow(
    Guid GuestId,
    Guid InvitationId,
    string Kind,
    string? CheckInMethod,
    string? OriginalRsvpStatus,
    string? ExceptionReason);

public sealed record SummaryArrivalRow(string Status, int PeopleCount);

public sealed record SummaryTableRow(
    Guid Id,
    string Name,
    string? Side,
    GuestGroupKind? Group,
    int Capacity,
    bool IsReserve,
    DateTimeOffset? ReserveOpenedAt,
    bool IsExtraEmergency,
    string? EmergencyReserveReason);

public sealed record SummarySeatAssignmentRow(Guid TableId, Guid GuestId);

public sealed record SummaryGiftRow(
    string Method,
    string Status,
    long? AmountExpected,
    long? AmountReceived,
    DateTimeOffset ExpiresAt);

public sealed record PostReceptionSummaryInput(
    DateTimeOffset Now,
    PostReceptionHeaderDto Header,
    int? MaxCapacity,
    IReadOnlyList<SummaryInvitationRow> Invitations,
    IReadOnlyList<SummaryGuestRow> Guests,
    IReadOnlyList<SummaryRsvpRow> Rsvps,
    IReadOnlyList<SummaryPendingRequestRow> PendingChangeRequests,
    IReadOnlyList<SummaryCheckInRow> CheckIns,
    IReadOnlyList<SummaryArrivalRow> Arrivals,
    IReadOnlyList<SummaryTableRow> Tables,
    IReadOnlyList<SummarySeatAssignmentRow> Assignments,
    IReadOnlyList<SummaryGiftRow> Gifts,
    IReadOnlyList<long> UnmatchedTransactionAmounts,
    SeatingComparisonSummaryDto? BaselineComparison);

public static class PostReceptionSummaryCalculator
{
    public static PostReceptionSummaryDto Compute(PostReceptionSummaryInput input)
    {
        var activeGuestById = input.Guests.ToDictionary(g => g.Id);

        // Exclude synthetic demo check-ins and any check-ins belonging to archived/missing guests.
        var realCheckIns = input.CheckIns
            .Where(c => c.ExceptionReason != DemoMarkers.CheckIn && activeGuestById.ContainsKey(c.GuestId))
            .ToArray();

        var addedAtCounterIds = realCheckIns
            .Where(c => c.Kind is CheckInKind.WalkIn or CheckInKind.InvitedCompanion)
            .Select(c => c.GuestId)
            .Concat(input.Guests.Where(g => g.Origin == GuestOrigin.WalkIn).Select(g => g.Id))
            .ToHashSet();

        var walkInOnlyInvitationIds = input.Guests
            .GroupBy(g => g.InvitationId)
            .Where(group => group.All(g => g.Origin == GuestOrigin.WalkIn || addedAtCounterIds.Contains(g.Id)))
            .Select(group => group.Key)
            .ToHashSet();

        var invitedInvitations = input.Invitations
            .Where(inv => !walkInOnlyInvitationIds.Contains(inv.Id))
            .ToArray();

        var invitedSlots = input.Guests
            .Where(g => g.Origin != GuestOrigin.WalkIn && !addedAtCounterIds.Contains(g.Id) && !walkInOnlyInvitationIds.Contains(g.InvitationId))
            .ToArray();

        var slotsByInvitation = invitedSlots
            .GroupBy(s => s.InvitationId)
            .ToDictionary(g => g.Key, g => g.ToArray());
        var rsvpByInvitation = input.Rsvps.ToDictionary(r => r.InvitationId);

        var invitedPlaces = invitedSlots.Length;
        var namedInvitedPlaces = invitedSlots.Length;

        var attendingPlaces = invitedSlots.Count(s => s.AttendanceStatus == "ATTENDING");
        var maybePlaces = invitedSlots.Count(s => s.AttendanceStatus == "MAYBE");
        var declinedPlaces = invitedSlots.Count(s => s.AttendanceStatus == "DECLINED");
        var notRespondedPlaces = invitedPlaces - attendingPlaces - maybePlaces - declinedPlaces;

        var attendingParties = 0;
        var maybeParties = 0;
        var declinedParties = 0;
        var notRespondedParties = 0;
        var onlineParties = 0;
        var onlinePlaces = 0;
        var manualParties = 0;
        var manualPlaces = 0;
        var notRespondedSourcePlaces = 0;

        foreach (var inv in invitedInvitations)
        {
            var invSlots = slotsByInvitation.GetValueOrDefault(inv.Id) ?? [];
            var respondedInInv = invSlots.Count(s => s.AttendanceStatus is "ATTENDING" or "MAYBE" or "DECLINED");
            var pendingInInv = invSlots.Length - respondedInInv;

            if (!rsvpByInvitation.TryGetValue(inv.Id, out var rsvp) || rsvp.Status == "PENDING" || respondedInInv == 0)
            {
                notRespondedParties++;
                notRespondedSourcePlaces += invSlots.Length;
                continue;
            }

            switch (rsvp.Status)
            {
                case "ATTENDING":
                    attendingParties++;
                    break;
                case "MAYBE":
                    maybeParties++;
                    break;
                case "DECLINED":
                    declinedParties++;
                    break;
                default:
                    notRespondedParties++;
                    notRespondedSourcePlaces += invSlots.Length;
                    continue;
            }

            if (rsvp.LastActorType == "USER")
            {
                manualParties++;
                manualPlaces += respondedInInv;
            }
            else
            {
                onlineParties++;
                onlinePlaces += respondedInInv;
            }

            // Members inside a partially-responded invitation who are still PENDING belong in NotRespondedSourcePlaces
            // so OnlinePlaces + ManualPlaces + NotRespondedSourcePlaces == InvitedPlaces always holds.
            notRespondedSourcePlaces += pendingInInv;
        }

        var extraPlacesPending = 0;
        foreach (var req in input.PendingChangeRequests)
        {
            if (req.Reason != RsvpChangeRequest.ExtraPeopleReason) continue;
            var reserved = slotsByInvitation.TryGetValue(req.InvitationId, out var arr) ? arr.Length : 0;
            var requested = TryReadPartySize(req.Payload);
            if (requested > reserved) extraPlacesPending += requested - reserved;
        }

        var checkedInTotal = realCheckIns.Length;
        var invitedPrimary = realCheckIns.Count(c => c.Kind == CheckInKind.Invited);
        var invitedCompanion = realCheckIns.Count(c => c.Kind == CheckInKind.InvitedCompanion);
        var walkIn = realCheckIns.Count(c => c.Kind == CheckInKind.WalkIn);
        var methodCounterVerified = realCheckIns.Count(c => c.CheckInMethod == CheckInMethod.CounterVerified);
        var methodNormal = checkedInTotal - methodCounterVerified;

        var invitedCheckIns = realCheckIns
            .Where(c => c.Kind == CheckInKind.Invited && !addedAtCounterIds.Contains(c.GuestId))
            .ToArray();
        var invitedCheckInByGuestId = invitedCheckIns.ToDictionary(c => c.GuestId);

        static string EffectiveOriginalStatus(SummaryCheckInRow checkIn, SummaryGuestRow guest) =>
            checkIn.OriginalRsvpStatus is "ATTENDING" or "MAYBE" or "DECLINED" or "NOT_RESPONDED"
                ? checkIn.OriginalRsvpStatus
                : guest.AttendanceStatus switch
                {
                    "ATTENDING" => "ATTENDING",
                    "MAYBE" => "MAYBE",
                    "DECLINED" => "DECLINED",
                    _ => "NOT_RESPONDED"
                };

        var confirmedAndCheckedIn = 0;
        var unplannedFromMaybe = 0;
        var unplannedFromNotResponded = 0;
        var unplannedFromDeclined = 0;

        foreach (var checkIn in invitedCheckIns)
        {
            var effective = EffectiveOriginalStatus(checkIn, activeGuestById[checkIn.GuestId]);
            switch (effective)
            {
                case "ATTENDING":
                    confirmedAndCheckedIn++;
                    break;
                case "MAYBE":
                    unplannedFromMaybe++;
                    break;
                case "DECLINED":
                    unplannedFromDeclined++;
                    break;
                default:
                    unplannedFromNotResponded++;
                    break;
            }
        }

        var confirmedWithoutCheckIn = Math.Max(0, attendingPlaces - confirmedAndCheckedIn);
        double? confirmedCheckInRate = attendingPlaces > 0
            ? Math.Round((double)confirmedAndCheckedIn / attendingPlaces, 4)
            : null;

        var convertedOfficialArrivalsExcluded = input.Arrivals.Count(a => a.Status == ReceptionArrivalRecord.Official);
        var exceptionEntries = input.Arrivals.Where(a => a.Status == ReceptionArrivalRecord.ExceptionEntry).ToArray();
        var waitingArrivals = input.Arrivals.Where(a => a.Status == ReceptionArrivalRecord.Waiting).ToArray();
        var notAdmittedArrivals = input.Arrivals.Where(a => a.Status == ReceptionArrivalRecord.NotAdmitted).ToArray();
        var exceptionAdmittedPeople = exceptionEntries.Sum(a => a.PeopleCount);

        var actualEnteredTotal = checkedInTotal + exceptionAdmittedPeople;
        double? capacityUtilizationRate = input.MaxCapacity is { } maxCap && maxCap > 0
            ? Math.Round((double)actualEnteredTotal / maxCap, 4)
            : null;
        var varianceVsConfirmed = actualEnteredTotal - attendingPlaces;

        // Seating breakdown — only count assignments for active guests
        var validAssignments = input.Assignments
            .Where(a => activeGuestById.ContainsKey(a.GuestId))
            .ToArray();
        var checkedInGuestIds = realCheckIns.Select(c => c.GuestId).ToHashSet();
        var assignedGuestIds = validAssignments.Select(a => a.GuestId).ToHashSet();
        var checkedInWithAssignedSeat = realCheckIns.Count(c => assignedGuestIds.Contains(c.GuestId));
        // Exception entries have no seat assignment on the floor plan, so include them in CheckedInWithoutSeat
        // so CheckedInWithAssignedSeat + CheckedInWithoutSeat == ActualEnteredTotal.
        var checkedInWithoutSeat = (checkedInTotal - checkedInWithAssignedSeat) + exceptionAdmittedPeople;

        var allocatedByTable = validAssignments.GroupBy(a => a.TableId).ToDictionary(g => g.Key, g => g.Count());
        var checkedInByTable = validAssignments
            .Where(a => checkedInGuestIds.Contains(a.GuestId))
            .GroupBy(a => a.TableId)
            .ToDictionary(g => g.Key, g => g.Count());
        var walkInByTable = validAssignments
            .Where(a => addedAtCounterIds.Contains(a.GuestId))
            .GroupBy(a => a.TableId)
            .ToDictionary(g => g.Key, g => g.Count());

        var configuredSeats = input.Tables.Sum(t => t.Capacity);
        var allocatedSeats = validAssignments.Length;
        var tableRows = input.Tables.Select(t => new PostReceptionTableRowDto(
            t.Id,
            t.Name,
            t.Side,
            t.Group,
            t.Capacity,
            allocatedByTable.GetValueOrDefault(t.Id),
            checkedInByTable.GetValueOrDefault(t.Id),
            t.IsReserve,
            t.ReserveOpenedAt.HasValue,
            walkInByTable.GetValueOrDefault(t.Id),
            t.IsExtraEmergency,
            t.EmergencyReserveReason)).ToArray();

        var activeTablesWithCheckedIn = tableRows.Count(t => t.CheckedIn > 0);

        // Guest group breakdown — computed per individual invited guest so sums match RsvpAnalysis 100%
        var groupBuckets = new Dictionary<GuestGroupKind, (int Invited, int Confirmed, int Maybe, int Declined, int NotResponded, int CheckedInInvited, int ConfirmedAndCheckedIn)>();
        foreach (var slot in invitedSlots)
        {
            var grp = slot.Group;
            var cur = groupBuckets.GetValueOrDefault(grp);
            var isConfirmed = slot.AttendanceStatus == "ATTENDING";
            var isMaybe = slot.AttendanceStatus == "MAYBE";
            var isDeclined = slot.AttendanceStatus == "DECLINED";
            var isNotResponded = !isConfirmed && !isMaybe && !isDeclined;

            var hasCheckIn = invitedCheckInByGuestId.TryGetValue(slot.Id, out var checkIn);
            var isConfirmedCheckedIn = hasCheckIn && EffectiveOriginalStatus(checkIn!, slot) == "ATTENDING";

            groupBuckets[grp] = (
                cur.Invited + 1,
                cur.Confirmed + (isConfirmed ? 1 : 0),
                cur.Maybe + (isMaybe ? 1 : 0),
                cur.Declined + (isDeclined ? 1 : 0),
                cur.NotResponded + (isNotResponded ? 1 : 0),
                cur.CheckedInInvited + (hasCheckIn ? 1 : 0),
                cur.ConfirmedAndCheckedIn + (isConfirmedCheckedIn ? 1 : 0));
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
                kv.Value.CheckedInInvited,
                kv.Value.Confirmed > 0 ? Math.Round((double)kv.Value.ConfirmedAndCheckedIn / kv.Value.Confirmed, 4) : null,
                kv.Value.CheckedInInvited - kv.Value.Confirmed,
                kv.Value.ConfirmedAndCheckedIn))
            .ToArray();

        // Gift summary — exclude cancelled AND 24h-expired QR gifts from PendingReconciliationCount
        var nonCancelledGifts = input.Gifts.Where(g => g.Status != Gift.Cancelled).ToArray();
        var cashOrTransfer = nonCancelledGifts.Count(g => g.Method is Gift.Cash or Gift.Transfer or Gift.Qr);
        var physical = nonCancelledGifts.Count(g => g.Method == Gift.Item);
        var confirmedAmount = nonCancelledGifts
            .Where(g => g.Status == Gift.Paid)
            .Sum(g => g.AmountReceived ?? g.AmountExpected ?? 0);
        var pendingGifts = nonCancelledGifts
            .Where(g => Gift.ResolveDisplayStatus(g.Method, g.Status, g.ExpiresAt, input.Now) is Gift.Pending or Gift.Claimed)
            .ToArray();
        var pendingAmount = pendingGifts.Sum(g => g.AmountExpected ?? 0);

        return new PostReceptionSummaryDto(
            input.Header,
            new PostReceptionOverviewDto(
                input.MaxCapacity,
                invitedInvitations.Length,
                invitedPlaces,
                namedInvitedPlaces,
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
                notRespondedSourcePlaces,
                input.PendingChangeRequests.Count,
                extraPlacesPending),
            new PostReceptionCheckInDto(
                checkedInTotal,
                invitedPrimary,
                invitedCompanion,
                walkIn,
                methodCounterVerified,
                methodNormal,
                methodCounterVerified,
                convertedOfficialArrivalsExcluded,
                exceptionEntries.Length,
                exceptionAdmittedPeople,
                waitingArrivals.Length,
                waitingArrivals.Sum(a => a.PeopleCount),
                notAdmittedArrivals.Length,
                notAdmittedArrivals.Sum(a => a.PeopleCount),
                0),
            new PostReceptionSeatingDto(
                input.Tables.Count,
                configuredSeats,
                allocatedSeats,
                Math.Max(0, configuredSeats - allocatedSeats),
                checkedInWithAssignedSeat,
                checkedInWithoutSeat,
                input.MaxCapacity is { } cap ? cap - allocatedSeats : null,
                allocatedSeats - actualEnteredTotal,
                tableRows,
                input.Tables.Count(t => t.IsReserve && !t.IsExtraEmergency),
                input.Tables.Count(t => t.IsReserve && !t.IsExtraEmergency && t.ReserveOpenedAt.HasValue),
                input.Tables.Count(t => t.IsReserve && t.IsExtraEmergency),
                input.BaselineComparison,
                activeTablesWithCheckedIn),
            guestGroupRows,
            new PostReceptionGiftDto(
                nonCancelledGifts.Length,
                cashOrTransfer,
                physical,
                confirmedAmount,
                pendingGifts.Length,
                pendingAmount,
                input.UnmatchedTransactionAmounts.Count,
                input.UnmatchedTransactionAmounts.Sum()));
    }

    public static int TryReadPartySize(string payload)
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

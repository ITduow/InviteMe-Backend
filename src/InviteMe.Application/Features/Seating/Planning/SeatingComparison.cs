using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;

namespace InviteMe.Application.Features.Seating.Planning;

public static class SeatChangeKind
{
    public const string Unchanged = "UNCHANGED";
    public const string MovedTable = "MOVED_TABLE";
    public const string AddedNew = "ADDED_NEW";
    public const string RemovedOrReleased = "REMOVED_OR_RELEASED";
}

public static class TableComparisonStatus
{
    public const string Unchanged = "UNCHANGED";
    public const string Modified = "MODIFIED";
    public const string MergedEmpty = "MERGED_EMPTY";
    public const string OpenedReserve = "OPENED_RESERVE";
    public const string ExtraEmergency = "EXTRA_EMERGENCY";
}

public sealed record CaptureSeatingBaseline(bool ConfirmOverwrite = false);

public sealed record SeatingBaselineMetaDto(
    DateTimeOffset CapturedAt,
    Guid? CapturedBy,
    string Trigger,
    int SourcePlanVersion);

public sealed record SeatingBaselineTableDto(
    Guid Id,
    string Name,
    int Capacity,
    GuestGroupKind? Group,
    string? Side,
    int? Row,
    int? Column,
    bool IsReserve,
    DateTimeOffset? ReserveOpenedAt,
    bool IsExtraEmergency);

public sealed record SeatingBaselineAssignmentDto(
    Guid GuestId,
    Guid ReceptionInvitationId,
    string DisplayName,
    string InvitationName,
    string? Side,
    GuestGroupKind? Group,
    Guid TableId,
    string TableName,
    int SeatNumber);

public sealed record SeatingBaselineSnapshotPayload(
    IReadOnlyList<SeatingBaselineTableDto> Tables,
    IReadOnlyList<SeatingBaselineAssignmentDto> Assignments,
    int BrideTablesPerRow,
    int GroomTablesPerRow,
    CanvasLayout? CanvasLayout);

public sealed record SeatingBaselineDto(
    Guid WeddingId,
    SeatingBaselineMetaDto Meta,
    SeatingBaselineSnapshotPayload Snapshot);

public sealed record SeatingComparisonSummaryDto(
    bool HasBaseline,
    DateTimeOffset? CapturedAt,
    string? Trigger,
    int PlannedSeatedCount,
    int OfficialSeatedCount,
    int ActualCheckedInCount,
    int StayedAtPlannedTableCount,
    double? AdherenceRate,
    int MovedTableCount,
    int NewlySeatedCount,
    int RemovedOrReleasedCount,
    int NoShowCount,
    int PlannedActiveTables,
    int OfficialActiveTables,
    int OpenedReserveTables,
    int MergedEmptyTables);

public sealed record SeatingTableComparisonDto(
    Guid TableId,
    string TableName,
    string? Side,
    GuestGroupKind? Group,
    int Capacity,
    bool IsReserve,
    bool IsExtraEmergency,
    int PlannedCount,
    int OfficialCount,
    int CheckedInCount,
    int StayedCount,
    int MovedInCount,
    int MovedOutCount,
    int NewlyAddedCount,
    string Status);

public sealed record SeatingGuestComparisonDto(
    Guid? GuestId,
    Guid? ArrivalId,
    Guid? ReceptionInvitationId,
    string DisplayName,
    string InvitationName,
    string? Side,
    GuestGroupKind? Group,
    Guid? PlannedTableId,
    string? PlannedTableName,
    int? PlannedSeatNumber,
    Guid? OfficialTableId,
    string? OfficialTableName,
    int? OfficialSeatNumber,
    bool IsCheckedIn,
    bool IsWalkIn,
    string ChangeKind);

public sealed record SeatingComparisonDto(
    Guid WeddingId,
    SeatingBaselineMetaDto? Baseline,
    SeatingComparisonSummaryDto Summary,
    IReadOnlyList<SeatingTableComparisonDto> Tables,
    IReadOnlyList<SeatingGuestComparisonDto> Guests);

public static class SeatingComparisonEngine
{
    public static SeatingBaselineSnapshotPayload BuildSnapshotPayload(PlanningSeatingDto plan)
    {
        var guestsById = plan.Guests.ToDictionary(g => g.Id);
        var placesById = plan.Places.ToDictionary(p => p.Id);
        var tablesById = plan.Tables.ToDictionary(t => t.Id);

        var tables = plan.Tables.Select(t => new SeatingBaselineTableDto(
            t.Id,
            t.Name,
            t.Capacity,
            t.Group,
            t.Side,
            t.Row,
            t.Column,
            t.IsReserve,
            t.ReserveOpenedAt,
            t.IsExtraEmergency)).ToArray();

        var assignments = plan.Assignments
            .Where(a => tablesById.ContainsKey(a.TableId))
            .Select(a =>
            {
                placesById.TryGetValue(a.GuestId, out var place);
                var guest = place is not null && guestsById.TryGetValue(place.ReceptionInvitationId, out var g) ? g : null;
                var table = tablesById[a.TableId];
                var displayName = ResolveDisplayName(place, guest);
                var invitationName = ResolveInvitationName(guest);
                return new SeatingBaselineAssignmentDto(
                    a.GuestId,
                    place?.ReceptionInvitationId ?? Guid.Empty,
                    displayName,
                    invitationName,
                    guest?.Side,
                    guest?.Group,
                    a.TableId,
                    table.Name,
                    a.SeatNumber);
            })
            .OrderBy(a => a.TableName, StringComparer.Ordinal)
            .ThenBy(a => a.SeatNumber)
            .ToArray();

        return new SeatingBaselineSnapshotPayload(
            tables,
            assignments,
            plan.BrideTablesPerRow,
            plan.GroomTablesPerRow,
            plan.CanvasLayout);
    }

    public static SeatingComparisonDto Compare(
        SeatingBaselineDto? baseline,
        PlanningSeatingDto current)
    {
        var guestsById = current.Guests.ToDictionary(g => g.Id);
        var placesById = current.Places.ToDictionary(p => p.Id);
        var currentTablesById = current.Tables.ToDictionary(t => t.Id);
        var currentAssignmentsByPlace = current.Assignments.ToDictionary(a => a.GuestId);
        var arrivalSeats = current.ArrivalSeats ?? [];

        if (baseline is null)
        {
            var currentSeatedCount = current.Assignments.Count + arrivalSeats.Count;
            var currentCheckedIn = current.Assignments.Count(a => placesById.TryGetValue(a.GuestId, out var p) && p.IsCheckedIn)
                                   + arrivalSeats.Count;
            var tableCountById = current.Assignments.GroupBy(a => a.TableId).ToDictionary(g => g.Key, g => g.Count());
            var arrivalCountById = arrivalSeats.GroupBy(a => a.TableId).ToDictionary(g => g.Key, g => g.Count());
            var activeOfficialTables = current.Tables.Count(t =>
                tableCountById.GetValueOrDefault(t.Id) + arrivalCountById.GetValueOrDefault(t.Id) > 0);

            var noBaselineSummary = new SeatingComparisonSummaryDto(
                HasBaseline: false,
                CapturedAt: null,
                Trigger: null,
                PlannedSeatedCount: 0,
                OfficialSeatedCount: currentSeatedCount,
                ActualCheckedInCount: currentCheckedIn,
                StayedAtPlannedTableCount: 0,
                AdherenceRate: null,
                MovedTableCount: 0,
                NewlySeatedCount: 0,
                RemovedOrReleasedCount: 0,
                NoShowCount: 0,
                PlannedActiveTables: 0,
                OfficialActiveTables: activeOfficialTables,
                OpenedReserveTables: current.Tables.Count(t => t.IsReserve && !t.IsExtraEmergency && t.ReserveOpenedAt.HasValue),
                MergedEmptyTables: 0);

            return new SeatingComparisonDto(current.WeddingId, null, noBaselineSummary, [], []);
        }

        var baselineTablesById = baseline.Snapshot.Tables.ToDictionary(t => t.Id);
        var baselineAssignmentsByPlace = baseline.Snapshot.Assignments
            .GroupBy(a => a.GuestId)
            .ToDictionary(g => g.Key, g => g.First());

        var guestRows = new List<SeatingGuestComparisonDto>();

        var stayedCount = 0;
        var movedCount = 0;
        var newlySeatedCount = 0;
        var removedCount = 0;
        var noShowCount = 0;

        var tableStayed = new Dictionary<Guid, int>();
        var tableMovedIn = new Dictionary<Guid, int>();
        var tableMovedOut = new Dictionary<Guid, int>();
        var tableNewlyAdded = new Dictionary<Guid, int>();

        static void Inc(Dictionary<Guid, int> map, Guid id) =>
            map[id] = map.GetValueOrDefault(id) + 1;

        // 1. Evaluate every person who was seated in the baseline plan
        foreach (var baseAssign in baseline.Snapshot.Assignments)
        {
            placesById.TryGetValue(baseAssign.GuestId, out var currentPlace);
            var currentGuest = currentPlace is not null && guestsById.TryGetValue(currentPlace.ReceptionInvitationId, out var g) ? g : null;
            var isCheckedIn = currentPlace?.IsCheckedIn == true;
            var displayName = currentPlace is not null ? ResolveDisplayName(currentPlace, currentGuest) : baseAssign.DisplayName;
            var invitationName = currentGuest is not null ? ResolveInvitationName(currentGuest) : baseAssign.InvitationName;
            var side = currentGuest?.Side ?? baseAssign.Side;
            var group = currentGuest?.Group ?? baseAssign.Group;

            if (currentAssignmentsByPlace.TryGetValue(baseAssign.GuestId, out var currAssign) &&
                currentTablesById.TryGetValue(currAssign.TableId, out var currTable))
            {
                var isDeclinedOrReleased = currentPlace is not null && !isCheckedIn && (currentPlace.IsDeclined || currentPlace.SeatReleased);
                if (isDeclinedOrReleased)
                {
                    removedCount++;
                    Inc(tableMovedOut, baseAssign.TableId);
                    guestRows.Add(new SeatingGuestComparisonDto(
                        baseAssign.GuestId,
                        null,
                        currentPlace!.ReceptionInvitationId,
                        displayName,
                        invitationName,
                        side,
                        group,
                        baseAssign.TableId,
                        baseAssign.TableName,
                        baseAssign.SeatNumber,
                        currTable.Id,
                        currTable.Name,
                        currAssign.SeatNumber,
                        false,
                        false,
                        SeatChangeKind.RemovedOrReleased));
                }
                else if (currAssign.TableId == baseAssign.TableId)
                {
                    stayedCount++;
                    if (!isCheckedIn) noShowCount++;
                    Inc(tableStayed, currTable.Id);
                    guestRows.Add(new SeatingGuestComparisonDto(
                        baseAssign.GuestId,
                        null,
                        currentPlace?.ReceptionInvitationId ?? baseAssign.ReceptionInvitationId,
                        displayName,
                        invitationName,
                        side,
                        group,
                        baseAssign.TableId,
                        baseAssign.TableName,
                        baseAssign.SeatNumber,
                        currTable.Id,
                        currTable.Name,
                        currAssign.SeatNumber,
                        isCheckedIn,
                        false,
                        SeatChangeKind.Unchanged));
                }
                else
                {
                    movedCount++;
                    if (!isCheckedIn) noShowCount++;
                    Inc(tableMovedOut, baseAssign.TableId);
                    Inc(tableMovedIn, currTable.Id);
                    guestRows.Add(new SeatingGuestComparisonDto(
                        baseAssign.GuestId,
                        null,
                        currentPlace?.ReceptionInvitationId ?? baseAssign.ReceptionInvitationId,
                        displayName,
                        invitationName,
                        side,
                        group,
                        baseAssign.TableId,
                        baseAssign.TableName,
                        baseAssign.SeatNumber,
                        currTable.Id,
                        currTable.Name,
                        currAssign.SeatNumber,
                        isCheckedIn,
                        false,
                        SeatChangeKind.MovedTable));
                }
            }
            else
            {
                removedCount++;
                Inc(tableMovedOut, baseAssign.TableId);
                guestRows.Add(new SeatingGuestComparisonDto(
                    baseAssign.GuestId,
                    null,
                    currentPlace?.ReceptionInvitationId ?? baseAssign.ReceptionInvitationId,
                    displayName,
                    invitationName,
                    side,
                    group,
                    baseAssign.TableId,
                    baseAssign.TableName,
                    baseAssign.SeatNumber,
                    null,
                    null,
                    null,
                    isCheckedIn,
                    false,
                    SeatChangeKind.RemovedOrReleased));
            }
        }

        // 2. Evaluate regular places seated AFTER baseline capture
        foreach (var currAssign in current.Assignments)
        {
            if (baselineAssignmentsByPlace.ContainsKey(currAssign.GuestId)) continue;
            if (!currentTablesById.TryGetValue(currAssign.TableId, out var currTable)) continue;

            placesById.TryGetValue(currAssign.GuestId, out var currentPlace);
            var currentGuest = currentPlace is not null && guestsById.TryGetValue(currentPlace.ReceptionInvitationId, out var g) ? g : null;
            var isCheckedIn = currentPlace?.IsCheckedIn == true;
            if (currentPlace is not null && !isCheckedIn && (currentPlace.IsDeclined || currentPlace.SeatReleased))
                continue;

            newlySeatedCount++;
            Inc(tableNewlyAdded, currTable.Id);
            guestRows.Add(new SeatingGuestComparisonDto(
                currAssign.GuestId,
                null,
                currentPlace?.ReceptionInvitationId,
                ResolveDisplayName(currentPlace, currentGuest),
                ResolveInvitationName(currentGuest),
                currentGuest?.Side,
                currentGuest?.Group,
                null,
                null,
                null,
                currTable.Id,
                currTable.Name,
                currAssign.SeatNumber,
                isCheckedIn,
                currentPlace?.IsWalkIn == true,
                SeatChangeKind.AddedNew));
        }

        // 3. Evaluate walk-in / arrival-only seats placed on tables
        foreach (var arrival in arrivalSeats)
        {
            if (!currentTablesById.TryGetValue(arrival.TableId, out var currTable)) continue;
            newlySeatedCount++;
            Inc(tableNewlyAdded, currTable.Id);
            guestRows.Add(new SeatingGuestComparisonDto(
                null,
                arrival.ArrivalId,
                null,
                string.IsNullOrWhiteSpace(arrival.GuestName) ? "Khách phát sinh" : arrival.GuestName,
                "Khách vãng lai",
                null,
                null,
                null,
                null,
                null,
                currTable.Id,
                currTable.Name,
                arrival.SeatNumber,
                true,
                true,
                SeatChangeKind.AddedNew));
        }

        // 4. Build per-table comparison across union of baseline & current tables
        var baselineCountByTable = baseline.Snapshot.Assignments
            .GroupBy(a => a.TableId)
            .ToDictionary(g => g.Key, g => g.Count());
        var officialCountByTable = new Dictionary<Guid, int>();
        var checkedInCountByTable = new Dictionary<Guid, int>();

        foreach (var a in current.Assignments)
        {
            placesById.TryGetValue(a.GuestId, out var p);
            if (p is not null && !p.IsCheckedIn && (p.IsDeclined || p.SeatReleased)) continue;
            Inc(officialCountByTable, a.TableId);
            if (p?.IsCheckedIn == true) Inc(checkedInCountByTable, a.TableId);
        }
        foreach (var arrival in arrivalSeats)
        {
            Inc(officialCountByTable, arrival.TableId);
            Inc(checkedInCountByTable, arrival.TableId);
        }

        var allTableIds = baselineTablesById.Keys.Union(currentTablesById.Keys).ToArray();
        var tableRows = new List<SeatingTableComparisonDto>(allTableIds.Length);

        foreach (var tableId in allTableIds)
        {
            baselineTablesById.TryGetValue(tableId, out var baseTable);
            currentTablesById.TryGetValue(tableId, out var currTable);

            var name = currTable?.Name ?? baseTable!.Name;
            var side = currTable?.Side ?? baseTable?.Side;
            var group = currTable?.Group ?? baseTable?.Group;
            var capacity = currTable?.Capacity ?? baseTable!.Capacity;
            var isReserve = currTable?.IsReserve ?? baseTable!.IsReserve;
            var isExtraEmergency = currTable?.IsExtraEmergency ?? baseTable!.IsExtraEmergency;
            var reserveOpenedNow = currTable?.ReserveOpenedAt.HasValue == true;
            var reserveOpenedAtBaseline = baseTable?.ReserveOpenedAt.HasValue == true;

            var planned = baselineCountByTable.GetValueOrDefault(tableId);
            var official = officialCountByTable.GetValueOrDefault(tableId);
            var checkedIn = checkedInCountByTable.GetValueOrDefault(tableId);
            var stayed = tableStayed.GetValueOrDefault(tableId);
            var movedIn = tableMovedIn.GetValueOrDefault(tableId);
            var movedOut = tableMovedOut.GetValueOrDefault(tableId);
            var newlyAdded = tableNewlyAdded.GetValueOrDefault(tableId);

            string status;
            if (isExtraEmergency && baseTable is null)
            {
                status = TableComparisonStatus.ExtraEmergency;
            }
            else if (isReserve && !reserveOpenedAtBaseline && (reserveOpenedNow || official > 0))
            {
                status = TableComparisonStatus.OpenedReserve;
            }
            else if (planned > 0 && official == 0)
            {
                status = TableComparisonStatus.MergedEmpty;
            }
            else if (movedIn > 0 || movedOut > 0 || newlyAdded > 0)
            {
                status = TableComparisonStatus.Modified;
            }
            else
            {
                status = TableComparisonStatus.Unchanged;
            }

            tableRows.Add(new SeatingTableComparisonDto(
                tableId,
                name,
                side,
                group,
                capacity,
                isReserve,
                isExtraEmergency,
                planned,
                official,
                checkedIn,
                stayed,
                movedIn,
                movedOut,
                newlyAdded,
                status));
        }

        var orderedTables = tableRows
            .OrderBy(t => t.IsReserve ? 1 : 0)
            .ThenBy(t => t.Side == "GROOM" ? 0 : t.Side == "BRIDE" ? 1 : 2)
            .ThenBy(t => t.TableName, StringComparer.Ordinal)
            .ToArray();

        var orderedGuests = guestRows
            .OrderBy(g => ChangeSortRank(g.ChangeKind))
            .ThenBy(g => g.OfficialTableName ?? g.PlannedTableName ?? "", StringComparer.Ordinal)
            .ThenBy(g => g.OfficialSeatNumber ?? g.PlannedSeatNumber ?? int.MaxValue)
            .ThenBy(g => g.DisplayName, StringComparer.Ordinal)
            .ToArray();

        var plannedSeatedCount = baseline.Snapshot.Assignments.Count;
        var officialSeatedCount = officialCountByTable.Values.Sum();
        var actualCheckedInCount = checkedInCountByTable.Values.Sum();
        double? adherenceRate = plannedSeatedCount > 0
            ? Math.Round(stayedCount * 100.0 / plannedSeatedCount, 1)
            : null;

        var summary = new SeatingComparisonSummaryDto(
            HasBaseline: true,
            CapturedAt: baseline.Meta.CapturedAt,
            Trigger: baseline.Meta.Trigger,
            PlannedSeatedCount: plannedSeatedCount,
            OfficialSeatedCount: officialSeatedCount,
            ActualCheckedInCount: actualCheckedInCount,
            StayedAtPlannedTableCount: stayedCount,
            AdherenceRate: adherenceRate,
            MovedTableCount: movedCount,
            NewlySeatedCount: newlySeatedCount,
            RemovedOrReleasedCount: removedCount,
            NoShowCount: noShowCount,
            PlannedActiveTables: orderedTables.Count(t => t.PlannedCount > 0),
            OfficialActiveTables: orderedTables.Count(t => t.OfficialCount > 0),
            OpenedReserveTables: orderedTables.Count(t => t.Status is TableComparisonStatus.OpenedReserve or TableComparisonStatus.ExtraEmergency),
            MergedEmptyTables: orderedTables.Count(t => t.Status == TableComparisonStatus.MergedEmpty));

        return new SeatingComparisonDto(
            current.WeddingId,
            baseline.Meta,
            summary,
            orderedTables,
            orderedGuests);
    }

    private static int ChangeSortRank(string kind) => kind switch
    {
        SeatChangeKind.MovedTable => 0,
        SeatChangeKind.AddedNew => 1,
        SeatChangeKind.RemovedOrReleased => 2,
        _ => 3
    };

    private static string ResolveDisplayName(PlanningSeatingPlace? place, PlanningGuestDto? guest) =>
        place?.Person?.FullName
        ?? (place?.Position == 1 ? guest?.RecipientName : $"Người đi kèm {place?.Position}")
        ?? "Chưa có tên";

    private static string ResolveInvitationName(PlanningGuestDto? guest) =>
        guest is null
            ? ""
            : string.IsNullOrWhiteSpace(guest.Honorific)
                ? guest.RecipientName
                : $"{guest.Honorific.Trim()} {guest.RecipientName}";
}

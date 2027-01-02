using InviteMe.Application.Common.Errors;

namespace InviteMe.Application.Features.Seating.Planning;

public static class SeatConflictResolution
{
    public const string EmptyOnly = "EMPTY_ONLY";
    public const string ReleaseDeclined = "RELEASE_DECLINED";
    public const string SwapUnarrived = "SWAP_UNARRIVED";
    public const string DisplaceUnarrived = "DISPLACE_UNARRIVED";

    public static bool IsValid(string? value) =>
        value is EmptyOnly or ReleaseDeclined or SwapUnarrived or DisplaceUnarrived;
}

public sealed record CounterSeatOccupant(
    Guid? GuestId,
    bool IsArrivalSeat,
    bool IsCheckedIn,
    bool IsDeclined,
    bool IsSeatReleased);

public sealed record CounterSeatReassignPlanInput(
    IReadOnlyList<Guid> MovingGuestIds,
    Guid TargetTableId,
    int TargetTableCapacity,
    IReadOnlyList<int>? RequestedSeatNumbers,
    string ConflictResolution,
    bool ConfirmSwapCheckedIn,
    IReadOnlyDictionary<Guid, (Guid TableId, int SeatNumber)> CurrentAssignmentsByGuest,
    IReadOnlyDictionary<int, CounterSeatOccupant> TargetTableOccupantsBySeat);

public sealed record CounterSeatReassignPlanResult(
    IReadOnlyList<(Guid GuestId, Guid TableId, int SeatNumber)> NewAssignments,
    IReadOnlyList<Guid> RemovedAssignmentGuestIds,
    IReadOnlyList<Guid> SwappedTargetGuestIds,
    IReadOnlyList<Guid> ReleasedDeclinedGuestIds,
    IReadOnlyList<Guid> DisplacedUnarrivedGuestIds);

public static class CounterSeatReassignmentEngine
{
    public static CounterSeatReassignPlanResult BuildPlan(CounterSeatReassignPlanInput input)
    {
        if (input.MovingGuestIds.Count == 0)
            throw Rule("SEAT_REASSIGN_GUESTS_REQUIRED", "Chọn ít nhất 1 khách để đổi chỗ.");

        var resolution = string.IsNullOrWhiteSpace(input.ConflictResolution)
            ? SeatConflictResolution.EmptyOnly
            : input.ConflictResolution;
        if (!SeatConflictResolution.IsValid(resolution))
            throw Rule("INVALID_CONFLICT_RESOLUTION", "Chế độ xử lý ghế không hợp lệ.");

        var movingSet = input.MovingGuestIds.ToHashSet();

        // Determine target seat numbers (explicitly chosen or auto-picked in priority order).
        IReadOnlyList<int> chosenSeats;
        if (input.RequestedSeatNumbers is { Count: > 0 } requested)
        {
            if (requested.Count != input.MovingGuestIds.Count ||
                requested.Distinct().Count() != requested.Count ||
                requested.Any(n => n < 1 || n > input.TargetTableCapacity))
            {
                throw Rule("SEAT_UNAVAILABLE", "Ghế chọn không hợp lệ hoặc nằm ngoài sức chứa của bàn.");
            }
            chosenSeats = requested;
        }
        else
        {
            chosenSeats = PickTargetSeats(input, movingSet, resolution);
        }

        // Old seats freed by moving guests that are NOT being reused on the target table.
        var chosenTargetSeatSet = chosenSeats.ToHashSet();
        var freedOldSeats = new Queue<(Guid TableId, int SeatNumber)>();
        foreach (var movingId in input.MovingGuestIds)
        {
            if (!input.CurrentAssignmentsByGuest.TryGetValue(movingId, out var oldSeat)) continue;
            if (oldSeat.TableId == input.TargetTableId && chosenTargetSeatSet.Contains(oldSeat.SeatNumber))
                continue;
            freedOldSeats.Enqueue(oldSeat);
        }

        var newAssignments = new List<(Guid GuestId, Guid TableId, int SeatNumber)>();
        var removedGuests = new HashSet<Guid>(input.MovingGuestIds.Where(input.CurrentAssignmentsByGuest.ContainsKey));
        var swappedTargets = new List<Guid>();
        var releasedDeclined = new List<Guid>();
        var displacedUnarrived = new List<Guid>();

        for (var i = 0; i < input.MovingGuestIds.Count; i++)
        {
            var movingId = input.MovingGuestIds[i];
            var seatNum = chosenSeats[i];

            if (input.TargetTableOccupantsBySeat.TryGetValue(seatNum, out var occupant) &&
                (occupant.IsArrivalSeat || (occupant.GuestId.HasValue && !movingSet.Contains(occupant.GuestId.Value))))
            {
                if (occupant.IsArrivalSeat || !occupant.GuestId.HasValue)
                    throw Rule("SEAT_UNAVAILABLE", $"Ghế {seatNum} đang được giữ cho khách tại quầy.");

                var targetGuestId = occupant.GuestId.Value;

                if (occupant.IsCheckedIn)
                {
                    if (resolution != SeatConflictResolution.SwapUnarrived || !input.ConfirmSwapCheckedIn)
                    {
                        throw Rule(
                            "TARGET_GUEST_ALREADY_CHECKED_IN",
                            "Khách tại ghế đích đã check-in và đang ngồi tại bàn. Không thể đẩy ra hàng chờ; chỉ có thể hoán đổi khi cả hai bên đã đồng ý.");
                    }
                    if (freedOldSeats.Count == 0)
                        throw Rule("SWAP_REQUIRES_SEATED", "Khách cần đổi chưa có ghế cũ để hoán đổi với khách đang ngồi tại bàn.");

                    var swapDest = freedOldSeats.Dequeue();
                    removedGuests.Add(targetGuestId);
                    swappedTargets.Add(targetGuestId);
                    newAssignments.Add((targetGuestId, swapDest.TableId, swapDest.SeatNumber));
                }
                else if (occupant.IsDeclined || occupant.IsSeatReleased)
                {
                    if (resolution == SeatConflictResolution.EmptyOnly)
                        throw Rule("SEAT_UNAVAILABLE", $"Ghế {seatNum} đang có tên khách đã từ chối. Chọn chế độ giải phóng ghế để tiếp tục.");

                    removedGuests.Add(targetGuestId);
                    releasedDeclined.Add(targetGuestId);
                }
                else
                {
                    // Unarrived ATTENDING / MAYBE / PENDING guest
                    if (resolution is SeatConflictResolution.EmptyOnly or SeatConflictResolution.ReleaseDeclined)
                        throw Rule("SEAT_UNAVAILABLE", $"Ghế {seatNum} đã xếp cho khách chưa đến. Chọn Hoán đổi hoặc Đưa khách chưa đến ra hàng chờ.");

                    if (resolution == SeatConflictResolution.SwapUnarrived)
                    {
                        if (freedOldSeats.Count == 0)
                            throw Rule("SWAP_REQUIRES_SEATED", "Khách cần đổi chưa có ghế cũ để hoán đổi. Hãy chọn chế độ Đưa khách chưa đến ra hàng chờ.");

                        var swapDest = freedOldSeats.Dequeue();
                        removedGuests.Add(targetGuestId);
                        swappedTargets.Add(targetGuestId);
                        newAssignments.Add((targetGuestId, swapDest.TableId, swapDest.SeatNumber));
                    }
                    else
                    {
                        // DisplaceUnarrived
                        removedGuests.Add(targetGuestId);
                        displacedUnarrived.Add(targetGuestId);
                    }
                }
            }

            newAssignments.Add((movingId, input.TargetTableId, seatNum));
        }

        return new CounterSeatReassignPlanResult(
            newAssignments,
            removedGuests.ToArray(),
            swappedTargets,
            releasedDeclined,
            displacedUnarrived);
    }

    private static IReadOnlyList<int> PickTargetSeats(
        CounterSeatReassignPlanInput input,
        HashSet<Guid> movingSet,
        string resolution)
    {
        var needed = input.MovingGuestIds.Count;
        var emptySeats = new List<int>();
        var declinedSeats = new List<int>();
        var unarrivedSeats = new List<int>();

        for (var seat = 1; seat <= input.TargetTableCapacity; seat++)
        {
            if (!input.TargetTableOccupantsBySeat.TryGetValue(seat, out var occ) ||
                (!occ.IsArrivalSeat && occ.GuestId.HasValue && movingSet.Contains(occ.GuestId.Value)))
            {
                emptySeats.Add(seat);
            }
            else if (!occ.IsArrivalSeat && occ.GuestId.HasValue && !occ.IsCheckedIn)
            {
                if (occ.IsDeclined || occ.IsSeatReleased)
                    declinedSeats.Add(seat);
                else
                    unarrivedSeats.Add(seat);
            }
        }

        var picked = new List<int>(needed);
        picked.AddRange(emptySeats.Take(needed));

        if (picked.Count < needed && resolution is SeatConflictResolution.ReleaseDeclined or SeatConflictResolution.SwapUnarrived or SeatConflictResolution.DisplaceUnarrived)
            picked.AddRange(declinedSeats.Take(needed - picked.Count));

        if (picked.Count < needed && resolution is SeatConflictResolution.SwapUnarrived or SeatConflictResolution.DisplaceUnarrived)
        {
            var availableForSwap = resolution == SeatConflictResolution.SwapUnarrived
                ? input.MovingGuestIds.Count(id => input.CurrentAssignmentsByGuest.TryGetValue(id, out var s) && s.TableId != input.TargetTableId)
                : unarrivedSeats.Count;
            var canTake = Math.Min(needed - picked.Count, availableForSwap);
            picked.AddRange(unarrivedSeats.Take(canTake));
        }

        if (picked.Count < needed)
            throw Rule("TABLE_FULL", "Bàn đích không đủ ghế phù hợp cho nhóm khách này.");

        return picked;
    }

    private static ApplicationProblemException Rule(string code, string detail) =>
        new(ProblemKind.BusinessRule, code, detail);
}

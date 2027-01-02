using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class CounterSeatReassignmentTests
{
    private static readonly Guid WeddingId = Guid.NewGuid();
    private static readonly Guid TableA = Guid.NewGuid();
    private static readonly Guid TableB = Guid.NewGuid();

    [Fact]
    public void MoveToEmptySeat_MovesSingleOrGroupCleanly()
    {
        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();

        var result = CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
            MovingGuestIds: [g1, g2],
            TargetTableId: TableB,
            TargetTableCapacity: 10,
            RequestedSeatNumbers: [3, 4],
            ConflictResolution: SeatConflictResolution.EmptyOnly,
            ConfirmSwapCheckedIn: false,
            CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>
            {
                [g1] = (TableA, 1),
                [g2] = (TableA, 2)
            },
            TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
            {
                [1] = new(Guid.NewGuid(), false, IsCheckedIn: true, IsDeclined: false, IsSeatReleased: false)
            }));

        Assert.Equal([(g1, TableB, 3), (g2, TableB, 4)], result.NewAssignments);
        Assert.Equal([g1, g2], result.RemovedAssignmentGuestIds);
        Assert.Empty(result.SwappedTargetGuestIds);
        Assert.Empty(result.ReleasedDeclinedGuestIds);
        Assert.Empty(result.DisplacedUnarrivedGuestIds);
    }

    [Fact]
    public void MoveIntoDeclinedSeat_ReleasesDeclinedGuestWithoutSwapping()
    {
        var moving = Guid.NewGuid();
        var declined = Guid.NewGuid();

        var result = CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
            MovingGuestIds: [moving],
            TargetTableId: TableB,
            TargetTableCapacity: 10,
            RequestedSeatNumbers: [2],
            ConflictResolution: SeatConflictResolution.ReleaseDeclined,
            ConfirmSwapCheckedIn: false,
            CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>
            {
                [moving] = (TableA, 5)
            },
            TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
            {
                [2] = new(declined, false, IsCheckedIn: false, IsDeclined: true, IsSeatReleased: false)
            }));

        Assert.Equal([(moving, TableB, 2)], result.NewAssignments);
        Assert.Equal([declined], result.ReleasedDeclinedGuestIds);
        Assert.Empty(result.SwappedTargetGuestIds);
        Assert.Empty(result.DisplacedUnarrivedGuestIds);
    }

    [Fact]
    public void SwapWithUnarrivedGuest_ExchangesSeatsSoNeitherGuestLosesAChair()
    {
        var checkedInGuest = Guid.NewGuid();
        var unarrivedGuest = Guid.NewGuid();

        var result = CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
            MovingGuestIds: [checkedInGuest],
            TargetTableId: TableB,
            TargetTableCapacity: 10,
            RequestedSeatNumbers: [6],
            ConflictResolution: SeatConflictResolution.SwapUnarrived,
            ConfirmSwapCheckedIn: false,
            CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>
            {
                [checkedInGuest] = (TableA, 3)
            },
            TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
            {
                [6] = new(unarrivedGuest, false, IsCheckedIn: false, IsDeclined: false, IsSeatReleased: false)
            }));

        Assert.Contains((checkedInGuest, TableB, 6), result.NewAssignments);
        Assert.Contains((unarrivedGuest, TableA, 3), result.NewAssignments);
        Assert.Equal([unarrivedGuest], result.SwappedTargetGuestIds);
        Assert.Empty(result.DisplacedUnarrivedGuestIds);
    }

    [Fact]
    public void SwapWithUnarrivedGuest_WhenMovingGuestHasNoOldSeat_ThrowsSwapRequiresSeated()
    {
        var unseatedMoving = Guid.NewGuid();
        var unarrivedTarget = Guid.NewGuid();

        var err = Assert.Throws<ApplicationProblemException>(() =>
            CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
                MovingGuestIds: [unseatedMoving],
                TargetTableId: TableB,
                TargetTableCapacity: 10,
                RequestedSeatNumbers: [2],
                ConflictResolution: SeatConflictResolution.SwapUnarrived,
                ConfirmSwapCheckedIn: false,
                CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>(),
                TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
                {
                    [2] = new(unarrivedTarget, false, IsCheckedIn: false, IsDeclined: false, IsSeatReleased: false)
                })));

        Assert.Equal("SWAP_REQUIRES_SEATED", err.Code);
    }

    [Fact]
    public void DisplaceUnarrivedGuest_MovesUnseatedGuestInAndMarksTargetForAlert()
    {
        var unseatedMoving = Guid.NewGuid();
        var unarrivedTarget = Guid.NewGuid();

        var result = CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
            MovingGuestIds: [unseatedMoving],
            TargetTableId: TableB,
            TargetTableCapacity: 10,
            RequestedSeatNumbers: [2],
            ConflictResolution: SeatConflictResolution.DisplaceUnarrived,
            ConfirmSwapCheckedIn: false,
            CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>(),
            TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
            {
                [2] = new(unarrivedTarget, false, IsCheckedIn: false, IsDeclined: false, IsSeatReleased: false)
            }));

        Assert.Equal([(unseatedMoving, TableB, 2)], result.NewAssignments);
        Assert.Equal([unarrivedTarget], result.DisplacedUnarrivedGuestIds);
        Assert.Empty(result.SwappedTargetGuestIds);
    }

    [Fact]
    public void CheckedInTargetGuest_CannotBeDisplaced_AndRequiresExplicitConfirmationToSwap()
    {
        var moving = Guid.NewGuid();
        var alreadySeatedCheckedIn = Guid.NewGuid();

        // 1. Displacing a checked-in guest is strictly forbidden
        var displaceErr = Assert.Throws<ApplicationProblemException>(() =>
            CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
                MovingGuestIds: [moving],
                TargetTableId: TableB,
                TargetTableCapacity: 10,
                RequestedSeatNumbers: [4],
                ConflictResolution: SeatConflictResolution.DisplaceUnarrived,
                ConfirmSwapCheckedIn: true,
                CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>
                {
                    [moving] = (TableA, 1)
                },
                TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
                {
                    [4] = new(alreadySeatedCheckedIn, false, IsCheckedIn: true, IsDeclined: false, IsSeatReleased: false)
                })));
        Assert.Equal("TARGET_GUEST_ALREADY_CHECKED_IN", displaceErr.Code);

        // 2. Swapping without ConfirmSwapCheckedIn=true is refused
        var swapWithoutConfirm = Assert.Throws<ApplicationProblemException>(() =>
            CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
                MovingGuestIds: [moving],
                TargetTableId: TableB,
                TargetTableCapacity: 10,
                RequestedSeatNumbers: [4],
                ConflictResolution: SeatConflictResolution.SwapUnarrived,
                ConfirmSwapCheckedIn: false,
                CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>
                {
                    [moving] = (TableA, 1)
                },
                TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
                {
                    [4] = new(alreadySeatedCheckedIn, false, IsCheckedIn: true, IsDeclined: false, IsSeatReleased: false)
                })));
        Assert.Equal("TARGET_GUEST_ALREADY_CHECKED_IN", swapWithoutConfirm.Code);

        // 3. Swapping WITH ConfirmSwapCheckedIn=true succeeds
        var swapped = CounterSeatReassignmentEngine.BuildPlan(new CounterSeatReassignPlanInput(
            MovingGuestIds: [moving],
            TargetTableId: TableB,
            TargetTableCapacity: 10,
            RequestedSeatNumbers: [4],
            ConflictResolution: SeatConflictResolution.SwapUnarrived,
            ConfirmSwapCheckedIn: true,
            CurrentAssignmentsByGuest: new Dictionary<Guid, (Guid TableId, int SeatNumber)>
            {
                [moving] = (TableA, 1)
            },
            TargetTableOccupantsBySeat: new Dictionary<int, CounterSeatOccupant>
            {
                [4] = new(alreadySeatedCheckedIn, false, IsCheckedIn: true, IsDeclined: false, IsSeatReleased: false)
            }));
        Assert.Contains((moving, TableB, 4), swapped.NewAssignments);
        Assert.Contains((alreadySeatedCheckedIn, TableA, 1), swapped.NewAssignments);
    }

    [Fact]
    public async Task Handler_AllowsCheckInManageToReadAndReassignAtCounter_ButRejectsUnauthorizedUser()
    {
        var store = new RecordingSeatingStore();
        var validator = new RequestValidation<ChangePlanningSeating>([new ChangePlanningSeatingValidator()]);
        var changes = new RecordingChanges();

        // Desk staff with CHECKIN_MANAGE only (no SEATING_EDIT) can read seating plan and run REASSIGN_AT_COUNTER
        var deskHandler = new PlanningSeatingHandler(
            store,
            new GrantedPermissions([WeddingPermission.CHECKIN_MANAGE]),
            validator,
            changes,
            new AllowAllEntitlements());

        var plan = await deskHandler.GetAsync(WeddingId, default);
        Assert.Equal(WeddingId, plan.WeddingId);

        var updated = await deskHandler.ChangeAsync(
            WeddingId,
            new ChangePlanningSeating(
                ExpectedVersion: 1,
                Action: "REASSIGN_AT_COUNTER",
                TableId: TableB,
                GuestIds: [Guid.NewGuid()],
                SeatNumbers: [2],
                ConflictResolution: SeatConflictResolution.SwapUnarrived,
                Reason: "Khách muốn ngồi gần bạn"),
            default);
        Assert.Equal(2, updated.Version);
        Assert.Contains("PlanningSeatingChanged", changes.Types);

        // Desk staff with CHECKIN_MANAGE cannot CREATE_TABLE
        await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            deskHandler.ChangeAsync(
                WeddingId,
                new ChangePlanningSeating(1, "CREATE_TABLE", Name: "T99", Capacity: 10),
                default));

        // Viewer with only GUEST_VIEW cannot run REASSIGN_AT_COUNTER
        var viewerHandler = new PlanningSeatingHandler(
            store,
            new GrantedPermissions([WeddingPermission.GUEST_VIEW]),
            validator,
            changes,
            new AllowAllEntitlements());

        await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            viewerHandler.ChangeAsync(
                WeddingId,
                new ChangePlanningSeating(1, "REASSIGN_AT_COUNTER", TableId: TableB, GuestIds: [Guid.NewGuid()]),
                default));
    }

    [Fact]
    public void Validator_RejectsInvalidReassignAtCounterInputs()
    {
        var validator = new ChangePlanningSeatingValidator();
        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();

        // Missing TableId
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "REASSIGN_AT_COUNTER", GuestIds: [g1])).IsValid);
        // Mismatched SeatNumbers count
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "REASSIGN_AT_COUNTER", TableId: TableB, GuestIds: [g1, g2], SeatNumbers: [1])).IsValid);
        // Invalid ConflictResolution
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "REASSIGN_AT_COUNTER", TableId: TableB, GuestIds: [g1], ConflictResolution: "INVALID")).IsValid);
        // Valid
        Assert.True(validator.Validate(new ChangePlanningSeating(1, "REASSIGN_AT_COUNTER", TableId: TableB, GuestIds: [g1], SeatNumbers: [3], ConflictResolution: SeatConflictResolution.SwapUnarrived, Reason: "Ngồi cùng bạn")).IsValid);
    }

    private sealed class RecordingSeatingStore : IPlanningSeatingStore
    {
        public Task<PlanningSeatingDto> GetAsync(Guid weddingId, CancellationToken ct) =>
            Task.FromResult(new PlanningSeatingDto(weddingId, 1, [], [], [], []));
        public Task<PlanningSeatingDto> ArrangeAsync(Guid weddingId, ArrangeSeating input, CancellationToken ct) => throw new NotImplementedException();
        public Task<PlanningSeatingDto> GenerateAsync(Guid weddingId, GenerateSeating input, CancellationToken ct) => throw new NotImplementedException();
        public Task<PlanningSeatingDto> ChangeAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct) =>
            Task.FromResult(new PlanningSeatingDto(weddingId, input.ExpectedVersion + 1, [], [], [], []));
    }
}

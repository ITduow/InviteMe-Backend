using ClosedXML.Excel;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class SeatingComparisonTests
{
    [Fact]
    public void Compare_WhenBaselineIsNull_ReturnsHasBaselineFalseAndOfficialTotals()
    {
        var weddingId = Guid.NewGuid();
        var t1 = Guid.NewGuid();
        var g1 = Guid.NewGuid();
        var p1 = Guid.NewGuid();

        var current = new PlanningSeatingDto(
            weddingId,
            2,
            [new PlanningTableDto(t1, "T01", 10, GuestGroupKind.FAMILY, "GROOM", 1, 1)],
            [new PlanningGuestDto(g1, 1, "Nguyễn Văn An", "Anh", 1, "GROOM", GuestGroupKind.FAMILY, null, null)],
            [new PlanningSeatingPlace(p1, g1, 1, new PlanningPersonDto(p1, "Nguyễn Văn An", "MEMBER", "ATTENDING"), false, true)],
            [new PlanningAssignmentDto(p1, t1, 1)]);

        var comparison = SeatingComparisonEngine.Compare(null, current);

        Assert.False(comparison.Summary.HasBaseline);
        Assert.Null(comparison.Baseline);
        Assert.Equal(1, comparison.Summary.OfficialSeatedCount);
        Assert.Equal(1, comparison.Summary.ActualCheckedInCount);
        Assert.Equal(1, comparison.Summary.OfficialActiveTables);
        Assert.Null(comparison.Summary.AdherenceRate);
        Assert.Empty(comparison.Tables);
        Assert.Empty(comparison.Guests);
    }

    [Fact]
    public void Compare_TracksStayedMovedAddedWalkInRemovedMergedEmptyAndReserveTables()
    {
        var weddingId = Guid.NewGuid();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        var tReserve = Guid.NewGuid();
        var tEmergency = Guid.NewGuid();

        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();
        var g3 = Guid.NewGuid();
        var pStayed = Guid.NewGuid();
        var pMoved = Guid.NewGuid();
        var pRemoved = Guid.NewGuid();
        var pNewInvited = Guid.NewGuid();
        var arrivalId = Guid.NewGuid();

        var baselinePlan = new PlanningSeatingDto(
            weddingId,
            3,
            [
                new PlanningTableDto(t1, "T01", 10, GuestGroupKind.FAMILY, "GROOM", 1, 1),
                new PlanningTableDto(t2, "T02", 10, GuestGroupKind.FRIENDS, "GROOM", 1, 2),
                new PlanningTableDto(tReserve, "DP 01", 10, GuestGroupKind.OTHER, "GROOM", 2, 1, IsReserve: true)
            ],
            [
                new PlanningGuestDto(g1, 1, "Gia đình An", "Anh", 2, "GROOM", GuestGroupKind.FAMILY, null, null),
                new PlanningGuestDto(g2, 1, "Bạn Bình", "Chị", 1, "GROOM", GuestGroupKind.FRIENDS, null, null),
                new PlanningGuestDto(g3, 1, "Khách Mới", null, 1, "GROOM", GuestGroupKind.FRIENDS, null, null)
            ],
            [
                new PlanningSeatingPlace(pStayed, g1, 1, new PlanningPersonDto(pStayed, "Nguyễn Văn An", "MEMBER", "ATTENDING")),
                new PlanningSeatingPlace(pMoved, g2, 1, new PlanningPersonDto(pMoved, "Trần Thị Bình", "MEMBER", "ATTENDING")),
                new PlanningSeatingPlace(pRemoved, g1, 2, new PlanningPersonDto(pRemoved, "Nguyễn Thị Cúc", "MEMBER", "ATTENDING")),
                new PlanningSeatingPlace(pNewInvited, g3, 1, new PlanningPersonDto(pNewInvited, "Lê Minh Đức", "MEMBER", "ATTENDING"))
            ],
            [
                new PlanningAssignmentDto(pStayed, t1, 1),
                new PlanningAssignmentDto(pRemoved, t1, 2),
                new PlanningAssignmentDto(pMoved, t2, 1)
            ]);

        var baseline = new SeatingBaselineDto(
            weddingId,
            new SeatingBaselineMetaDto(DateTimeOffset.UtcNow.AddHours(-1), Guid.NewGuid(), SeatingPlanBaseline.TriggerAutoOnReceptionStart, 3),
            SeatingComparisonEngine.BuildSnapshotPayload(baselinePlan));

        // Actual reception day:
        // - pStayed stayed on T01 (checked in)
        // - pMoved moved from T02 -> T01 (leaving T02 merged empty!)
        // - pRemoved was unseated / released
        // - pNewInvited seated on newly opened reserve table DP 01
        // - Walk-in arrival seated on newly added emergency table DP 02
        var currentPlan = new PlanningSeatingDto(
            weddingId,
            7,
            [
                new PlanningTableDto(t1, "T01", 10, GuestGroupKind.FAMILY, "GROOM", 1, 1),
                new PlanningTableDto(t2, "T02", 10, GuestGroupKind.FRIENDS, "GROOM", 1, 2),
                new PlanningTableDto(tReserve, "DP 01", 10, GuestGroupKind.OTHER, "GROOM", 2, 1, IsReserve: true, ReserveOpenedAt: DateTimeOffset.UtcNow),
                new PlanningTableDto(tEmergency, "DP 02", 10, GuestGroupKind.OTHER, "GROOM", 2, 2, IsReserve: true, ReserveOpenedAt: DateTimeOffset.UtcNow, IsExtraEmergency: true, EmergencyReserveReason: "Phát sinh")
            ],
            baselinePlan.Guests,
            [
                new PlanningSeatingPlace(pStayed, g1, 1, new PlanningPersonDto(pStayed, "Nguyễn Văn An", "MEMBER", "ATTENDING"), false, true),
                new PlanningSeatingPlace(pMoved, g2, 1, new PlanningPersonDto(pMoved, "Trần Thị Bình", "MEMBER", "ATTENDING"), false, true),
                new PlanningSeatingPlace(pRemoved, g1, 2, new PlanningPersonDto(pRemoved, "Nguyễn Thị Cúc", "MEMBER", "ATTENDING"), false, false, true),
                new PlanningSeatingPlace(pNewInvited, g3, 1, new PlanningPersonDto(pNewInvited, "Lê Minh Đức", "MEMBER", "ATTENDING"), false, true)
            ],
            [
                new PlanningAssignmentDto(pStayed, t1, 1),
                new PlanningAssignmentDto(pMoved, t1, 3),
                new PlanningAssignmentDto(pNewInvited, tReserve, 1)
            ],
            ArrivalSeats: [new PlanningArrivalSeatDto(arrivalId, tEmergency, 1, "Khách Vãng Lai")]);

        var result = SeatingComparisonEngine.Compare(baseline, currentPlan);

        Assert.True(result.Summary.HasBaseline);
        Assert.Equal(3, result.Summary.PlannedSeatedCount);
        Assert.Equal(4, result.Summary.OfficialSeatedCount);
        Assert.Equal(4, result.Summary.ActualCheckedInCount);
        Assert.Equal(1, result.Summary.StayedAtPlannedTableCount);
        Assert.Equal(33.3, result.Summary.AdherenceRate);
        Assert.Equal(1, result.Summary.MovedTableCount);
        Assert.Equal(2, result.Summary.NewlySeatedCount);
        Assert.Equal(1, result.Summary.RemovedOrReleasedCount);
        Assert.Equal(0, result.Summary.NoShowCount);
        Assert.Equal(2, result.Summary.PlannedActiveTables);
        Assert.Equal(3, result.Summary.OfficialActiveTables);
        Assert.Equal(2, result.Summary.OpenedReserveTables);
        Assert.Equal(1, result.Summary.MergedEmptyTables);

        var t2Row = Assert.Single(result.Tables, t => t.TableId == t2);
        Assert.Equal(TableComparisonStatus.MergedEmpty, t2Row.Status);
        Assert.Equal(1, t2Row.PlannedCount);
        Assert.Equal(0, t2Row.OfficialCount);

        var reserveRow = Assert.Single(result.Tables, t => t.TableId == tReserve);
        Assert.Equal(TableComparisonStatus.OpenedReserve, reserveRow.Status);

        var emergencyRow = Assert.Single(result.Tables, t => t.TableId == tEmergency);
        Assert.Equal(TableComparisonStatus.ExtraEmergency, emergencyRow.Status);

        var movedGuest = Assert.Single(result.Guests, g => g.GuestId == pMoved);
        Assert.Equal(SeatChangeKind.MovedTable, movedGuest.ChangeKind);
        Assert.Equal("T02", movedGuest.PlannedTableName);
        Assert.Equal("T01", movedGuest.OfficialTableName);

        var walkInGuest = Assert.Single(result.Guests, g => g.ArrivalId == arrivalId);
        Assert.Equal(SeatChangeKind.AddedNew, walkInGuest.ChangeKind);
        Assert.True(walkInGuest.IsWalkIn);

        // Excel export includes 4th comparison sheet
        var bytes = SeatingExcelExport.Build(currentPlan, "Lễ Thành Hôn", result);
        using var stream = new MemoryStream(bytes);
        using var wb = new XLWorkbook(stream);
        Assert.Equal(4, wb.Worksheets.Count);
        Assert.Equal("Đối chiếu Dự kiến-Chính thức", wb.Worksheet(4).Name);
    }

    [Fact]
    public async Task CaptureBaselineHandler_RejectsScopedCoHostAndPublishesChangeForWeddingWideEditor()
    {
        var weddingId = Guid.NewGuid();
        var store = new StubStore(weddingId);
        var changes = new RecordingChanges();
        var validator = new RequestValidation<ChangePlanningSeating>([new ChangePlanningSeatingValidator()]);

        var scopedHandler = new PlanningSeatingHandler(
            store,
            new GrantedPermissions([WeddingPermission.SEATING_VIEW, WeddingPermission.SEATING_EDIT], GuestGroupKind.FRIENDS),
            validator,
            changes,
            new AllowAllEntitlements());

        var ex = await Assert.ThrowsAsync<ApplicationProblemException>(
            () => scopedHandler.CaptureBaselineAsync(weddingId, new CaptureSeatingBaseline(), CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, ex.Kind);

        var ownerHandler = new PlanningSeatingHandler(
            store,
            new GrantedPermissions([WeddingPermission.SEATING_VIEW, WeddingPermission.SEATING_EDIT]),
            validator,
            changes,
            new AllowAllEntitlements());

        var baseline = await ownerHandler.CaptureBaselineAsync(weddingId, new CaptureSeatingBaseline(), CancellationToken.None);
        Assert.Equal(SeatingPlanBaseline.TriggerManual, baseline.Meta.Trigger);
        Assert.Equal(["PlanningSeatingChanged"], changes.Types);
    }

    private sealed class StubStore(Guid weddingId) : IPlanningSeatingStore
    {
        public Task<PlanningSeatingDto> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(new PlanningSeatingDto(id, 1, [], [], [], []));
        public Task<PlanningSeatingDto> ArrangeAsync(Guid id, ArrangeSeating input, CancellationToken ct) => throw new NotImplementedException();
        public Task<PlanningSeatingDto> GenerateAsync(Guid id, GenerateSeating input, CancellationToken ct) => throw new NotImplementedException();
        public Task<PlanningSeatingDto> ChangeAsync(Guid id, ChangePlanningSeating input, CancellationToken ct) => throw new NotImplementedException();
        public Task<SeatingBaselineDto> CaptureBaselineAsync(Guid id, CaptureSeatingBaseline input, CancellationToken ct) =>
            Task.FromResult(new SeatingBaselineDto(
                weddingId,
                new SeatingBaselineMetaDto(DateTimeOffset.UtcNow, Guid.NewGuid(), SeatingPlanBaseline.TriggerManual, 1),
                new SeatingBaselineSnapshotPayload([], [], 2, 2, null)));
    }
}

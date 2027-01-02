using ClosedXML.Excel;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class SeatingOperationsAndExportTests
{
    [Fact]
    public void SwapPlacesValidatorRequiresExactlyTwoDistinctPlacesAndNoTableId()
    {
        var validator = new ChangePlanningSeatingValidator();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        Assert.True(validator.Validate(new ChangePlanningSeating(1, "SWAP_PLACES", GuestIds: [a, b])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "SWAP_PLACES", GuestIds: [a])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "SWAP_PLACES", GuestIds: [a, a])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "SWAP_PLACES", GuestIds: [a, b, c])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "SWAP_PLACES", GuestIds: [a, Guid.Empty])).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "SWAP_PLACES", TableId: Guid.NewGuid(), GuestIds: [a, b])).IsValid);
    }

    [Fact]
    public void MergeTablesValidatorRequiresDistinctSourceAndTargetTables()
    {
        var validator = new ChangePlanningSeatingValidator();
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();

        Assert.True(validator.Validate(new ChangePlanningSeating(1, "MERGE_TABLES", TableId: t1, TargetTableId: t2)).IsValid);
        Assert.True(validator.Validate(new ChangePlanningSeating(1, "MERGE_TABLES", TableId: t1, TargetTableId: t2, ArrivedOnly: true)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "MERGE_TABLES", TableId: t1, TargetTableId: t1)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "MERGE_TABLES", TableId: t1, TargetTableId: null)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "MERGE_TABLES", TableId: null, TargetTableId: t2)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "DELETE_TABLE", TableId: t1, TargetTableId: t2)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "MOVE_PLACES", TableId: t1, GuestIds: [Guid.NewGuid()], ArrivedOnly: true)).IsValid);
    }

    [Fact]
    public void AddAndOpenReserveTableValidatorsEnforceBoundsAndTableId()
    {
        var validator = new ChangePlanningSeatingValidator();
        var t1 = Guid.NewGuid();

        // ADD_RESERVE_TABLE happy path & boundaries
        Assert.True(validator.Validate(new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 10, TableCount: 1)).IsValid);
        Assert.True(validator.Validate(new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 12, TableCount: 3, OpenImmediately: true, Reason: "Đã báo quản lý sảnh kê thêm 1 mâm")).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 10, TableCount: 0)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 10, TableCount: 11)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 9, TableCount: 1)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 10, TableCount: 1, Reason: new string('a', 301))).IsValid);

        // OPEN_RESERVE_TABLE happy path & invalid cases
        Assert.True(validator.Validate(new ChangePlanningSeating(1, "OPEN_RESERVE_TABLE", TableId: t1)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "OPEN_RESERVE_TABLE", TableId: null)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "OPEN_RESERVE_TABLE", TableId: Guid.Empty)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "OPEN_RESERVE_TABLE", TableId: t1, OpenImmediately: true)).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "OPEN_RESERVE_TABLE", TableId: t1, Reason: "Không dùng ở đây")).IsValid);
        Assert.False(validator.Validate(new ChangePlanningSeating(1, "SET_RESERVE_TABLES", Capacity: 10, TableCount: 1, OpenImmediately: true)).IsValid);
    }

    [Fact]
    public async Task AddAndOpenReserveTableHandlerRequiresWeddingWideScopeAndPublishesBothEvents()
    {
        var weddingId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        var store = new StubPlanningSeatingStore();
        var changes = new RecordingChanges();
        var validator = new RequestValidation<ChangePlanningSeating>([new ChangePlanningSeatingValidator()]);

        // Scoped co-host (only FRIENDS group) MUST be blocked with Forbidden
        var scopedHandler = new PlanningSeatingHandler(
            store,
            new GrantedPermissions([WeddingPermission.SEATING_VIEW, WeddingPermission.SEATING_EDIT], GuestGroupKind.FRIENDS),
            validator,
            changes,
            new AllowAllEntitlements());

        var addErr = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            scopedHandler.ChangeAsync(weddingId, new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 10, TableCount: 1, OpenImmediately: true), CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, addErr.Kind);

        var openErr = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            scopedHandler.ChangeAsync(weddingId, new ChangePlanningSeating(1, "OPEN_RESERVE_TABLE", TableId: tableId), CancellationToken.None));
        Assert.Equal(ProblemKind.Forbidden, openErr.Kind);

        // Wedding-wide editor succeeds and emits both PlanningSeatingChanged and ReceptionArrivalChanged
        var fullHandler = new PlanningSeatingHandler(
            store,
            new GrantedPermissions([WeddingPermission.SEATING_VIEW, WeddingPermission.SEATING_EDIT]),
            validator,
            changes,
            new AllowAllEntitlements());

        await fullHandler.ChangeAsync(weddingId, new ChangePlanningSeating(1, "ADD_RESERVE_TABLE", Capacity: 10, TableCount: 1, OpenImmediately: true), CancellationToken.None);
        Assert.Equal(["PlanningSeatingChanged", "ReceptionArrivalChanged"], changes.Types);

        changes.Types.Clear();
        await fullHandler.ChangeAsync(weddingId, new ChangePlanningSeating(2, "OPEN_RESERVE_TABLE", TableId: tableId), CancellationToken.None);
        Assert.Equal(["PlanningSeatingChanged", "ReceptionArrivalChanged"], changes.Types);

        changes.Types.Clear();
        await fullHandler.ChangeAsync(weddingId, new ChangePlanningSeating(3, "DELETE_TABLE", TableId: tableId), CancellationToken.None);
        Assert.Equal(["PlanningSeatingChanged", "ReceptionArrivalChanged"], changes.Types);
    }

    private sealed class StubPlanningSeatingStore : IPlanningSeatingStore
    {
        public Task<PlanningSeatingDto> GetAsync(Guid weddingId, CancellationToken ct) =>
            Task.FromResult(new PlanningSeatingDto(weddingId, 1, [], [], [], []));
        public Task<PlanningSeatingDto> ArrangeAsync(Guid weddingId, ArrangeSeating input, CancellationToken ct) => GetAsync(weddingId, ct);
        public Task<PlanningSeatingDto> GenerateAsync(Guid weddingId, GenerateSeating input, CancellationToken ct) => GetAsync(weddingId, ct);
        public Task<PlanningSeatingDto> ChangeAsync(Guid weddingId, ChangePlanningSeating input, CancellationToken ct) =>
            Task.FromResult(new PlanningSeatingDto(weddingId, input.ExpectedVersion + 1, [], [], [], []));
    }

    [Fact]
    public void SeatingExcelExportBuildsThreeSheetsWithWalkInsUnseatedAndFormulaNeutralization()
    {
        var mainId = Guid.NewGuid();
        var reserveId = Guid.NewGuid();
        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();
        var pDeclined = Guid.NewGuid();

        var plan = new PlanningSeatingDto(
            Guid.NewGuid(),
            4,
            [
                new PlanningTableDto(reserveId, "DP 01", 10, null, "GROOM", 2, 1, IsReserve: true, ReserveOpenedAt: DateTimeOffset.UtcNow),
                new PlanningTableDto(mainId, "T01", 10, GuestGroupKind.FRIENDS, "GROOM", 1, 1)
            ],
            [
                new PlanningGuestDto(g1, 1, "=CMD()", "Anh", 2, "GROOM", GuestGroupKind.FRIENDS, "0901234567", "Ăn chay"),
                new PlanningGuestDto(g2, 1, "Trần Thị B", "Chị", 1, "BRIDE", GuestGroupKind.FAMILY, null, null)
            ],
            [
                new PlanningSeatingPlace(p1, g1, 1, new PlanningPersonDto(p1, "=HYPERLINK(\"x\")", "MEMBER", "ATTENDING"), IsCheckedIn: true),
                new PlanningSeatingPlace(pDeclined, g1, 2, new PlanningPersonDto(pDeclined, "Không đi", "MEMBER", "DECLINED"), IsDeclined: true),
                new PlanningSeatingPlace(p2, g2, 1, new PlanningPersonDto(p2, "Trần Thị B", "MEMBER", "ATTENDING"), IsCheckedIn: false)
            ],
            [new PlanningAssignmentDto(p1, mainId, 1)],
            ArrivalSeats: [new PlanningArrivalSeatDto(Guid.NewGuid(), reserveId, 1, "Khách vãng lai 1")]);

        var bytes = SeatingExcelExport.Build(plan, "Tiệc tối — Grand Hall");
        Assert.NotEmpty(bytes);

        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);
        Assert.Equal(3, wb.Worksheets.Count);

        var overview = wb.Worksheet("Tổng quan bàn");
        // Main table T01 ordered before Reserve table DP 01
        Assert.Equal("T01", overview.Cell(5, 2).GetString());
        Assert.Equal("Bàn chính", overview.Cell(5, 3).GetString());
        Assert.Equal(1, overview.Cell(5, 7).GetValue<int>());
        Assert.Equal("DP 01", overview.Cell(6, 2).GetString());
        Assert.Equal("Bàn dự phòng (Đã mở)", overview.Cell(6, 3).GetString());
        Assert.Equal(1, overview.Cell(6, 7).GetValue<int>());

        var byTable = wb.Worksheet("Danh sách theo bàn");
        // Row 5 = T01 seat 1 (formula-neutralized via Excel quote prefix, never evaluated as formula)
        Assert.Equal("T01", byTable.Cell(5, 1).GetString());
        Assert.False(byTable.Cell(5, 5).HasFormula);
        Assert.True(byTable.Cell(5, 5).Style.IncludeQuotePrefix);
        Assert.Equal("=HYPERLINK(\"x\")", byTable.Cell(5, 5).GetString());
        Assert.Equal("Đã đến", byTable.Cell(5, 10).GetString());
        // Row 6 = DP 01 walk-in seat 1
        Assert.Equal("DP 01", byTable.Cell(6, 1).GetString());
        Assert.Equal("Khách vãng lai 1", byTable.Cell(6, 5).GetString());
        Assert.Equal("Vãng lai", byTable.Cell(6, 9).GetString());

        var unseated = wb.Worksheet("Chưa xếp chỗ");
        // Only Trần Thị B (p2) appears; non-checked-in declined place is omitted
        Assert.Equal("Trần Thị B", unseated.Cell(5, 2).GetString());
        Assert.True(unseated.Cell(6, 2).IsEmpty());
    }

    [Fact]
    public void SeatingExcelExportHandlesEmptyPlanCleanly()
    {
        var empty = new PlanningSeatingDto(Guid.NewGuid(), 0, [], [], [], []);
        var bytes = SeatingExcelExport.Build(empty, null);
        Assert.NotEmpty(bytes);
        using var ms = new MemoryStream(bytes);
        using var wb = new XLWorkbook(ms);
        Assert.Equal(3, wb.Worksheets.Count);
    }
}

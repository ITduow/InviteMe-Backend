using ClosedXML.Excel;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;

namespace InviteMe.UnitTests;

public sealed class ExcelExportTests
{
    [Fact]
    public void GiftExcelExportProducesThreeSheetsAccurateTotalsFormulaProtectionAndHandlesEmptyData()
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var paidCash = new GiftDto(Guid.NewGuid(), null, "=SUM(A1)", Gift.Cash, Gift.Paid, Gift.Manual,
            null, null, 1_000_000, false, "Chúc hạnh phúc", true, null, now, null, now);
        var paidQr = new GiftDto(Guid.NewGuid(), null, "Chị Lan", Gift.Qr, Gift.Paid, Gift.Auto,
            "MC12345678", 500_000, 500_000, false, "Mừng cưới", false, null, now, null, now);
        var paidTransfer = new GiftDto(Guid.NewGuid(), null, "Anh Minh", Gift.Transfer, Gift.Paid, Gift.Manual,
            null, null, 2_000_000, false, null, false, null, now, null, now);
        var paidItem = new GiftDto(Guid.NewGuid(), null, "Cô Hoa", Gift.Item, Gift.Paid, Gift.Manual,
            null, null, null, false, "Bộ ấm trà", false, null, now, null, now, ItemName: "Bộ ấm trà", ItemQuantity: 2);
        var claimed = new GiftDto(Guid.NewGuid(), null, "Bạn Tuấn", Gift.Qr, Gift.Claimed, null,
            "MC87654321", 300_000, null, false, null, false, null, now, now, null);

        var gifts = new[] { paidCash, paidQr, paidTransfer, paidItem, claimed };
        var txs = new[]
        {
            new GiftTransactionDto(Guid.NewGuid(), GiftTransaction.Matched, 500_000, "MC12345678", "MC12345678", "Vietcombank", "0123456789", "REF1", now, now, paidQr.Id),
            new GiftTransactionDto(Guid.NewGuid(), GiftTransaction.Unmatched, 9_000_000, null, "CHUYEN KHOAN", "MBBank", "987654321", "REF2", now, now, null),
            new GiftTransactionDto(Guid.NewGuid(), GiftTransaction.Duplicate, 500_000, "MC12345678", "DUP", "Vietcombank", "0123456789", "REF3", now, now, null),
        };

        var bytes = GiftExcelExport.Build(gifts, gifts, txs, needsReview: 2, accountCount: 1, "Asia/Ho_Chi_Minh", isFiltered: false);
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        Assert.Equal(["Tổng hợp", "Sổ quà chi tiết", "Giao dịch ngân hàng"], wb.Worksheets.Select(w => w.Name).ToArray());

        var s1 = wb.Worksheet("Tổng hợp");
        // Total PAID = 1,000,000 + 500,000 + 2,000,000 = 3,500,000 (UNMATCHED 9,000,000 & CLAIMED 300,000 excluded)
        Assert.Equal(3_500_000d, s1.Cell(5, 2).GetDouble());
        Assert.Equal(1_000_000d, s1.Cell(6, 2).GetDouble());
        Assert.Equal(2_500_000d, s1.Cell(7, 2).GetDouble());
        Assert.Equal(1d, s1.Cell(8, 2).GetDouble());
        Assert.Equal(1d, s1.Cell(9, 2).GetDouble());
        Assert.Equal(2d, s1.Cell(10, 2).GetDouble());

        var s2 = wb.Worksheet("Sổ quà chi tiết");
        var formulaCell = s2.Cell(5, 1);
        Assert.False(formulaCell.HasFormula);
        Assert.True(formulaCell.Style.IncludeQuotePrefix);
        Assert.Equal("=SUM(A1)", formulaCell.GetString());
        Assert.Equal(1_000_000d, s2.Cell(5, 3).GetDouble());

        var emptyBytes = GiftExcelExport.Build([], [], [], 0, 0, "Asia/Ho_Chi_Minh", isFiltered: false);
        using var emptyWb = new XLWorkbook(new MemoryStream(emptyBytes));
        Assert.Equal(0d, emptyWb.Worksheet("Tổng hợp").Cell(5, 2).GetDouble());
    }

    [Theory]
    [InlineData(Gift.Cash, Gift.Claimed, null, "Chưa mở phong bì")]
    // The amount is already written down, so only the couple's confirmation is missing.
    [InlineData(Gift.Cash, Gift.Claimed, 500_000L, "Chờ xác nhận")]
    [InlineData(Gift.Item, Gift.Pending, null, "Chưa nhận quà")]
    [InlineData(Gift.Qr, Gift.Claimed, 500_000L, "Khách báo đã chuyển")]
    [InlineData(Gift.Transfer, Gift.Claimed, 500_000L, "Khách báo đã chuyển")]
    [InlineData(Gift.Qr, Gift.Pending, 500_000L, "Chờ nhận")]
    [InlineData(Gift.Cash, Gift.Paid, null, "Đã nhận")]
    [InlineData(Gift.Item, Gift.Cancelled, null, "Đã huỷ")]
    public void GiftExcelExportNeverDescribesAnEnvelopeOrPresentAsABankTransfer(
        string method, string status, long? amountExpected, string expected)
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var gift = new GiftDto(Guid.NewGuid(), null, "Lê Văn Bình", method, status, null,
            null, amountExpected, null, false, null, false, null, now, null, null);

        using var wb = new XLWorkbook(new MemoryStream(
            GiftExcelExport.Build([gift], [gift], [], 0, 0, "Asia/Ho_Chi_Minh", isFiltered: false)));

        Assert.Equal(expected, wb.Worksheet("Sổ quà chi tiết").Cell(5, 4).GetString());
    }

    [Fact]
    public void CheckInExcelExportSeparatesOfficialCheckInsAndNonOfficialArrivals()
    {
        var now = new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero);
        var summary = new CheckInSummaryDto(
            ConfirmedGuestCount: 5, CheckedIn: 4, CheckedInConfirmed: 2, CheckedInWithoutRsvp: 0,
            CheckedInExceptions: 1, CheckedInWalkIns: 1,
            BySide: [new("GROOM", 5, 4, 2)], ConfirmedGuestsCheckedIn: 2,
            CheckedInCounterVerified: 0, CheckedInInvitedCompanions: 0, CheckedInUnassigned: 1);

        var data = new CheckInExportData(
            "Nhà trai — Riverside",
            "Asia/Ho_Chi_Minh",
            [
                new(Guid.NewGuid(), "Nguyễn Văn A", "Anh", "GROOM", GuestGroupKind.FAMILY, 3, RsvpResponse.Attending, 3, 2, ["Bàn 1"], false),
                new(Guid.NewGuid(), "Trần Thị B", "Chị", "BRIDE", GuestGroupKind.FRIENDS, 2, RsvpResponse.Attending, 2, 0, ["Bàn 2"], false),
                new(Guid.NewGuid(), "Khách vãng lai C", null, "GROOM", GuestGroupKind.OTHER, 1, null, 0, 1, [], true),
            ],
            [
                new("Anh Nguyễn Văn A", "Nguyễn Văn A", CheckInKind.Invited, CheckInMethod.Normal, now, "Staff 1", "Bàn 1", 1, RsvpResponse.Attending, null),
                new("Anh Nguyễn Văn A", "Đi cùng 1", CheckInKind.Invited, CheckInMethod.Normal, now, "Staff 1", "Bàn 1", 2, RsvpResponse.Attending, null),
                new("Khách vãng lai C", "Khách vãng lai C", CheckInKind.WalkIn, CheckInMethod.Normal, now, "Staff 1", null, null, null, null),
            ],
            [
                new("Khách chờ D", 2, ReceptionArrivalRecord.Waiting, now, "Staff 2", "Đợi xác minh"),
                new("Khách ngoại lệ E", 1, ReceptionArrivalRecord.ExceptionEntry, now, "Staff 2", "Vào ngoài danh sách"),
            ]);

        var bytes = CheckInExcelExport.Build(summary, data);
        using var wb = new XLWorkbook(new MemoryStream(bytes));
        Assert.Equal(["Tổng hợp", "Danh sách khách", "Chi tiết check-in"], wb.Worksheets.Select(w => w.Name).ToArray());

        var s1 = wb.Worksheet("Tổng hợp");
        Assert.Equal(2d, s1.Cell(5, 2).GetDouble()); // 2 invited guests (excluding walk-in)
        Assert.Equal(5d, s1.Cell(6, 2).GetDouble()); // InvitedGuestCount sum = 3 + 2 = 5
        Assert.Equal(5d, s1.Cell(7, 2).GetDouble()); // RSVP Attending = 5
        Assert.Equal(4d, s1.Cell(8, 2).GetDouble()); // Official check-in = 4
        Assert.Equal(3d, s1.Cell(9, 2).GetDouble()); // Confirmed not arrived = 5 - 2 = 3

        var s2 = wb.Worksheet("Danh sách khách");
        Assert.Equal("Đến một phần", s2.Cell(5, 9).GetString());
        Assert.Equal("Chưa đến", s2.Cell(6, 9).GetString());

        var s3 = wb.Worksheet("Chi tiết check-in");
        Assert.Equal("Bàn 1 - Ghế 1", s3.Cell(5, 7).GetString());
        Assert.Equal("Arrival — Chờ xử lý", s3.Cell(8, 3).GetString());

        var emptyBytes = CheckInExcelExport.Build(
            new CheckInSummaryDto(0, 0, 0, 0, 0, 0, []),
            new CheckInExportData(null, "Asia/Ho_Chi_Minh", [], [], []));
        using var emptyWb = new XLWorkbook(new MemoryStream(emptyBytes));
        Assert.Equal(0d, emptyWb.Worksheet("Tổng hợp").Cell(5, 2).GetDouble());
    }
}

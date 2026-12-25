using ClosedXML.Excel;
using InviteMe.Application.Common.Models;
using InviteMe.Domain.Gifts;

namespace InviteMe.Application.Features.Gifts;

public static class GiftExcelExport
{
    public static byte[] Build(
        IReadOnlyList<GiftDto> allGifts,
        IReadOnlyList<GiftDto> filteredGifts,
        IReadOnlyList<GiftTransactionDto> transactions,
        int needsReview,
        int accountCount,
        string timezoneId,
        bool isFiltered)
    {
        var tz = ExcelWorkbookHelper.ResolveTimeZone(timezoneId);
        var summary = GiftBook.Summarize(allGifts, needsReview, accountCount);
        var giftById = allGifts.ToDictionary(g => g.Id);

        using var wb = new XLWorkbook();

        // Sheet 1 — Tổng hợp
        var s1 = wb.Worksheets.Add("Tổng hợp");
        var s1Subtitle = isFiltered
            ? "Số liệu tổng hợp toàn đám cưới (Sheet 'Sổ quà chi tiết' đang áp dụng bộ lọc)."
            : "Số liệu tổng hợp toàn đám cưới.";
        var row = ExcelWorkbookHelper.WriteTitle(s1, "BÁO CÁO QUÀ MỪNG ĐÁM CƯỚI", s1Subtitle, 3);
        ExcelWorkbookHelper.WriteHeader(s1, row, ["Chỉ tiêu", "Giá trị", "Ghi chú"]);
        var s1Header = row++;

        void AddMetric(string label, long? money, int? count, string note)
        {
            s1.Cell(row, 1).Value = label;
            if (money is { } m) ExcelWorkbookHelper.SetMoney(s1.Cell(row, 2), m);
            else ExcelWorkbookHelper.SetInt(s1.Cell(row, 2), count ?? 0);
            ExcelWorkbookHelper.SetText(s1.Cell(row, 3), note);
            row++;
        }

        AddMetric("Tổng tiền mừng thực nhận (PAID)", summary.TotalReceived, null, $"{summary.ReceivedCount} khoản đã nhận");
        AddMetric("Tiền mặt (CASH)", summary.CashTotal, null, $"{summary.CashCount} khoản");
        AddMetric("Chuyển khoản / QR", summary.QrTotal + summary.TransferTotal, null,
            $"QR: {summary.QrCount} khoản ({summary.QrTotal:#,##0} đ) · Chuyển khoản: {summary.TransferCount} khoản ({summary.TransferTotal:#,##0} đ)");
        AddMetric("Số quà hiện vật (đã nhận)", null, summary.ItemCount, $"Tổng số lượng: {summary.ItemQuantity} món");
        AddMetric("Số khoản đang chờ xác nhận", null, summary.Waiting,
            $"Khách báo đã chuyển: {summary.Claimed} · Phong bì chờ đếm: {summary.EnvelopesToCount}");
        AddMetric("Giao dịch ngân hàng cần đối soát", null, summary.NeedsReview, "Chưa khớp / trùng lặp (không cộng vào tổng thực nhận)");
        ExcelWorkbookHelper.FinalizeSheet(s1, s1Header, row - 1, 3, autoFilter: false);

        // Sheet 2 — Sổ quà chi tiết
        var s2 = wb.Worksheets.Add("Sổ quà chi tiết");
        row = ExcelWorkbookHelper.WriteTitle(s2, "SỔ QUÀ CHI TIẾT",
            isFiltered ? $"Đang lọc: {filteredGifts.Count} / {allGifts.Count} khoản" : $"Tổng cộng: {filteredGifts.Count} khoản", 10);
        ExcelWorkbookHelper.WriteHeader(s2, row, [
            "Người mừng", "Hình thức", "Số tiền thực nhận", "Trạng thái",
            "Phương thức xác nhận", "Lời chúc", "Ngày giờ nhận", "Quà hiện vật", "Số lượng", "Ghi chú"
        ]);
        var s2Header = row++;
        foreach (var g in filteredGifts)
        {
            ExcelWorkbookHelper.SetText(s2.Cell(row, 1), g.GiverName);
            s2.Cell(row, 2).Value = MethodLabel(g.Method);
            ExcelWorkbookHelper.SetMoney(s2.Cell(row, 3), g.AmountReceived);
            s2.Cell(row, 4).Value = StatusLabel(g);
            s2.Cell(row, 5).Value = ConfirmationLabel(g.Confirmation);
            ExcelWorkbookHelper.SetText(s2.Cell(row, 6), g.Message);
            s2.Cell(row, 7).Value = ExcelWorkbookHelper.FormatDateTime(g.PaidAt ?? g.CreatedAt, tz);
            ExcelWorkbookHelper.SetText(s2.Cell(row, 8), g.ItemName);
            ExcelWorkbookHelper.SetInt(s2.Cell(row, 9), g.ItemQuantity);
            var note = g.Note;
            if (g.AmountMismatch && g.AmountExpected is { } expected)
            {
                var mismatchText = $"Lệch tiền (chọn: {expected:#,##0} đ)";
                note = string.IsNullOrWhiteSpace(note) ? mismatchText : $"{note} | {mismatchText}";
            }
            ExcelWorkbookHelper.SetText(s2.Cell(row, 10), note);
            row++;
        }
        ExcelWorkbookHelper.FinalizeSheet(s2, s2Header, row - 1, 10);

        // Sheet 3 — Giao dịch ngân hàng
        var s3 = wb.Worksheets.Add("Giao dịch ngân hàng");
        row = ExcelWorkbookHelper.WriteTitle(s3, "GIAO DỊCH NGÂN HÀNG (SEPAY / BANKHUB)",
            $"Tổng cộng: {transactions.Count} giao dịch (tách biệt với Sổ quà thực nhận)", 7);
        ExcelWorkbookHelper.WriteHeader(s3, row, [
            "Thời gian giao dịch", "Ngân hàng / Tài khoản nhận", "Số tiền",
            "Nội dung chuyển khoản", "Mã tham chiếu", "Trạng thái đối soát", "Gift liên kết"
        ]);
        var s3Header = row++;
        foreach (var tx in transactions)
        {
            s3.Cell(row, 1).Value = ExcelWorkbookHelper.FormatDateTime(tx.TransactionAt, tz);
            ExcelWorkbookHelper.SetText(s3.Cell(row, 2), string.Join(" - ", new[] { tx.Gateway, tx.AccountNumber }.Where(x => !string.IsNullOrWhiteSpace(x))));
            ExcelWorkbookHelper.SetMoney(s3.Cell(row, 3), tx.Amount);
            ExcelWorkbookHelper.SetText(s3.Cell(row, 4), tx.Content);
            ExcelWorkbookHelper.SetText(s3.Cell(row, 5), tx.ReferenceCode ?? tx.Code);
            s3.Cell(row, 6).Value = TransactionStatusLabel(tx.Status);
            var linked = tx.GiftId is { } gid && giftById.TryGetValue(gid, out var g)
                ? string.IsNullOrWhiteSpace(g.Code) ? g.GiverName : $"{g.GiverName} ({g.Code})"
                : "";
            ExcelWorkbookHelper.SetText(s3.Cell(row, 7), linked);
            row++;
        }
        ExcelWorkbookHelper.FinalizeSheet(s3, s3Header, row - 1, 7);

        return ExcelWorkbookHelper.ToBytes(wb);
    }

    private static string MethodLabel(string method) => method switch
    {
        Gift.Cash => "Tiền mặt",
        Gift.Qr => "QR chuyển khoản",
        Gift.Transfer => "Chuyển khoản",
        Gift.Item => "Hiện vật",
        _ => method
    };

    // Only QR and transfer gifts wait for a bank transfer; the web gift list uses the same words.
    private static string StatusLabel(GiftDto gift) => gift.Status switch
    {
        Gift.Pending or Gift.Claimed when gift.Method == Gift.Item => "Chưa nhận quà",
        Gift.Pending or Gift.Claimed when gift.Method == Gift.Cash =>
            gift.AmountExpected is null && gift.AmountReceived is null ? "Chưa mở phong bì" : "Chờ xác nhận",
        Gift.Paid => "Đã nhận",
        Gift.Pending => "Chờ nhận",
        Gift.Claimed => "Khách báo đã chuyển",
        Gift.Expired => "Hết hạn",
        Gift.Cancelled => "Đã huỷ",
        _ => gift.Status
    };

    private static string ConfirmationLabel(string? confirmation) => confirmation switch
    {
        Gift.Manual => "Thủ công",
        Gift.Auto => "Tự động",
        _ => ""
    };

    private static string TransactionStatusLabel(string status) => status switch
    {
        GiftTransaction.Matched => "Đã khớp",
        GiftTransaction.Unmatched => "Chưa khớp",
        GiftTransaction.Duplicate => "Trùng lặp",
        GiftTransaction.Ignored => "Đã bỏ qua",
        _ => status
    };
}

using ClosedXML.Excel;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;

namespace InviteMe.Application.Features.Guests.Reception;

public sealed record CheckInExportFile(byte[] Content, string FileName);

public sealed record CheckInExportGuestRow(
    Guid GuestId,
    string RecipientName,
    string? Honorific,
    string Side,
    PlanningGroupKind? Group,
    int ExpectedPeople,
    string? RsvpStatus,
    int ConfirmedPartySize,
    int CheckedInCount,
    IReadOnlyList<string> Tables,
    bool IsWalkInGuest);

public sealed record CheckInExportDetailRow(
    string GuestName,
    string? ParticipantName,
    string Kind,
    string? Method,
    DateTimeOffset Timestamp,
    string? StaffName,
    string? TableName,
    int? SeatNumber,
    string? OriginalRsvpStatus,
    string? Note);

public sealed record CheckInExportArrivalRow(
    string GuestName,
    int PeopleCount,
    string Status,
    DateTimeOffset ArrivedAt,
    string? StaffName,
    string? Note);

public sealed record CheckInExportData(
    string? ReceptionLabel,
    string Timezone,
    IReadOnlyList<CheckInExportGuestRow> Guests,
    IReadOnlyList<CheckInExportDetailRow> CheckIns,
    IReadOnlyList<CheckInExportArrivalRow> PendingOrExceptionArrivals);

public static class CheckInExcelExport
{
    public static byte[] Build(CheckInSummaryDto summary, CheckInExportData data)
    {
        var tz = ExcelWorkbookHelper.ResolveTimeZone(data.Timezone);
        using var wb = new XLWorkbook();

        var invitedGuests = data.Guests.Where(g => !g.IsWalkInGuest).ToList();
        var walkInGuestsCount = data.Guests.Count(g => g.IsWalkInGuest);
        var totalExpectedPeople = invitedGuests.Sum(g => g.ExpectedPeople);
        var notArrivedConfirmed = Math.Max(0, summary.ExpectedPlaces - summary.CheckedInConfirmed);
        var arrivalWaiting = data.PendingOrExceptionArrivals.Where(a => a.Status == ReceptionArrivalRecord.Waiting).Sum(a => a.PeopleCount);
        var arrivalNotAdmitted = data.PendingOrExceptionArrivals.Where(a => a.Status == ReceptionArrivalRecord.NotAdmitted).Sum(a => a.PeopleCount);
        var arrivalExceptions = data.PendingOrExceptionArrivals.Where(a => a.Status == ReceptionArrivalRecord.ExceptionEntry).Sum(a => a.PeopleCount);

        // Sheet 1 — Tổng hợp
        var s1 = wb.Worksheets.Add("Tổng hợp");
        var subtitle = string.IsNullOrWhiteSpace(data.ReceptionLabel)
            ? "Báo cáo tổng hợp Check-in"
            : $"Buổi tiệc: {data.ReceptionLabel}";
        var row = ExcelWorkbookHelper.WriteTitle(s1, "BÁO CÁO CHECK-IN KHÁCH MỜI", subtitle, 3);
        ExcelWorkbookHelper.WriteHeader(s1, row, ["Chỉ tiêu", "Số lượng", "Ghi chú"]);
        var s1Header = row++;

        void AddMetric(string label, int count, string note)
        {
            s1.Cell(row, 1).Value = label;
            ExcelWorkbookHelper.SetInt(s1.Cell(row, 2), count);
            ExcelWorkbookHelper.SetText(s1.Cell(row, 3), note);
            row++;
        }

        AddMetric("Tổng số lời mời (Guest)", invitedGuests.Count,
            walkInGuestsCount > 0 ? $"Ngoài ra có {walkInGuestsCount} khách vãng lai (Walk-in)" : "Không tính khách vãng lai");
        AddMetric("Tổng số người được mời (ExpectedPeople)", totalExpectedPeople, "Tổng suất mời dự kiến của các lời mời");
        AddMetric("Số người xác nhận tham dự (RSVP Attending)", summary.ExpectedPlaces, "Số suất đã xác nhận tham dự (USED)");
        AddMetric("Số người đã check-in thực tế (Official)", summary.CheckedIn,
            $"Xác nhận RSVP: {summary.CheckedInConfirmed} · Chưa RSVP: {summary.CheckedInWithoutRsvp}");
        AddMetric("Số người chưa đến (đã xác nhận RSVP)", notArrivedConfirmed, "Số người xác nhận tham dự nhưng chưa check-in");
        AddMetric("Walk-in / Đi cùng bổ sung", summary.CheckedInWalkIns + summary.CheckedInInvitedCompanions,
            $"Walk-in: {summary.CheckedInWalkIns} · Đi cùng bổ sung: {summary.CheckedInInvitedCompanions}");
        AddMetric("Số trường hợp ngoại lệ", summary.CheckedInExceptions + arrivalExceptions,
            $"Check-in ngoại lệ (đã từ chối/lý do khác): {summary.CheckedInExceptions} · Arrival ngoại lệ: {arrivalExceptions}");
        AddMetric("Arrival đang chờ xử lý / Không tiếp nhận", arrivalWaiting + arrivalNotAdmitted,
            $"Chờ xử lý: {arrivalWaiting} · Không tiếp nhận: {arrivalNotAdmitted} (không cộng vào Official Check-in)");
        ExcelWorkbookHelper.FinalizeSheet(s1, s1Header, row - 1, 3, autoFilter: false);

        // Sheet 2 — Danh sách khách
        var s2 = wb.Worksheets.Add("Danh sách khách");
        row = ExcelWorkbookHelper.WriteTitle(s2, "DANH SÁCH KHÁCH THEO LỜI MỜI",
            $"Tổng cộng: {data.Guests.Count} lời mời", 9);
        ExcelWorkbookHelper.WriteHeader(s2, row, [
            "Tên người được mời", "Bên", "Nhóm khách", "Số người được mời",
            "RSVP status", "Số người xác nhận", "Số người đã check-in", "Bàn", "Trạng thái đến"
        ]);
        var s2Header = row++;
        foreach (var g in data.Guests)
        {
            var fullName = string.IsNullOrWhiteSpace(g.Honorific) ? g.RecipientName : $"{g.Honorific} {g.RecipientName}";
            ExcelWorkbookHelper.SetText(s2.Cell(row, 1), fullName);
            s2.Cell(row, 2).Value = SideLabel(g.Side);
            s2.Cell(row, 3).Value = g.Group?.Vietnamese() ?? "Khác";
            ExcelWorkbookHelper.SetInt(s2.Cell(row, 4), g.ExpectedPeople);
            s2.Cell(row, 5).Value = g.IsWalkInGuest ? "Walk-in" : RsvpLabel(g.RsvpStatus);
            ExcelWorkbookHelper.SetInt(s2.Cell(row, 6), g.ConfirmedPartySize);
            ExcelWorkbookHelper.SetInt(s2.Cell(row, 7), g.CheckedInCount);
            ExcelWorkbookHelper.SetText(s2.Cell(row, 8), string.Join(", ", g.Tables));
            s2.Cell(row, 9).Value = ArrivalStateLabel(g);
            row++;
        }
        ExcelWorkbookHelper.FinalizeSheet(s2, s2Header, row - 1, 9);

        // Sheet 3 — Chi tiết check-in
        var s3 = wb.Worksheets.Add("Chi tiết check-in");
        row = ExcelWorkbookHelper.WriteTitle(s3, "CHI TIẾT CHECK-IN & GHI NHẬN TẠI QUẦY",
            $"Official check-in: {data.CheckIns.Count} · Arrival chưa thành official: {data.PendingOrExceptionArrivals.Count}", 8);
        ExcelWorkbookHelper.WriteHeader(s3, row, [
            "Tên Guest", "Tên participant", "Loại check-in", "Phương thức check-in",
            "Thời gian check-in", "Người thực hiện", "Bàn / Vị trí", "Trạng thái RSVP tại thời điểm check-in"
        ]);
        var s3Header = row++;
        foreach (var c in data.CheckIns)
        {
            ExcelWorkbookHelper.SetText(s3.Cell(row, 1), c.GuestName);
            ExcelWorkbookHelper.SetText(s3.Cell(row, 2), c.ParticipantName);
            s3.Cell(row, 3).Value = CheckInKindLabel(c.Kind);
            s3.Cell(row, 4).Value = CheckInMethodLabel(c.Method);
            s3.Cell(row, 5).Value = ExcelWorkbookHelper.FormatDateTime(c.Timestamp, tz);
            ExcelWorkbookHelper.SetText(s3.Cell(row, 6), c.StaffName);
            var seat = c.TableName is not null
                ? (c.SeatNumber is { } sn ? $"{c.TableName} - Ghế {sn}" : c.TableName)
                : "";
            ExcelWorkbookHelper.SetText(s3.Cell(row, 7), seat);
            var rsvpAtCheckIn = RsvpLabel(c.OriginalRsvpStatus);
            if (!string.IsNullOrWhiteSpace(c.Note))
                rsvpAtCheckIn = $"{rsvpAtCheckIn} ({c.Note})";
            ExcelWorkbookHelper.SetText(s3.Cell(row, 8), rsvpAtCheckIn);
            row++;
        }
        foreach (var a in data.PendingOrExceptionArrivals)
        {
            ExcelWorkbookHelper.SetText(s3.Cell(row, 1), a.GuestName);
            s3.Cell(row, 2).Value = $"{a.PeopleCount} người";
            s3.Cell(row, 3).Value = ArrivalRecordLabel(a.Status);
            s3.Cell(row, 4).Value = "Ghi nhận tại quầy";
            s3.Cell(row, 5).Value = ExcelWorkbookHelper.FormatDateTime(a.ArrivedAt, tz);
            ExcelWorkbookHelper.SetText(s3.Cell(row, 6), a.StaffName);
            s3.Cell(row, 7).Value = "";
            ExcelWorkbookHelper.SetText(s3.Cell(row, 8), a.Note);
            row++;
        }
        ExcelWorkbookHelper.FinalizeSheet(s3, s3Header, row - 1, 8);

        return ExcelWorkbookHelper.ToBytes(wb);
    }

    private static string SideLabel(string side) => side switch
    {
        "GROOM" => "Nhà trai",
        "BRIDE" => "Nhà gái",
        "MUTUAL" => "Chung",
        _ => "Chưa rõ"
    };

    private static string RsvpLabel(string? status) => status switch
    {
        PlanningRsvp.Attending => "Tham dự",
        PlanningRsvp.Declined => "Từ chối",
        PlanningRsvp.Maybe => "Phân vân",
        _ => "Chưa phản hồi"
    };

    private static string ArrivalStateLabel(CheckInExportGuestRow g)
    {
        if (g.RsvpStatus == PlanningRsvp.Declined && g.CheckedInCount == 0) return "Đã từ chối";
        if (g.CheckedInCount == 0) return "Chưa đến";
        var target = g.ConfirmedPartySize > 0 ? g.ConfirmedPartySize : g.ExpectedPeople;
        return g.CheckedInCount >= target ? "Đã đến đủ" : "Đến một phần";
    }

    private static string CheckInKindLabel(string kind) => kind switch
    {
        PlanningCheckInKind.Invited => "Khách mời",
        PlanningCheckInKind.InvitedCompanion => "Đi cùng bổ sung",
        PlanningCheckInKind.WalkIn => "Khách vãng lai (Walk-in)",
        _ => kind
    };

    private static string CheckInMethodLabel(string? method) => method switch
    {
        PlanningCheckInMethod.Normal => "Bình thường",
        PlanningCheckInMethod.CounterVerified => "Xác minh tại quầy",
        _ => method ?? ""
    };

    private static string ArrivalRecordLabel(string status) => status switch
    {
        ReceptionArrivalRecord.Waiting => "Arrival — Chờ xử lý",
        ReceptionArrivalRecord.NotAdmitted => "Arrival — Không tiếp nhận",
        ReceptionArrivalRecord.ExceptionEntry => "Arrival — Ngoại lệ",
        _ => status
    };
}

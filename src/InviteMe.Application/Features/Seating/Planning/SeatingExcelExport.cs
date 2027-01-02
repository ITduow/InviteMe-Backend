using ClosedXML.Excel;
using InviteMe.Application.Common.Models;
using InviteMe.Domain.Guests;

namespace InviteMe.Application.Features.Seating.Planning;

public sealed record SeatingExportFile(byte[] Content, string FileName);

public static class SeatingExcelExport
{
    public static byte[] Build(
        PlanningSeatingDto plan,
        string? receptionLabel = null,
        SeatingComparisonDto? comparison = null)
    {
        using var wb = new XLWorkbook();

        var guestsById = plan.Guests.ToDictionary(g => g.Id);
        var placesById = plan.Places.ToDictionary(p => p.Id);
        var assignmentsByTable = plan.Assignments.ToLookup(a => a.TableId);
        var arrivalsByTable = (plan.ArrivalSeats ?? []).ToLookup(a => a.TableId);
        var assignedGuestIds = plan.Assignments.Select(a => a.GuestId).ToHashSet();

        var orderedTables = plan.Tables
            .OrderBy(t => t.IsReserve ? 1 : 0)
            .ThenBy(t => t.Side == "GROOM" ? 0 : t.Side == "BRIDE" ? 1 : 2)
            .ThenBy(t => t.Row ?? int.MaxValue)
            .ThenBy(t => t.Column ?? int.MaxValue)
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();

        var subtitle = string.IsNullOrWhiteSpace(receptionLabel)
            ? "Danh sách sơ đồ chỗ ngồi khách mời"
            : $"Buổi tiệc: {receptionLabel}";

        // Sheet 1 — Tổng quan bàn
        var s1 = wb.Worksheets.Add("Tổng quan bàn");
        var row1 = ExcelWorkbookHelper.WriteTitle(s1, "TỔNG QUAN SƠ ĐỒ BÀN TIỆC", subtitle, 9);
        ExcelWorkbookHelper.WriteHeader(s1, row1,
        [
            "STT",
            "Tên bàn",
            "Loại bàn",
            "Phía",
            "Nhóm quan hệ",
            "Sức chứa",
            "Đã xếp",
            "Còn trống",
            "Đã check-in"
        ]);
        var s1Header = row1++;

        var totalCapacity = 0;
        var totalOccupied = 0;
        var totalCheckedIn = 0;

        for (var i = 0; i < orderedTables.Length; i++)
        {
            var table = orderedTables[i];
            var tableAssignments = assignmentsByTable[table.Id].ToArray();
            var tableArrivals = arrivalsByTable[table.Id].ToArray();
            var occupied = tableAssignments.Length + tableArrivals.Length;
            var free = Math.Max(0, table.Capacity - occupied);
            var checkedIn = tableAssignments.Count(a => placesById.TryGetValue(a.GuestId, out var p) && p.IsCheckedIn)
                            + tableArrivals.Length;

            totalCapacity += table.Capacity;
            totalOccupied += occupied;
            totalCheckedIn += checkedIn;

            ExcelWorkbookHelper.SetInt(s1.Cell(row1, 1), i + 1);
            ExcelWorkbookHelper.SetText(s1.Cell(row1, 2), table.Name);
            ExcelWorkbookHelper.SetText(s1.Cell(row1, 3), TableKindLabel(table));
            ExcelWorkbookHelper.SetText(s1.Cell(row1, 4), SideLabel(table.Side));
            ExcelWorkbookHelper.SetText(s1.Cell(row1, 5), table.Group?.Vietnamese() ?? "Hỗn hợp / Chung");
            ExcelWorkbookHelper.SetInt(s1.Cell(row1, 6), table.Capacity);
            ExcelWorkbookHelper.SetInt(s1.Cell(row1, 7), occupied);
            ExcelWorkbookHelper.SetInt(s1.Cell(row1, 8), free);
            ExcelWorkbookHelper.SetInt(s1.Cell(row1, 9), checkedIn);
            row1++;
        }

        // Totals footer row
        s1.Cell(row1, 2).Value = "TỔNG CỘNG";
        s1.Cell(row1, 2).Style.Font.SetBold(true);
        ExcelWorkbookHelper.SetInt(s1.Cell(row1, 6), totalCapacity);
        ExcelWorkbookHelper.SetInt(s1.Cell(row1, 7), totalOccupied);
        ExcelWorkbookHelper.SetInt(s1.Cell(row1, 8), Math.Max(0, totalCapacity - totalOccupied));
        ExcelWorkbookHelper.SetInt(s1.Cell(row1, 9), totalCheckedIn);
        s1.Range(row1, 1, row1, 9).Style.Font.SetBold(true);
        s1.Range(row1, 1, row1, 9).Style.Fill.SetBackgroundColor(XLColor.FromHtml("#FAF5F6"));
        ExcelWorkbookHelper.FinalizeSheet(s1, s1Header, row1 - 1, 9, autoFilter: orderedTables.Length > 0);

        // Sheet 2 — Danh sách theo bàn
        var s2 = wb.Worksheets.Add("Danh sách theo bàn");
        var row2 = ExcelWorkbookHelper.WriteTitle(s2, "DANH SÁCH KHÁCH THEO TỪNG BÀN", subtitle, 12);
        ExcelWorkbookHelper.WriteHeader(s2, row2,
        [
            "Tên bàn",
            "Loại bàn",
            "Phía bàn",
            "Số ghế",
            "Họ tên khách",
            "Thuộc thiệp mời",
            "Phía khách",
            "Nhóm quan hệ",
            "Trạng thái RSVP",
            "Check-in",
            "SĐT đại diện",
            "Ghi chú"
        ]);
        var s2Header = row2++;

        foreach (var table in orderedTables)
        {
            var regularRows = assignmentsByTable[table.Id]
                .Select(a =>
                {
                    placesById.TryGetValue(a.GuestId, out var place);
                    var guest = place is not null && guestsById.TryGetValue(place.ReceptionInvitationId, out var g) ? g : null;
                    var guestName = place?.Person?.FullName
                        ?? (place?.Position == 1 ? guest?.RecipientName : $"Người đi kèm {place?.Position}")
                        ?? "Chưa có tên";
                    var invitationLabel = guest is null
                        ? ""
                        : string.IsNullOrWhiteSpace(guest.Honorific)
                            ? guest.RecipientName
                            : $"{guest.Honorific.Trim()} {guest.RecipientName}";
                    return new
                    {
                        a.SeatNumber,
                        GuestName = guestName,
                        Invitation = invitationLabel,
                        GuestSide = SideLabel(guest?.Side),
                        Group = guest?.Group.Vietnamese() ?? "",
                        Rsvp = RsvpLabel(place?.Person?.AttendanceStatus, place?.IsDeclined == true),
                        CheckIn = place?.IsCheckedIn == true ? "Đã đến" : "Chưa đến",
                        Phone = guest?.Phone ?? "",
                        Note = guest?.Note ?? ""
                    };
                });

            var walkInRows = arrivalsByTable[table.Id]
                .Select(a => new
                {
                    a.SeatNumber,
                    GuestName = a.GuestName,
                    Invitation = "Khách vãng lai",
                    GuestSide = "Khách phát sinh",
                    Group = "Khách vãng lai",
                    Rsvp = "Vãng lai",
                    CheckIn = "Đã đến",
                    Phone = "",
                    Note = ""
                });

            foreach (var entry in regularRows.Concat(walkInRows).OrderBy(x => x.SeatNumber))
            {
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 1), table.Name);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 2), TableKindLabel(table));
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 3), SideLabel(table.Side));
                ExcelWorkbookHelper.SetInt(s2.Cell(row2, 4), entry.SeatNumber);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 5), entry.GuestName);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 6), entry.Invitation);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 7), entry.GuestSide);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 8), entry.Group);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 9), entry.Rsvp);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 10), entry.CheckIn);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 11), entry.Phone);
                ExcelWorkbookHelper.SetText(s2.Cell(row2, 12), entry.Note);
                row2++;
            }
        }
        ExcelWorkbookHelper.FinalizeSheet(s2, s2Header, Math.Max(s2Header, row2 - 1), 12, autoFilter: row2 > s2Header + 1);

        // Sheet 3 — Chưa xếp chỗ
        var s3 = wb.Worksheets.Add("Chưa xếp chỗ");
        var row3 = ExcelWorkbookHelper.WriteTitle(s3, "DANH SÁCH KHÁCH CHƯA XẾP CHỖ", subtitle, 8);
        ExcelWorkbookHelper.WriteHeader(s3, row3,
        [
            "STT",
            "Họ tên khách",
            "Thuộc thiệp mời",
            "Phía",
            "Nhóm quan hệ",
            "Trạng thái RSVP",
            "Check-in",
            "SĐT đại diện"
        ]);
        var s3Header = row3++;

        var unseated = plan.Places
            .Where(p => !assignedGuestIds.Contains(p.Id) && !(p.IsDeclined && !p.IsCheckedIn))
            .OrderByDescending(p => p.IsCheckedIn)
            .ThenBy(p => guestsById.TryGetValue(p.ReceptionInvitationId, out var g) ? g.RecipientName : "", StringComparer.Ordinal)
            .ThenBy(p => p.Position)
            .ToArray();

        for (var i = 0; i < unseated.Length; i++)
        {
            var place = unseated[i];
            guestsById.TryGetValue(place.ReceptionInvitationId, out var guest);
            var guestName = place.Person?.FullName
                ?? (place.Position == 1 ? guest?.RecipientName : $"Người đi kèm {place.Position}")
                ?? "Chưa có tên";
            var invitationLabel = guest is null
                ? ""
                : string.IsNullOrWhiteSpace(guest.Honorific)
                    ? guest.RecipientName
                    : $"{guest.Honorific.Trim()} {guest.RecipientName}";

            ExcelWorkbookHelper.SetInt(s3.Cell(row3, 1), i + 1);
            ExcelWorkbookHelper.SetText(s3.Cell(row3, 2), guestName);
            ExcelWorkbookHelper.SetText(s3.Cell(row3, 3), invitationLabel);
            ExcelWorkbookHelper.SetText(s3.Cell(row3, 4), SideLabel(guest?.Side));
            ExcelWorkbookHelper.SetText(s3.Cell(row3, 5), guest?.Group.Vietnamese() ?? "");
            ExcelWorkbookHelper.SetText(s3.Cell(row3, 6), RsvpLabel(place.Person?.AttendanceStatus, place.IsDeclined));
            ExcelWorkbookHelper.SetText(s3.Cell(row3, 7), place.IsCheckedIn ? "Đã đến" : "Chưa đến");
            ExcelWorkbookHelper.SetText(s3.Cell(row3, 8), guest?.Phone ?? "");
            row3++;
        }
        ExcelWorkbookHelper.FinalizeSheet(s3, s3Header, Math.Max(s3Header, row3 - 1), 8, autoFilter: unseated.Length > 0);

        if (comparison?.Summary.HasBaseline == true)
        {
            var s4 = wb.Worksheets.Add("Đối chiếu Dự kiến-Chính thức");
            var summary = comparison.Summary;
            var compSubtitle = summary.CapturedAt is { } captured
                ? $"{subtitle} · Chốt mốc dự kiến: {captured.ToOffset(TimeSpan.FromHours(7)):HH:mm dd/MM/yyyy}"
                : subtitle;
            var row4 = ExcelWorkbookHelper.WriteTitle(
                s4,
                "ĐỐI CHIẾU SƠ ĐỒ DỰ KIẾN (GỢI Ý) VÀ CHÍNH THỨC (THỰC TẾ)",
                compSubtitle,
                9);

            // Compact KPI summary strip
            s4.Cell(row4, 1).Value = "Ngồi đúng dự kiến:";
            s4.Cell(row4, 1).Style.Font.SetBold(true);
            s4.Cell(row4, 2).Value = summary.AdherenceRate is { } rate
                ? $"{summary.StayedAtPlannedTableCount}/{summary.PlannedSeatedCount} ({rate:0.0}%)"
                : $"{summary.StayedAtPlannedTableCount}/{summary.PlannedSeatedCount}";
            s4.Cell(row4, 3).Value = "Đã đổi bàn:";
            s4.Cell(row4, 3).Style.Font.SetBold(true);
            ExcelWorkbookHelper.SetInt(s4.Cell(row4, 4), summary.MovedTableCount);
            s4.Cell(row4, 5).Value = "Phát sinh mới:";
            s4.Cell(row4, 5).Style.Font.SetBold(true);
            ExcelWorkbookHelper.SetInt(s4.Cell(row4, 6), summary.NewlySeatedCount);
            s4.Cell(row4, 7).Value = "Rời ghế / Chưa đến:";
            s4.Cell(row4, 7).Style.Font.SetBold(true);
            s4.Cell(row4, 8).Value = $"{summary.RemovedOrReleasedCount} rời / {summary.NoShowCount} chưa đến";
            s4.Range(row4, 1, row4, 9).Style.Fill.SetBackgroundColor(XLColor.FromHtml("#FAF5F6"));
            row4 += 2;

            ExcelWorkbookHelper.WriteHeader(s4, row4,
            [
                "STT",
                "Họ tên khách",
                "Thuộc thiệp mời",
                "Phía",
                "Nhóm quan hệ",
                "Dự kiến (Gợi ý)",
                "Chính thức (Thực tế)",
                "Trạng thái check-in",
                "Biến động"
            ]);
            var s4Header = row4++;

            for (var i = 0; i < comparison.Guests.Count; i++)
            {
                var g = comparison.Guests[i];
                var plannedLabel = g.PlannedTableName is null
                    ? "—"
                    : g.PlannedSeatNumber.HasValue ? $"{g.PlannedTableName} · Ghế {g.PlannedSeatNumber}" : g.PlannedTableName;
                var officialLabel = g.OfficialTableName is null
                    ? "Chưa xếp / Đã trả ghế"
                    : g.OfficialSeatNumber.HasValue ? $"{g.OfficialTableName} · Ghế {g.OfficialSeatNumber}" : g.OfficialTableName;

                ExcelWorkbookHelper.SetInt(s4.Cell(row4, 1), i + 1);
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 2), g.DisplayName);
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 3), g.InvitationName);
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 4), SideLabel(g.Side));
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 5), g.Group?.Vietnamese() ?? (g.IsWalkIn ? "Khách vãng lai" : ""));
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 6), plannedLabel);
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 7), officialLabel);
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 8), g.IsCheckedIn ? "Đã đến" : "Chưa đến");
                ExcelWorkbookHelper.SetText(s4.Cell(row4, 9), ChangeKindLabel(g.ChangeKind, g.IsWalkIn));
                row4++;
            }
            ExcelWorkbookHelper.FinalizeSheet(s4, s4Header, Math.Max(s4Header, row4 - 1), 9, autoFilter: comparison.Guests.Count > 0);
        }

        return ExcelWorkbookHelper.ToBytes(wb);
    }

    private static string ChangeKindLabel(string kind, bool isWalkIn) => kind switch
    {
        SeatChangeKind.MovedTable => "Đổi bàn thực tế",
        SeatChangeKind.AddedNew => isWalkIn ? "Khách vãng lai vào bàn" : "Mới xếp sau chốt mốc",
        SeatChangeKind.RemovedOrReleased => "Rời ghế / Đã trả chỗ",
        _ => "Đúng bàn dự kiến"
    };

    private static string TableKindLabel(PlanningTableDto table) =>
        !table.IsReserve
            ? "Bàn chính"
            : table.ReserveOpenedAt.HasValue
                ? "Bàn dự phòng (Đã mở)"
                : "Bàn dự phòng (Chưa mở)";

    private static string SideLabel(string? side) => side switch
    {
        "GROOM" => "Nhà trai",
        "BRIDE" => "Nhà gái",
        "MUTUAL" => "Chung",
        _ => "Chưa phân phía"
    };

    private static string RsvpLabel(string? status, bool isDeclined) => (status, isDeclined) switch
    {
        ("ATTENDING", _) => "Sẽ tham dự",
        ("MAYBE", _) => "Phân vân",
        ("DECLINED", _) or (_, true) => "Từ chối",
        ("WAITLISTED", _) => "Danh sách chờ",
        _ => "Chưa phản hồi"
    };
}

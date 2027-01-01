namespace InviteMe.Application.Features.Guests.Planning;

public sealed record PlanningImportUpdatePlan(ImportGuestSnapshot Before, ImportGuestSnapshot After,
    string[] Fields, IReadOnlyList<ImportIssue> Errors, IReadOnlyList<ImportIssue> Warnings);

public static class PlanningImportUpdates
{
    public static readonly string[] Fields = ["recipientName", "honorific", "phone", "email", "note", "group", "side", "expectedPeople"];
    public static PlanningImportUpdatePlan Plan(PlanningRow row, PlanningImportDecision decision, ImportGuestSnapshot guest)
    {
        var errors = new List<ImportIssue>(); var warnings = new List<ImportIssue>();
        void Error(string field, string code, string message) => errors.Add(new(row.RowNumber, field, code, message));
        void Warn(string field, string code, string message) => warnings.Add(new(row.RowNumber, field, code, message));
        var selected = decision.SelectedFields?.ToArray() ?? [];
        if (selected.Length == 0 || selected.Distinct().Count() != selected.Length || selected.Any(x => !Fields.Contains(x)))
            Error("selectedFields", "INVALID_UPDATE_FIELDS", "Chọn ít nhất một field hợp lệ, không trùng lặp.");
        if (decision.ExpectedVersion != guest.Version) Error("targetGuestId", "GUEST_VERSION_CONFLICT", "Khách đã thay đổi. Kiểm tra lại preview.");
        var incoming = PlanningImportChecks.FromRow(row);
        bool Has(string field) => selected.Contains(field);
        bool Blank(string field) => field switch {
            "recipientName" => string.IsNullOrWhiteSpace(row.RecipientName), "honorific" => string.IsNullOrWhiteSpace(row.Honorific),
            "phone" => string.IsNullOrWhiteSpace(row.Phone), "email" => string.IsNullOrWhiteSpace(row.Email),
            "note" => string.IsNullOrWhiteSpace(row.Note), "group" => row.Group is null,
            "side" => string.IsNullOrWhiteSpace(row.Side),
            "expectedPeople" => row.ExpectedPeople is null, _ => true };
        foreach (var field in selected.Where(Blank)) Error(field, "EMPTY_UPDATE_FIELD", "Ô trống không được dùng để ghi đè hoặc xóa dữ liệu cũ.");
        // Only the wedding-wide UPDATE contract accepts an explicit total. It never creates guests.
        var allowance = guest.AdditionalGuestAllowance;
        if (Has("expectedPeople") && row.ExpectedPeople is int total)
        {
            if (total < Math.Max(guest.GuestCount, Math.Max(guest.ConfirmedPeople, guest.ProtectedGuestCount)))
                Error("expectedPeople", "PEOPLE_CONFLICT", "Không thể giảm dưới số người RSVP hoặc số khách đã gắn tên, xếp chỗ.");
            else
                allowance = total - guest.GuestCount;
        }
        var after = guest with {
            RecipientName = Has("recipientName") && !Blank("recipientName") ? incoming.RecipientName : guest.RecipientName,
            Honorific = Has("honorific") && !Blank("honorific") ? incoming.Honorific : guest.Honorific,
            Phone = Has("phone") && !Blank("phone") ? incoming.Phone : guest.Phone,
            Email = Has("email") && !Blank("email") ? incoming.Email : guest.Email,
            Note = Has("note") && !Blank("note") ? incoming.Note : guest.Note,
            Group = Has("group") && !Blank("group") ? incoming.Group : guest.Group,
            Side = Has("side") && !Blank("side") ? incoming.Side : guest.Side,
            AdditionalGuestAllowance = allowance,
        };
        var fields = PlanningImportChecks.Diff(guest, after).Select(x => x.Field).ToArray();
        if (allowance != guest.AdditionalGuestAllowance) fields = [.. fields, "expectedPeople"];
        bool Changed(params string[] names) => fields.Any(names.Contains);
        if (Changed("side") && guest.Seated) Error("side", "SIDE_LOCKED_BY_SEATING", "Khách đã được xếp chỗ. Hãy gỡ toàn bộ chỗ trước khi thay đổi phía khách mời.");
        if (guest.Seated && Changed("expectedPeople", "group")) Warn("expectedPeople", "SEATING", "Thông tin lời mời đã đổi sau xếp chỗ. Kiểm tra lại phân bàn và các khách chưa có chỗ.");
        if (guest.InvitationSent && Changed("phone", "email")) Warn("phone", "INVITATION", "Contact đã đổi khi thiệp đã gửi hoặc đang chờ gửi. Kiểm tra việc gửi lại; hệ thống không tự gửi.");
        if (guest.InvitationSent && Changed("recipientName", "honorific")) Warn("recipientName", "INVITATION_CONTENT", "Tên/danh xưng đã đổi khi thiệp đã gửi hoặc đang chờ gửi. Kiểm tra nội dung thiệp.");
        return new(guest, fields.Length == 0 ? guest : after, fields, errors, warnings);
    }
}

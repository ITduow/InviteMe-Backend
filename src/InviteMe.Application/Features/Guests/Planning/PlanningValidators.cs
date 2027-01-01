using System.Text;
using System.Text.RegularExpressions;
using FluentValidation;
using FluentValidation.Results;

namespace InviteMe.Application.Features.Guests.Planning;

public static class PlanningText
{
    public static string Clean(string? value) => Regex.Replace((value ?? "").Normalize(NormalizationForm.FormC).Trim(), @"\s+", " ");
    public static string Key(string? value) => Clean(value).ToUpperInvariant();
    public static bool Valid(string? value, int max, bool required = false, bool phone = false)
    {
        var text = Clean(value);
        return (!required || text.Length > 0) && text.Length <= max &&
            (phone || text.Length == 0 || !"=+@-".Contains(text[0]));
    }
    public static bool ValidDietaryNote(string? value) => (value?.Trim().Length ?? 0) <= GuestPlanningLimits.DietaryNoteMaxLength;
    public static bool ValidSide(string? side) => side is null or "" or "BRIDE" or "GROOM" or "MUTUAL" or "UNSPECIFIED";
    public static bool ValidPhone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var text = value.Trim();
        var digits = Regex.Replace(text, "[^0-9]", "");
        return text.Length <= 30 && Regex.IsMatch(text, @"\A\+?[0-9][0-9 ().-]*\z") &&
            digits.Length is >= 7 and <= 15;
    }

    public static bool ValidEmail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var text = value.Trim();
        if (text.Length > 254 || "=+@-".Contains(text[0]) || text.Any(char.IsWhiteSpace) || text.Contains("..", StringComparison.Ordinal))
            return false;
        return Regex.IsMatch(text, @"\A[^\s@]+@[^\s@.]+\.[^\s@]{2,}\z");
    }

    public static string PhoneKey(string? value) => Regex.Replace(value ?? "", "[^0-9]", "");

    public static string FoldSearch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (global::System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) == global::System.Globalization.UnicodeCategory.NonSpacingMark)
                continue;
            sb.Append(ch switch { 'đ' or 'Đ' => 'd', _ => char.ToLowerInvariant(ch) });
        }
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    public static bool MatchesText(string? target, string foldedQuery) =>
        !string.IsNullOrEmpty(target) && FoldSearch(target).Contains(foldedQuery, StringComparison.Ordinal);

    public static bool MatchesPhone(string? phone, string rawQuery)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(rawQuery)) return false;
        if (phone.Contains(rawQuery, StringComparison.OrdinalIgnoreCase)) return true;
        if (!Regex.IsMatch(rawQuery.Trim(), @"\A[\d\s+\-.()]+\z")) return false;
        var queryDigits = PhoneKey(rawQuery);
        if (queryDigits.Length < 3) return false;
        var phoneDigits = PhoneKey(phone);
        if (phoneDigits.Length == 0) return false;
        if (phoneDigits.Contains(queryDigits, StringComparison.Ordinal)) return true;
        var localPhone = phoneDigits.StartsWith("84", StringComparison.Ordinal) && phoneDigits.Length >= 10
            ? "0" + phoneDigits[2..]
            : phoneDigits;
        var localQuery = queryDigits.StartsWith("84", StringComparison.Ordinal) && queryDigits.Length >= 10
            ? "0" + queryDigits[2..]
            : queryDigits;
        return localPhone.Contains(localQuery, StringComparison.Ordinal);
    }
}

public sealed class PlanningImportMemberValidator : AbstractValidator<PlanningImportMember>
{
    public PlanningImportMemberValidator()
    {
        RuleFor(x => x.RowNumber).GreaterThan(0).WithErrorCode("INVALID_ROW_NUMBER")
            .WithMessage("Số dòng không hợp lệ.");
        RuleFor(x => x.FullName).Must(x => PlanningText.Valid(x, 150, required: true)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Họ và tên bắt buộc (1–150 ký tự) và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Danh xưng tối đa 50 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.Phone).Must(PlanningText.ValidPhone).WithErrorCode("INVALID_PHONE")
            .WithMessage("SĐT cần 7–15 chữ số, có thể có dấu + ở đầu, khoảng trắng, dấu chấm, gạch nối hoặc ngoặc.");
        RuleFor(x => x.Email).Must(PlanningText.ValidEmail).WithErrorCode("INVALID_EMAIL")
            .WithMessage("Email không hợp lệ (tối đa 254 ký tự, không chứa khoảng trắng và cần có tên miền hợp lệ).");
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithErrorCode("INVALID_SIDE")
            .WithMessage("Phía khách mời không hợp lệ.");
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value)).WithErrorCode("INVALID_GROUP")
            .WithMessage("Mối quan hệ không hợp lệ.");
        RuleFor(x => x.Note).Must(x => PlanningText.Valid(x, 2000)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Ghi chú tối đa 2000 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.DietaryNote).Must(PlanningText.ValidDietaryNote).WithErrorCode("INVALID_TEXT")
            .WithMessage(GuestPlanningLimits.DietaryNoteLimitMessage);
    }
}

public sealed class PlanningRowValidator : AbstractValidator<PlanningRow>
{
    public PlanningRowValidator()
    {
        RuleFor(x => x.RowNumber).GreaterThan(0).WithErrorCode("INVALID_ROW_NUMBER")
            .WithMessage("Số dòng không hợp lệ.");
        RuleFor(x => x.RecipientName).Must(x => PlanningText.Valid(x, 150, required: true)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Họ và tên bắt buộc (1–150 ký tự) và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Danh xưng tối đa 50 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.PartyName).Must(x => PlanningText.Valid(x, 150)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Tên nhóm nội bộ tối đa 150 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.Phone).Must(PlanningText.ValidPhone).WithErrorCode("INVALID_PHONE")
            .WithMessage("SĐT cần 7–15 chữ số, có thể có dấu + ở đầu, khoảng trắng, dấu chấm, gạch nối hoặc ngoặc.");
        RuleFor(x => x.Email).Must(PlanningText.ValidEmail).WithErrorCode("INVALID_EMAIL")
            .WithMessage("Email không hợp lệ (tối đa 254 ký tự, không chứa khoảng trắng và cần có tên miền hợp lệ).");
        RuleFor(x => x.Note).Must(x => PlanningText.Valid(x, 2000)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Ghi chú tối đa 2000 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.DietaryNote).Must(PlanningText.ValidDietaryNote).WithErrorCode("INVALID_TEXT")
            .WithMessage(GuestPlanningLimits.DietaryNoteLimitMessage);
        RuleFor(x => x.ExpectedPeople).Must(x => (x ?? 1) is >= 1 and <= GuestPlanningLimits.MaxPartyPlacesPerReception).WithErrorCode("INVALID_EXPECTED_PEOPLE")
            .WithMessage($"Tổng người dự kiến phải là số nguyên từ 1 đến {GuestPlanningLimits.MaxPartyPlacesPerReception}.")
            .Must((row, count) => !count.HasValue || count.Value >= 1 + (row.Members?.Count ?? 0))
            .WithErrorCode("EXPECTED_PEOPLE_BELOW_MEMBERS")
            .WithMessage("Số khách mời không được nhỏ hơn tổng số thành viên có tên trong nhóm.");
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithErrorCode("INVALID_SIDE")
            .WithMessage("Phía khách mời không hợp lệ.");
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value)).WithErrorCode("INVALID_GROUP")
            .WithMessage("Mối quan hệ không hợp lệ.");
        When(x => x.Members is not null, () =>
        {
            RuleForEach(x => x.Members!).NotNull().WithErrorCode("INVALID_IMPORT_MEMBER")
                .WithMessage("Thông tin thành viên không hợp lệ.")
                .SetValidator(new PlanningImportMemberValidator()!);
        });
        When(x => x.ReceptionAllocations is not null, () =>
        {
            RuleFor(x => x.ReceptionAllocations!)
                .Must(list => list.All(a => a is not null && a.ReceptionId != Guid.Empty && a.ExpectedPeople is >= 1 and <= GuestPlanningLimits.MaxPartyPlacesPerReception))
                .WithErrorCode("INVALID_RECEPTION_ALLOCATION")
                .WithMessage($"Phân bổ tiệc không hợp lệ (số khách từ 1 đến {GuestPlanningLimits.MaxPartyPlacesPerReception}).")
                .Must(list => list.Where(a => a is not null).Select(a => a.ReceptionId).Distinct().Count() == list.Count)
                .WithErrorCode("DUPLICATE_RECEPTION_ALLOCATION")
                .WithMessage("Không được phân bổ trùng tiệc trên cùng một dòng.")
                .Must((row, list) => list.All(a => a is not null && (a.MemberRowNumbers is null ||
                    a.MemberRowNumbers.Count <= a.ExpectedPeople && a.MemberRowNumbers.Distinct().Count() == a.MemberRowNumbers.Count &&
                    a.MemberRowNumbers.All(n => n == row.RowNumber || row.Members?.Any(m => m?.RowNumber == n) == true))))
                .WithErrorCode("INVALID_IMPORT_MEMBER_ALLOCATION").WithMessage("Số thành viên được chọn vượt giới hạn khách của tiệc.");
        });
    }
}

public sealed class PlanningImportValidator : AbstractValidator<PlanningImport>
{
    public PlanningImportValidator()
    {
        When(x => x.Decisions is not null, () => {
            RuleFor(x => x.Decisions).Must(x => x!.Count <= 500 && x.All(d => d is not null && d.Action is "SKIP" or "CREATE_SEPARATE" or "UPDATE" or "ALLOCATE_EXISTING"))
                .WithErrorCode("INVALID_DECISIONS")
                .WithMessage("Danh sách quyết định xử lý trùng không hợp lệ.");
        });
        RuleFor(x => x.Rows).Must(x => x is { Count: >= 1 and <= 500 }).WithErrorCode("INVALID_ROWS")
            .WithMessage("Mỗi file cần từ 1 đến 500 dòng khách.");
        When(x => x.Rows is { Count: >= 1 and <= 500 }, () =>
        {
            RuleForEach(x => x.Rows).NotNull().WithErrorCode("INVALID_ROW").WithMessage("Dòng khách không hợp lệ.");
            RuleForEach(x => x.Rows).SetValidator(new PlanningRowValidator()!);
            RuleFor(x => x.Rows).Custom((rows, context) =>
            {
                var seen = new HashSet<int>();
                for (var i = 0; i < rows!.Count; i++)
                    if (rows[i] is { } row)
                        foreach (var line in new[] { row.RowNumber }.Concat(row.Members?.Where(m => m is not null).Select(m => m.RowNumber) ?? []))
                            if (!seen.Add(line)) context.AddFailure(new ValidationFailure($"Rows[{i}].RowNumber", "Số dòng không được trùng.") { ErrorCode = "INVALID_ROW_NUMBER" });
                if (seen.Count > 500) context.AddFailure(new ValidationFailure("Rows", "Mỗi file tối đa 500 khách.") { ErrorCode = "INVALID_ROWS" });
            });
        });
    }

    // Translate FluentValidation paths to original spreadsheet lines without changing the HTTP contract.
    public static IReadOnlyList<ImportIssue> Issues(PlanningImport input, IEnumerable<ValidationFailure> failures) =>
        failures.Select(f =>
        {
            var memberMatch = Regex.Match(f.PropertyName, @"Rows\[(\d+)\]\.Members\[(\d+)\](?:\.(\w+))?$");
            if (memberMatch.Success)
            {
                var rowIndex = int.Parse(memberMatch.Groups[1].Value);
                var memberIndex = int.Parse(memberMatch.Groups[2].Value);
                var parentRow = rowIndex >= 0 && rowIndex < input.Rows?.Count ? input.Rows[rowIndex] : null;
                var member = memberIndex >= 0 && memberIndex < parentRow?.Members?.Count ? parentRow.Members[memberIndex] : null;
                var prop = memberMatch.Groups[3].Success ? memberMatch.Groups[3].Value : "Members";
                var memberField = char.ToLowerInvariant(prop[0]) + prop[1..];
                return new ImportIssue(member?.RowNumber ?? parentRow?.RowNumber ?? 0, memberField, f.ErrorCode, f.ErrorMessage);
            }
            var match = Regex.Match(f.PropertyName, @"Rows\[(\d+)\](?:\.(\w+))?$");
            var index = match.Success ? int.Parse(match.Groups[1].Value) : -1;
            var row = index >= 0 && index < input.Rows?.Count ? input.Rows[index] : null;
            var property = match.Success && match.Groups[2].Success ? match.Groups[2].Value : "Rows";
            var field = char.ToLowerInvariant(property[0]) + property[1..];
            return new ImportIssue(row?.RowNumber ?? 0, field, f.ErrorCode, f.ErrorMessage);
        }).ToArray();
}

public sealed class PlanningGuestQueryValidator : AbstractValidator<PlanningGuestQuery>
{
    public PlanningGuestQueryValidator()
    {
        RuleFor(x => x.Page).InclusiveBetween(1, 100000).WithMessage("Số trang không hợp lệ.");
        RuleFor(x => x.PageSize).InclusiveBetween(1, 100).WithMessage("Kích thước trang phải từ 1 đến 100.");
        RuleFor(x => x.Search).MaximumLength(200).WithMessage("Từ khóa tìm kiếm tối đa 200 ký tự.");
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithMessage("Phía khách mời không hợp lệ.");
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value)).WithMessage("Mối quan hệ không hợp lệ.");
    }
}

public sealed class GuestContactInputValidator : AbstractValidator<GuestContactInput>
{
    public GuestContactInputValidator()
    {
        RuleFor(x => x.FullName).Must(x => PlanningText.Valid(x, 150, required: true)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Họ và tên thành viên bắt buộc (1–150 ký tự) và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Danh xưng tối đa 50 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.Phone).Must(PlanningText.ValidPhone).WithErrorCode("INVALID_PHONE")
            .WithMessage("SĐT cần 7–15 chữ số, có thể có dấu + ở đầu, khoảng trắng, dấu chấm, gạch nối hoặc ngoặc.");
        RuleFor(x => x.Email).Must(PlanningText.ValidEmail).WithErrorCode("INVALID_EMAIL")
            .WithMessage("Email không hợp lệ (tối đa 254 ký tự, không chứa khoảng trắng và cần có tên miền hợp lệ).");
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithErrorCode("INVALID_SIDE")
            .WithMessage("Phía khách mời không hợp lệ.");
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value)).WithErrorCode("INVALID_GROUP")
            .WithMessage("Mối quan hệ không hợp lệ.");
        RuleFor(x => x.Note).Must(x => PlanningText.Valid(x, 2000)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Ghi chú tối đa 2000 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.DietaryNote).Must(PlanningText.ValidDietaryNote).WithErrorCode("INVALID_TEXT")
            .WithMessage(GuestPlanningLimits.DietaryNoteLimitMessage);
    }
}

public sealed class CreatePlanningGuestValidator : AbstractValidator<CreatePlanningGuest>
{
    public CreatePlanningGuestValidator()
    {
        RuleFor(x => x.RecipientName).Must(x => PlanningText.Valid(x, 150, required: true)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Họ và tên bắt buộc (1–150 ký tự) và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Danh xưng tối đa 50 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.ExpectedPeople).InclusiveBetween(0, GuestPlanningLimits.MaxPartyPlacesPerReception).WithErrorCode("INVALID_EXPECTED_PEOPLE")
            .WithMessage(GuestPlanningLimits.PartyPlacesLimitMessage);
        RuleFor(x => x.AdditionalGuestAllowance).InclusiveBetween(0, GuestPlanningLimits.MaxPartyPlacesPerReception - 1)
            .When(x => x.AdditionalGuestAllowance.HasValue)
            .WithErrorCode("PARTY_SIZE_LIMIT")
            .WithMessage(GuestPlanningLimits.PartyPlacesLimitMessage);
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithErrorCode("INVALID_SIDE")
            .WithMessage("Phía khách mời không hợp lệ.");
        RuleFor(x => x.Group).IsInEnum().WithErrorCode("INVALID_GROUP")
            .WithMessage("Mối quan hệ không hợp lệ.");
        RuleFor(x => x.Phone).Must(PlanningText.ValidPhone).WithErrorCode("INVALID_PHONE")
            .WithMessage("SĐT cần 7–15 chữ số, có thể có dấu + ở đầu, khoảng trắng, dấu chấm, gạch nối hoặc ngoặc.");
        RuleFor(x => x.Email).Must(PlanningText.ValidEmail).WithErrorCode("INVALID_EMAIL")
            .WithMessage("Email không hợp lệ (tối đa 254 ký tự, không chứa khoảng trắng và cần có tên miền hợp lệ).");
        RuleFor(x => x.Note).Must(x => PlanningText.Valid(x, 2000)).WithErrorCode("INVALID_TEXT")
            .WithMessage("Ghi chú tối đa 2000 ký tự và không được bắt đầu bằng =, +, @ hoặc -.");
        RuleFor(x => x.DietaryNote).Must(PlanningText.ValidDietaryNote).WithErrorCode("INVALID_TEXT")
            .WithMessage(GuestPlanningLimits.DietaryNoteLimitMessage);
        When(x => x.MemberDetails is not null, () =>
        {
            RuleForEach(x => x.MemberDetails!).NotNull().WithErrorCode("INVALID_TEXT")
                .WithMessage("Thông tin thành viên không hợp lệ.")
                .SetValidator(new GuestContactInputValidator()!);
        });
    }
}

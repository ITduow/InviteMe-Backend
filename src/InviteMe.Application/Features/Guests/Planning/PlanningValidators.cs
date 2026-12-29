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

    public static string PhoneKey(string? value) => Regex.Replace(value ?? "", "[^0-9]", "");
}

public sealed class PlanningRowValidator : AbstractValidator<PlanningRow>
{
    public PlanningRowValidator()
    {
        RuleFor(x => x.RowNumber).GreaterThan(0).WithErrorCode("INVALID_ROW_NUMBER");
        RuleFor(x => x.RecipientName).Must(x => PlanningText.Valid(x, 150, required: true)).WithErrorCode("INVALID_TEXT");
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50)).WithErrorCode("INVALID_TEXT");
        RuleFor(x => x.Phone).Must(PlanningText.ValidPhone).WithErrorCode("INVALID_PHONE")
            .WithMessage("SĐT cần 7–15 chữ số, có thể có dấu + ở đầu, khoảng trắng, dấu chấm, gạch nối hoặc ngoặc.");
        RuleFor(x => x.Email).Cascade(CascadeMode.Stop)
            .MaximumLength(254).WithErrorCode("INVALID_EMAIL")
            .EmailAddress().WithErrorCode("INVALID_EMAIL")
            .Must(x => PlanningText.Valid(x, 254)).WithErrorCode("INVALID_EMAIL")
            .When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.Note).Must(x => PlanningText.Valid(x, 2000)).WithErrorCode("INVALID_TEXT");
        RuleFor(x => x.ExpectedPeople).Must(x => (x ?? 1) is >= 1 and <= GuestPlanningLimits.MaxPartyPlacesPerReception).WithErrorCode("INVALID_EXPECTED_PEOPLE")
            .WithMessage($"Tổng người dự kiến phải là số nguyên từ 1 đến {GuestPlanningLimits.MaxPartyPlacesPerReception}.")
            .Must((row, count) => !count.HasValue || count.Value >= 1 + (row.Members?.Count ?? 0))
            .WithErrorCode("EXPECTED_PEOPLE_BELOW_MEMBERS")
            .WithMessage("Số suất mời không được nhỏ hơn tổng số thành viên có tên trong nhóm.");
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithErrorCode("INVALID_SIDE");
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value)).WithErrorCode("INVALID_GROUP");
        RuleFor(x => x.Members).Must(members => members is null || members.All(m => m is not null && m.RowNumber > 0 &&
            PlanningText.Valid(m.FullName, 150, required: true) && PlanningText.Valid(m.Honorific, 50) && PlanningText.ValidPhone(m.Phone) &&
            PlanningText.ValidSide(m.Side) && (!m.Group.HasValue || Enum.IsDefined(m.Group.Value)) && PlanningText.Valid(m.Note, 2000) &&
            (string.IsNullOrWhiteSpace(m.Email) || PlanningText.Valid(m.Email, 254) && Regex.IsMatch(m.Email, "^[^@]+@[^@]+$"))))
            .WithErrorCode("INVALID_IMPORT_MEMBER").WithMessage("Kiểm tra họ tên, SĐT và email của thành viên.");
        When(x => x.ReceptionAllocations is not null, () =>
        {
            RuleFor(x => x.ReceptionAllocations!)
                .Must(list => list.All(a => a is not null && a.ReceptionId != Guid.Empty && a.ExpectedPeople is >= 1 and <= GuestPlanningLimits.MaxPartyPlacesPerReception))
                .WithErrorCode("INVALID_RECEPTION_ALLOCATION")
                .WithMessage($"Phân bổ tiệc không hợp lệ (số suất từ 1 đến {GuestPlanningLimits.MaxPartyPlacesPerReception}).")
                .Must(list => list.Where(a => a is not null).Select(a => a.ReceptionId).Distinct().Count() == list.Count)
                .WithErrorCode("DUPLICATE_RECEPTION_ALLOCATION")
                .WithMessage("Không được phân bổ trùng tiệc trên cùng một dòng.")
                .Must((row, list) => list.All(a => a is not null && (a.MemberRowNumbers is null ||
                    a.MemberRowNumbers.Count <= a.ExpectedPeople && a.MemberRowNumbers.Distinct().Count() == a.MemberRowNumbers.Count &&
                    a.MemberRowNumbers.All(n => n == row.RowNumber || row.Members?.Any(m => m?.RowNumber == n) == true))))
                .WithErrorCode("INVALID_IMPORT_MEMBER_ALLOCATION").WithMessage("Số thành viên được chọn phải nằm trong số suất của tiệc.");
        });
    }
}

public sealed class PlanningImportValidator : AbstractValidator<PlanningImport>
{
    public PlanningImportValidator()
    {
        When(x => x.Decisions is not null, () => {
            RuleFor(x => x.Decisions).Must(x => x!.Count <= 500 && x.All(d => d is not null && d.Action is "SKIP" or "CREATE_SEPARATE" or "UPDATE" or "ALLOCATE_EXISTING"))
                .WithErrorCode("INVALID_DECISIONS");
        });
        RuleFor(x => x.Rows).Must(x => x is { Count: >= 1 and <= 500 }).WithErrorCode("INVALID_ROWS");
        When(x => x.Rows is { Count: >= 1 and <= 500 }, () =>
        {
            RuleForEach(x => x.Rows).NotNull().WithErrorCode("INVALID_ROW");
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
        RuleFor(x => x.Page).InclusiveBetween(1, 100000);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 100);
        RuleFor(x => x.Search).MaximumLength(200);
        RuleFor(x => x.Side).Must(PlanningText.ValidSide);
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value));
    }
}

public sealed class CreatePlanningGuestValidator : AbstractValidator<CreatePlanningGuest>
{
    public CreatePlanningGuestValidator()
    {
        RuleFor(x => x.RecipientName).Must(x => PlanningText.Valid(x, 150, required: true)).WithErrorCode("INVALID_TEXT");
        RuleFor(x => x.Honorific).Must(x => PlanningText.Valid(x, 50)).WithErrorCode("INVALID_TEXT");
        RuleFor(x => x.ExpectedPeople).InclusiveBetween(0, GuestPlanningLimits.MaxPartyPlacesPerReception).WithErrorCode("INVALID_EXPECTED_PEOPLE")
            .WithMessage(GuestPlanningLimits.PartyPlacesLimitMessage);
        RuleFor(x => x.Side).Must(PlanningText.ValidSide).WithErrorCode("INVALID_SIDE");
        RuleFor(x => x.Group).IsInEnum().WithErrorCode("INVALID_GROUP");
        RuleFor(x => x.Phone).Must(PlanningText.ValidPhone).WithErrorCode("INVALID_PHONE")
            .WithMessage("SĐT cần 7–15 chữ số, có thể có dấu + ở đầu, khoảng trắng, dấu chấm, gạch nối hoặc ngoặc.");
        RuleFor(x => x.Email).Cascade(CascadeMode.Stop)
            .MaximumLength(254).WithErrorCode("INVALID_EMAIL")
            .EmailAddress().WithErrorCode("INVALID_EMAIL")
            .Must(x => PlanningText.Valid(x, 254)).WithErrorCode("INVALID_EMAIL")
            .When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.Note).Must(x => PlanningText.Valid(x, 2000)).WithErrorCode("INVALID_TEXT");
        RuleFor(x => x.DietaryNote).Must(PlanningText.ValidDietaryNote).WithErrorCode("INVALID_TEXT")
            .WithMessage(GuestPlanningLimits.DietaryNoteLimitMessage);
        RuleForEach(x => x.MemberDetails).Must(x => PlanningText.ValidDietaryNote(x?.DietaryNote)).WithErrorCode("INVALID_TEXT")
            .WithMessage(GuestPlanningLimits.DietaryNoteLimitMessage);
    }
}

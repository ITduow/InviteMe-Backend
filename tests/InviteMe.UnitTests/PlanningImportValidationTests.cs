using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;

namespace InviteMe.UnitTests;

public sealed class PlanningImportValidationTests
{
    [Theory]
    [InlineData("UPDATE")]
    [InlineData("ALLOCATE_EXISTING")]
    [InlineData("UNKNOWN")]
    public void UnsupportedActionReportsOriginalSpreadsheetLine(string action)
    {
        var input = new PlanningImport([new(17, "An")], Decisions: [new(17, action)]);
        var errors = new PlanningImportValidator().Validate(input).Errors;
        var issue = Assert.Single(PlanningImportValidator.Issues(input, errors));
        Assert.Equal((17, "action", "IMPORT_ACTION_NOT_SUPPORTED"), (issue.RowNumber, issue.Field, issue.Code));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(10, true)]
    [InlineData(0, false)]
    [InlineData(11, false)]
    [InlineData(500, false)]
    public void ImportCountAndManualAllowanceRespectPartyLimit(int count, bool valid)
    {
        var row = new PlanningRow(2, count == 0 ? "" : "An", Members: Enumerable.Range(1, Math.Max(0, count - 1))
            .Select(i => new PlanningImportMember(i + 2, $"Guest {i}")).ToArray());
        var importErrors = Validate(new([row]));
        Assert.Equal(valid, importErrors.Count == 0);
        var create = new CreatePlanningGuest("An", AdditionalGuestLimitOverride: count - 1);
        var createErrors = new CreatePlanningGuestValidator().Validate(create).Errors;
        Assert.Equal(valid, !createErrors.Any(x => x.PropertyName == "AdditionalGuestLimitOverride"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  ", "  ")]
    [InlineData("0900123456", "nam@example.com")]
    [InlineData("+84 900-123-456", "nam+invite@example.com")]
    [InlineData("(invalid)", "wrong")]
    public void OptionalContactsAreValidated(string? phone, string? email)
    {
        var errors = Validate(new([new(12, "Nam", Phone: phone, Email: email)]));
        if (phone == "(invalid)")
        {
            Assert.Contains(errors, x => x.RowNumber == 12 && x.Field == "phone" && x.Code == "INVALID_PHONE");
            Assert.Contains(errors, x => x.RowNumber == 12 && x.Field == "email" && x.Code == "INVALID_EMAIL");
        }
        else Assert.Empty(errors);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("1234567890123456")]
    [InlineData("0900abc123")]
    [InlineData("++84900123456")]
    [InlineData("=1234567")]
    [InlineData("0900\n123456")]
    public void InvalidPhonesAreRejected(string value) =>
        Assert.Contains(Validate(new([new(2, "Nam", Phone: value)])), x => x.Code == "INVALID_PHONE");

    [Theory]
    [InlineData("nam")]
    [InlineData("nam@")]
    [InlineData("nam@@example.com")]
    [InlineData("@example.com")]
    [InlineData("=nam@example.com")]
    public void InvalidEmailsAreRejected(string value) =>
        Assert.Contains(Validate(new([new(2, "Nam", Email: value)])), x => x.Code == "INVALID_EMAIL");

    [Fact]
    public void OversizedEmailIsRejected() =>
        Assert.Contains(Validate(new([new(2, "Nam", Email: new string('a', 250) + "@example.com")])), x => x.Code == "INVALID_EMAIL");
    private static IReadOnlyList<ImportIssue> Validate(PlanningImport input) =>
        PlanningImportValidator.Issues(input, new PlanningImportValidator().Validate(input).Errors);

    [Fact]
    public void MissingOptionalValuesAreAllowedWithoutInferringFamilyOrSide() =>
        Assert.Empty(Validate(new([new(2, "An")])));

    [Fact]
    public void InvalidRowsAndUnknownEnumGroupsAreRejectedTogether()
    {
        var errors = Validate(new([
            new(2, "An", Members: Enumerable.Range(30, 12).Select(i => new PlanningImportMember(i, "Guest")).ToArray(), Side: "Nhà gái"),
            new(2, "Hoa", Group: (GuestGroupKind)99),
            new(4, "Nam", Group: GuestGroupKind.FRIENDS),
            new(5, "Linh", Group: GuestGroupKind.OTHER), null
        ]));
        Assert.Contains(errors, x => x.Field == "members");
        Assert.Contains(errors, x => x.Field == "side");
        Assert.Contains(errors, x => x.Field == "rowNumber");
        Assert.Contains(errors, x => x.Code == "INVALID_GROUP");
        Assert.Contains(errors, x => x.Code == "INVALID_ROW");
        Assert.DoesNotContain(errors, x => x.RowNumber == 5);
    }

    [Fact]
    public void OtherGroupIsAcceptedAndUnknownEnumIsRejected()
    {
        Assert.Empty(Validate(new([new(2, "An", Group: GuestGroupKind.OTHER)])));
        Assert.Contains(Validate(new([new(2, "An", Group: (GuestGroupKind)99)])),
            x => x.Code == "INVALID_GROUP");
    }

    [Fact]
    public void ValidationErrorsUseSpreadsheetLineRatherThanArrayIndex()
    {
        var errors = Validate(new([new(17, "An", Members: Enumerable.Range(30, 12).Select(i => new PlanningImportMember(i, "Guest")).ToArray()), new(17, "Hoa")]));
        Assert.Contains(errors, x => x.RowNumber == 17 && x.Field == "members" && x.Code == "PARTY_SIZE_LIMIT");
        Assert.Contains(errors, x => x.RowNumber == 17 && x.Field == "rowNumber" && x.Code == "INVALID_ROW_NUMBER");
        Assert.All(errors, x => Assert.Equal(17, x.RowNumber));
    }

    [Fact]
    public void MissingOrOversizedBatchProducesRootErrorWithoutInspectingRows()
    {
        Assert.Contains(Validate(new(null)), x => x.RowNumber == 0 && x.Field == "rows" && x.Code == "INVALID_ROWS");
        Assert.Single(Validate(new(Enumerable.Repeat<PlanningRow?>(null, 501).ToArray())));
    }
}

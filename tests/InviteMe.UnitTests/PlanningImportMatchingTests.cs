using InviteMe.Application.Features.Guests.Planning;

namespace InviteMe.UnitTests;

public sealed class PlanningImportMatchingTests
{
    [Theory]
    [InlineData("0912 345 678")]
    [InlineData("912345678")]
    [InlineData("+84912345678")]
    [InlineData("84912345678")]
    [InlineData("0084912345678")]
    [InlineData("+84 0912 345 678")]
    public void VietnameseContactFormatsShareOneKey(string phone) =>
        Assert.Equal("+84912345678", PlanningImportMatching.PhoneKey(phone));

    [Theory]
    [InlineData("028 3823 4567")]
    [InlineData("+842838234567")]
    [InlineData("00842838234567")]
    public void VietnameseLandlineFormatsShareOneKey(string phone) =>
        Assert.Equal("+842838234567", PlanningImportMatching.PhoneKey(phone));

    [Fact]
    public void InvalidExistingPhoneDoesNotBreakMatching() =>
        Assert.Equal("", PlanningImportMatching.PhoneKey("old invalid contact"));

    [Fact]
    public void NamesPreserveAccentsButIgnoreSpacingAndCase()
    {
        Assert.Equal(PlanningImportMatching.NameKey(" Nguyễn  Văn An "), PlanningImportMatching.NameKey("NGUYỄN VĂN AN"));
        Assert.NotEqual(PlanningImportMatching.NameKey("Hòa"), PlanningImportMatching.NameKey("Hoa"));
    }

    [Fact]
    public void AGroupIsTheSameGroupWhoeverIsNamedFirst()
    {
        Assert.Equal(PlanningImportMatching.NameKey("An & Bình"), PlanningImportMatching.NameKey("bình &  an"));
        Assert.NotEqual(PlanningImportMatching.NameKey("An & Bình"), PlanningImportMatching.NameKey("An & Chi"));
        Assert.NotEqual(PlanningImportMatching.NameKey("An & Bình"), PlanningImportMatching.NameKey("An"));
        Assert.Equal("", PlanningImportMatching.NameKey("  "));
    }
}

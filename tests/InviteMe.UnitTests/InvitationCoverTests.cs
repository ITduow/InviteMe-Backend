using InviteMe.Application.Features.Invitations;
using InviteMe.Domain.Guests;

namespace InviteMe.UnitTests;

// What a guest reads when opening the online invitation. The group name is the couple's private note and may be out of date.
public sealed class InvitationCoverTests
{
    private const string Formal = "chúng cháu", Friendly = "chúng em", Neutral = "";

    private static Guest Person(string name, string? honorific, int order = 1, bool archived = false) => new()
    { Id = Guid.NewGuid(), InvitationOrder = order, FullName = name, Honorific = honorific, ArchivedAt = archived ? DateTimeOffset.UtcNow : null };

    private static (string Label, string Pronoun) Cover(Guest[] members, string? partyName = null, Guid? forGuestId = null)
    {
        var shown = InvitationWording.Render(InvitationWording.Defaults(), InvitationWording.Recipient(Guid.NewGuid(), members, partyName, forGuestId));
        Assert.Contains(shown.RecipientLabel, shown.Content);
        return (shown.RecipientLabel, shown.SenderPronoun);
    }

    [Theory]
    [InlineData("Lê Văn Mới")]
    [InlineData("Lê Văn Cũ")]
    [InlineData("Nhóm đòi nợ")]
    [InlineData(null)]
    public void OneGuestIsAddressedByHonorificAndCurrentNameWhateverTheGroupIsCalled(string? partyName) =>
        Assert.Equal(("bác Lê Văn Mới", Formal), Cover([Person("Lê Văn Mới", " Bác ")], partyName));

    [Fact]
    public void AGuestWithoutAnHonorificGetsTheNeutralWording() =>
        Assert.Equal(("Dương Hải Yến", Neutral), Cover([Person("Dương Hải Yến", "   ")]));

    [Theory]
    [InlineData("Bác", "Bác", "bác Nguyễn Văn An & Trần Thị Hoa", Formal)]
    [InlineData("Chú", "Cô", "chú Nguyễn Văn An & cô Trần Thị Hoa", Formal)]
    [InlineData("Anh", "Chị", "anh Nguyễn Văn An & chị Trần Thị Hoa", Friendly)]
    // Nobody is called by a bare name because somebody else has no honorific yet.
    [InlineData("Bác", null, "bác Nguyễn Văn An & Trần Thị Hoa", Formal)]
    [InlineData(null, "Chị", "Nguyễn Văn An & chị Trần Thị Hoa", Friendly)]
    [InlineData(null, null, "Nguyễn Văn An & Trần Thị Hoa", Neutral)]
    // An elder and a friend share no wording, so neither gets the other's.
    [InlineData("Bác", "Bạn", "bác Nguyễn Văn An & bạn Trần Thị Hoa", Neutral)]
    [InlineData("Bác", "Sếp", "bác Nguyễn Văn An & sếp Trần Thị Hoa", Neutral)]
    public void EveryoneInvitedIsNamedWithTheirOwnHonorific(string? first, string? second, string label, string pronoun)
    {
        Guest[] pair = [Person("Trần Thị Hoa", second, 2), Person("Nguyễn Văn An", first)];
        Assert.Equal((label, pronoun), Cover(pair));
        Assert.Equal((label, pronoun), Cover(pair, "Nguyễn Văn An"));
    }

    [Fact]
    public void ThePersonWhoOpensTheirOwnEmailIsNamedFirst()
    {
        Guest an = Person("An", "Chú", 1), hoa = Person("Hoa", "Cô", 2), removed = Person("Đã xóa", "Bác", 3, archived: true);
        Assert.Equal("cô Hoa & chú An", Cover([an, hoa, removed], null, hoa.Id).Label);
        // Someone removed, or an id from another invitation, changes nothing.
        Assert.Equal("chú An & cô Hoa", Cover([an, hoa, removed], null, removed.Id).Label);
        Assert.Equal("chú An & cô Hoa", Cover([an, hoa, removed], null, Guid.NewGuid()).Label);
    }

    [Theory]
    [InlineData("Gia đình bác Liên")]
    [InlineData(" gia đình bác Liên ")]
    [InlineData("Vợ chồng bác Liên")]
    public void AHouseholdNameIsPrintedAsWrittenAndKeepsTheWordingForElders(string partyName)
    {
        Guest lien = Person("Liên", "Bác", 1), nghia = Person("Nghĩa", "Bác", 2);
        Assert.Equal((partyName.Trim(), Formal), Cover([lien, nghia], partyName, nghia.Id));
    }

    [Theory]
    [InlineData("Gia đình")]
    [InlineData("Đại gia đình nội")]
    [InlineData("Gia đìnhh")]
    public void OnlyANameThatStartsLikeAnAddressCountsAsOne(string partyName) =>
        Assert.Equal("bác Liên", Cover([Person("Liên", "Bác")], partyName).Label);

    [Fact]
    public void AListTooLongForTheCoverNamesThePersonInFront()
    {
        // Seven names of 19 letters and six " & " make 151 characters.
        Guest[] Group(int people) => [.. Enumerable.Range(1, people).Select(i => Person(new string((char)('A' + i), 19), null, i))];
        Assert.DoesNotContain("người thân", Cover(Group(6)).Label);
        var tooLong = Group(7);
        Assert.Equal(new string('B', 19) + " & người thân", Cover(tooLong).Label);
        tooLong[6].Honorific = "Bác";
        Assert.Equal(("bác " + new string('H', 19) + " & người thân", Formal), Cover(tooLong, null, tooLong[6].Id));
    }
}

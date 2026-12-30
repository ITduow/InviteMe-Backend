using InviteMe.Application.Features.Invitations;
using InviteMe.Domain.Guests;

namespace InviteMe.UnitTests;

// PartyName is strictly an internal management label.
// Invitations (online, paper, RSVP hub) always address:
// - the ?for={guestId} member when matching an active member, otherwise the primary member (InvitationOrder, Id)
// - plus "cùng người thân" when the household has 2+ active members.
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
    [InlineData(null)]
    [InlineData("Gia đình bác Liên")]
    [InlineData("Nhóm nợ tiền")]
    [InlineData("Test 2101")]
    public void SoloGuestAlwaysUsesOwnHonorificAndNameRegardlessOfPartyName(string? partyName) =>
        Assert.Equal(("bác Lê Văn Mới", Formal), Cover([Person("Lê Văn Mới", " Bác ")], partyName));

    [Fact]
    public void AGuestWithoutAnHonorificGetsTheNeutralWording() =>
        Assert.Equal(("Dương Hải Yến", Neutral), Cover([Person("Dương Hải Yến", "   ")]));

    [Theory]
    [InlineData(null)]
    [InlineData("Gia đình chú An")]
    [InlineData("Vợ chồng chú An")]
    [InlineData("The Nguyen Family")]
    [InlineData("Nhóm chưa confirm")]
    public void PartyOfTwoOrMoreAlwaysShowsPrimaryRecipientWithCompanionSuffix(string? partyName)
    {
        Guest an = Person("Nguyễn Văn An", "Chú", 1);
        Guest hoa = Person("Trần Thị Hoa", "Cô", 2);
        Guest vy = Person("Nguyễn Vy", "Em", 3);

        Assert.Equal(("chú Nguyễn Văn An cùng người thân", Formal), Cover([hoa, an], partyName));
        Assert.Equal(("chú Nguyễn Văn An cùng người thân", Formal), Cover([an, hoa, vy], partyName));
    }

    [Fact]
    public void ForGuestPersonalizesTheCoverEvenWhenPartyNameIsSet()
    {
        Guest an = Person("An", "Chú", 1), hoa = Person("Hoa", "Cô", 2), removed = Person("Đã xóa", "Bác", 3, archived: true);
        Assert.Equal(("cô Hoa cùng người thân", Formal), Cover([an, hoa, removed], "Gia đình chú An", hoa.Id));
        Assert.Equal(("chú An cùng người thân", Formal), Cover([an, hoa, removed], "Gia đình chú An", an.Id));
        // Removed or foreign guest ID falls back cleanly to the primary member.
        Assert.Equal(("chú An cùng người thân", Formal), Cover([an, hoa, removed], "Gia đình chú An", removed.Id));
        Assert.Equal(("chú An cùng người thân", Formal), Cover([an, hoa, removed], "Gia đình chú An", Guid.NewGuid()));
    }

    [Fact]
    public void SoloMemberWithForGuestDoesNotAddCompanionSuffix()
    {
        Guest an = Person("An", "Anh", 1);
        Assert.Equal(("anh An", Friendly), Cover([an], "Bạn thân", an.Id));
    }

    [Fact]
    public void MissingHonorificOnlyChecksThePrimaryRecipient()
    {
        Guest an = Person("An", "Bác", 1), child = Person("Bé Bông", null, 2), firstMissing = Person("Cường", null, 0);
        Assert.False(InvitationProfile.MissingHonorific([an, child], null));
        Assert.False(InvitationProfile.MissingHonorific([an, child], "Nhóm nội bộ"));
        Assert.True(InvitationProfile.MissingHonorific([firstMissing, an], "Gia đình anh Cường"));
    }
}

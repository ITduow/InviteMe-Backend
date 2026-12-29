using InviteMe.Domain.Guests;
using Xunit;

namespace InviteMe.UnitTests;

public sealed class InvitationProfileTests
{
    [Fact]
    public void RecipientForChannel_Sms_PicksNameHonorificAndPhoneFromSameMember()
    {
        var first = new Guest
        {
            Id = Guid.NewGuid(),
            InvitationOrder = 0,
            FullName = "Nguyễn Văn An",
            Honorific = "Anh",
            Phone = null,
            Email = "an@example.com"
        };
        var second = new Guest
        {
            Id = Guid.NewGuid(),
            InvitationOrder = 1,
            FullName = "Trần Thị Mai",
            Honorific = "Chị",
            Phone = "0901234567",
            Email = null
        };

        var smsRecipient = InvitationProfile.RecipientForChannel([first, second], "SMS");
        Assert.NotNull(smsRecipient);
        Assert.Equal(second.Id, smsRecipient.GuestId);
        Assert.Equal("Trần Thị Mai", smsRecipient.FullName);
        Assert.Equal("Chị", smsRecipient.Honorific);
        Assert.Equal("0901234567", smsRecipient.Phone);
        Assert.Null(smsRecipient.Email);

        var emailRecipient = InvitationProfile.RecipientForChannel([first, second], "EMAIL");
        Assert.NotNull(emailRecipient);
        Assert.Equal(first.Id, emailRecipient.GuestId);
        Assert.Equal("Nguyễn Văn An", emailRecipient.FullName);
        Assert.Equal("Anh", emailRecipient.Honorific);
        Assert.Equal("an@example.com", emailRecipient.Email);
        Assert.Null(emailRecipient.Phone);
    }

    [Fact]
    public void TheInvitationIsAddressedByItsPeopleNotByTheSavedGroupLabel()
    {
        Guest Person(string name, string? honorific, bool archived = false) => new()
        { Id = Guid.NewGuid(), InvitationOrder = 1, FullName = name, Honorific = honorific, ArchivedAt = archived ? DateTimeOffset.UtcNow : null };
        ReceptionInvitation Invitation(params Guest[] members) => new() { PartyName = "Tên cũ", Members = [.. members] };

        var solo = Invitation(Person("An", " Anh "), Person("Đã xóa", "Bác", archived: true));
        Assert.Equal(("An", "Anh"), (solo.RecipientName, solo.Honorific));
        // The person invited first is named first, whatever the alphabet says; one honorific never stands in front of several names.
        Guest Placed(string name, int order, string? honorific = null) { var person = Person(name, honorific); person.InvitationOrder = order; return person; }
        var group = Invitation(Placed("Bạn Hai", 3), Placed("An", 2, "Anh"), Placed("Hoa", 1, "Chị"));
        Assert.Equal(("Hoa & An & Bạn Hai", null), (group.RecipientName, group.Honorific));
        // Two elders are both "Bác": letters and thanks must not fall back to the wording for friends.
        var elders = Invitation(Placed("Sơn", 1, "Bác"), Placed("Mai", 2, " bác "));
        Assert.Equal(("Sơn & Mai", "Bác"), (elders.RecipientName, elders.Honorific));
        Assert.Null(Invitation(Placed("Sơn", 1, "Bác"), Placed("Mai", 2)).Honorific);
        // Too many names to list: "Bác Nhóm 8 khách" would be nonsense.
        Assert.Null(Invitation([.. Enumerable.Range(1, 8).Select(i => Placed(new string('A', 20) + i, i, "Bác"))]).Honorific);
        Assert.Null(Invitation(Person("An", "  ")).Honorific);
        // Nobody left: the label is all there is.
        Assert.Equal(("Tên cũ", null), (Invitation().RecipientName, Invitation().Honorific));
    }

    [Fact]
    public void RecipientForChannel_SkipsArchivedMembers()
    {
        var archived = new Guest
        {
            Id = Guid.NewGuid(),
            InvitationOrder = 0,
            FullName = "Archived Member",
            Honorific = "Anh",
            Phone = "0999999999",
            ArchivedAt = DateTimeOffset.UtcNow
        };
        var active = new Guest
        {
            Id = Guid.NewGuid(),
            InvitationOrder = 1,
            FullName = "Active Member",
            Honorific = "Cô",
            Phone = "0911111111"
        };

        var recipient = InvitationProfile.RecipientForChannel([archived, active], "SMS");
        Assert.NotNull(recipient);
        Assert.Equal(active.Id, recipient.GuestId);
        Assert.Equal("Active Member", recipient.FullName);
        Assert.Equal("Cô", recipient.Honorific);
        Assert.Equal("0911111111", recipient.Phone);
    }

    [Fact]
    public void ResolveCoverRecipient_PrefersExplicitPartyNameWithoutHonorificOrCompanions()
    {
        var m1 = new Guest { Id = Guid.NewGuid(), InvitationOrder = 1, FullName = "Bùi Thị Liên", Honorific = "Bác" };
        var m2 = new Guest { Id = Guid.NewGuid(), InvitationOrder = 2, FullName = "Nguyễn Hữu Nghĩa", Honorific = "Bác" };

        var result = InvitationProfile.ResolveCoverRecipient([m1, m2], "Gia đình Bác Liên", m2.Id);

        Assert.Equal("Gia đình Bác Liên", result.RecipientName);
        Assert.Null(result.Honorific);
        Assert.False(result.HasCompanions);
    }

    [Fact]
    public void ResolveCoverRecipient_UsesForGuestIdWhenPartyNameIsNull()
    {
        var m1 = new Guest { Id = Guid.NewGuid(), InvitationOrder = 1, FullName = "Bùi Thị Liên", Honorific = "Bác" };
        var m2 = new Guest { Id = Guid.NewGuid(), InvitationOrder = 2, FullName = "Nguyễn Hữu Nghĩa", Honorific = "Bác" };

        var result = InvitationProfile.ResolveCoverRecipient([m1, m2], null, m2.Id);

        Assert.Equal("Nguyễn Hữu Nghĩa", result.RecipientName);
        Assert.Equal("Bác", result.Honorific);
        Assert.True(result.HasCompanions);
    }

    [Fact]
    public void ResolveCoverRecipient_FallsBackToFirstActiveMemberWhenForGuestIdInvalidOrArchived()
    {
        var m1 = new Guest { Id = Guid.NewGuid(), InvitationOrder = 1, FullName = "Hoàng Thị Nga", Honorific = "Cô" };
        var m2 = new Guest { Id = Guid.NewGuid(), InvitationOrder = 2, FullName = "Nguyễn Văn Thắng", Honorific = "Chú", ArchivedAt = DateTimeOffset.UtcNow };

        var missingResult = InvitationProfile.ResolveCoverRecipient([m1, m2], null, Guid.NewGuid());
        Assert.Equal("Hoàng Thị Nga", missingResult.RecipientName);
        Assert.Equal("Cô", missingResult.Honorific);
        Assert.False(missingResult.HasCompanions);

        var archivedResult = InvitationProfile.ResolveCoverRecipient([m1, m2], null, m2.Id);
        Assert.Equal("Hoàng Thị Nga", archivedResult.RecipientName);
        Assert.Equal("Cô", archivedResult.Honorific);
        Assert.False(archivedResult.HasCompanions);
    }

    [Fact]
    public void ResolveCoverRecipient_SoloGuestHasNoCompanionsAndTrimsBlankHonorific()
    {
        var solo = new Guest { Id = Guid.NewGuid(), InvitationOrder = 1, FullName = "Dương Hải Yến", Honorific = "   " };

        var result = InvitationProfile.ResolveCoverRecipient([solo], null, solo.Id);

        Assert.Equal("Dương Hải Yến", result.RecipientName);
        Assert.Null(result.Honorific);
        Assert.False(result.HasCompanions);
    }
}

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
    public void ResolveCoverRecipient_AlwaysFitsThePrintedCardRecord()
    {
        // printed_card_records keeps 150 characters; one endless name must not stop the whole batch from printing.
        Guest Named(int length, int order) => new() { Id = Guid.NewGuid(), InvitationOrder = order, FullName = new string('A', length), Honorific = "Bác" };
        Assert.Equal($"{new string('A', 130)} cùng người thân", InvitationProfile.ResolveCoverRecipient([Named(130, 1), Named(130, 2)], null).RecipientName);
        Assert.Equal(new string('A', 150), InvitationProfile.ResolveCoverRecipient([Named(150, 1), Named(10, 2)], null).RecipientName);
        Assert.Equal("Bác", InvitationProfile.ResolveCoverRecipient([Named(150, 1), Named(10, 2)], null).Honorific);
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
}

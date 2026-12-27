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

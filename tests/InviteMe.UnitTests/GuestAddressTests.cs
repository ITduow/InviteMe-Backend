using InviteMe.Application.Features.AI;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Domain.AI;

namespace InviteMe.UnitTests;

// One text written with "bạn" / "chúng mình" reaches every guest in the form of address the couple chose for them.
public sealed class GuestAddressTests
{
    private static readonly ThankYouVoice Elder = ThankYouVoices.For([], "Lan", "Bác");
    private static readonly ThankYouVoice Friend = ThankYouVoices.For([], "Lan", null);

    [Fact]
    public void NeutralTextFollowsTheGuestAndStaysUntouchedForFriends()
    {
        const string text = "Chúng mình rất mong được đón bạn. Bạn đến cùng bạn bè nhé!";
        Assert.Equal("Chúng cháu rất mong được đón bác. Bác đến cùng bạn bè nhé!", ThankYouPronouns.Address(text, Elder));
        Assert.Equal(text, ThankYouPronouns.Address(text, Friend));
    }

    [Theory]
    [InlineData("EXTRA_PEOPLE", true, "chưa sắp xếp được chỗ")]
    [InlineData("LOCKED", true, "chưa thể áp dụng thay đổi bác gửi")]
    [InlineData("DEADLINE_PASSED", true, "chưa thể áp dụng thay đổi bác gửi")]
    [InlineData("LOCKED", false, "chưa thể nhận phản hồi bác gửi")]
    public void ChangeNotAcceptedIsPoliteAndOnlyMentionsASavedAnswerWhenThereIsOne(string reason, bool saved, string expected)
    {
        var text = ThankYouPronouns.Address(InviteMe.Application.Features.Rsvps.RsvpMessages.ChangeNotAccepted(reason, saved), Elder);
        Assert.Contains(expected, text);
        Assert.Equal(saved, text.Contains("trước đó của bác vẫn được giữ nguyên"));
        Assert.Contains("Bác vui lòng liên hệ gia đình", text);
        Assert.DoesNotContain("bạn", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("từ chối", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EmailBodyAndFooterUseTheSameFormOfAddress()
    {
        var elder = Email(Elder);
        Assert.Contains("Chúng cháu mong gặp bác.", elder.PlainText);
        Assert.Contains("Rất mong được gặp bác trong ngày vui.", System.Net.WebUtility.HtmlDecode(elder.Html));
        Assert.DoesNotContain("gặp bạn", System.Net.WebUtility.HtmlDecode(elder.Html));
        var friend = Email(null);
        Assert.Contains("Chúng mình mong gặp bạn.", friend.PlainText);
        Assert.Contains("Rất mong được gặp bạn trong ngày vui.", System.Net.WebUtility.HtmlDecode(friend.Html));

        static RenderedInvitationEmail Email(ThankYouVoice? voice) => InvitationEmailRenderer.Render(Guid.NewGuid(), "An & Bình", "Lan",
            "Chúng mình mong gặp bạn.", DateTimeOffset.UtcNow, "Nhà hàng", null, "Asia/Ho_Chi_Minh", null, "https://api.test",
            "https://app.test/invite/x", "https://api.test/qr", voice: voice);
    }

    [Fact]
    public void SmsUsesTheFormOfAddressForDefaultAndCustomCopy()
    {
        Assert.Equal("Rất mong được đón bác trong ngày vui.", InvitationMessageTemplate.AddressSms(null, Elder));
        Assert.Equal("Rất mong được đón bạn trong ngày vui.", InvitationMessageTemplate.AddressSms(null, Friend));
        Assert.Equal("Chúng cháu mời bác đến chung vui.", InvitationMessageTemplate.AddressSms("Chúng mình mời bạn đến chung vui.", Elder));
    }

    [Fact]
    public void SmsAdaptsManualNonNeutralPronounsForFriendsAndAllRoles()
    {
        var sister = ThankYouVoices.For([], "Hoa", "Chị");
        var younger = ThankYouVoices.For([], "Huy", "Em");

        const string manualCopy = "Thân mời {{GuestName}} đến dự tiệc cùng chúng em. Rất mong được đón anh chị!\n{{RsvpButton: Xác nhận tham dự}}";

        var friendAddressed = InvitationMessageTemplate.AddressSms(manualCopy, Friend);
        Assert.Contains("cùng chúng mình. Rất mong được đón bạn!", friendAddressed);
        Assert.DoesNotContain("chúng em", friendAddressed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("anh chị", friendAddressed, StringComparison.OrdinalIgnoreCase);

        var sisterAddressed = InvitationMessageTemplate.AddressSms(manualCopy, sister);
        var sisterRendered = InvitationMessageTemplate.RenderSms(sisterAddressed, sister.Name, "Minh & Lan", null, "Asia/Ho_Chi_Minh", "https://app.test/invite/abc");
        Assert.Contains("Thân mời Chị Hoa đến dự tiệc cùng chúng em. Rất mong được đón chị!", sisterRendered);
        Assert.Contains("Xác nhận tham dự: https://app.test/invite/abc", sisterRendered);

        var youngerAddressed = InvitationMessageTemplate.AddressSms(manualCopy, younger);
        var youngerRendered = InvitationMessageTemplate.RenderSms(youngerAddressed, younger.Name, "Minh & Lan", null, "Asia/Ho_Chi_Minh", "https://app.test/invite/def");
        Assert.Contains("Thân mời Em Huy đến dự tiệc cùng anh chị. Rất mong được đón em!", youngerRendered);

        var elderAddressed = InvitationMessageTemplate.AddressSms("Chúng cháu kính mời bạn đến chung vui!", Friend);
        Assert.Equal("Chúng mình kính mời bạn đến chung vui!", elderAddressed);
    }

    [Theory]
    [InlineData("Em", "Bác", "Em")]
    [InlineData(null, "Chị", "Chị")]
    [InlineData("   ", "Bác", "Bác")]
    [InlineData(null, "   ", null)]
    public void MemberHonorificFallsBackToPartyHonorificWhenBlankOrMissing(string? memberHonorific, string? partyHonorific, string? expected)
    {
        Assert.Equal(expected, ThankYouVoices.ResolveHonorific(memberHonorific, partyHonorific));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void ReminderSpeaksToElders(bool maybe)
    {
        var elder = RsvpReminderRules.Message("Lan", "Tiệc cưới", null, TimeZoneInfo.Utc, maybe, "Bác").Content;
        Assert.StartsWith("Chào bác Lan,", elder, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cảm ơn bác!", elder);
        Assert.DoesNotContain("bạn", elder, StringComparison.OrdinalIgnoreCase);
        var friend = RsvpReminderRules.Message("Lan", "Tiệc cưới", null, TimeZoneInfo.Utc, maybe).Content;
        Assert.StartsWith("Chào Lan,", friend);
        Assert.Contains("Cảm ơn bạn!", friend);
    }
}

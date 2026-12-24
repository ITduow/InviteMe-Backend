using FluentValidation;
using InviteMe.Application.Features.AI.ThankYouMessages;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Domain.AI;

namespace InviteMe.UnitTests;

public class ThankYouSmsTextTests
{
    [Fact]
    public void Render_includes_name_without_a_link_and_counts_unicode_segments()
    {
        var text = ThankYouSmsText.Render("Cảm ơn bạn!", ThankYouVoice.Plain("Nguyễn An"), "Đám cưới Minh và Lan");
        Assert.DoesNotContain("http", text);
        Assert.Contains("Nguyễn An", text);
        Assert.Contains("Đám cưới Minh và Lan", text);
        Assert.Equal("UCS-2", SmsSegmentCounter.Measure(text).Encoding);
        Assert.InRange(SmsSegmentCounter.CountSegments(text), 1, 3);
    }

    [Fact]
    public void Segment_count_includes_the_full_recipient_name()
    {
        // 160 + 34 fixed characters fit in 3 UCS-2 parts (201 units); only the 19-character name pushes it to a 4th part.
        var text = new string('ế', 160);
        var withoutName = ThankYouSmsText.Render(text, ThankYouVoice.Plain(""), "Đám cưới Minh và Lan");
        var withName = ThankYouSmsText.Render(text, ThankYouVoice.Plain("Nguyễn Thị Minh Anh"), "Đám cưới Minh và Lan");
        Assert.Equal(3, SmsSegmentCounter.CountSegments(withoutName));
        Assert.Equal(4, SmsSegmentCounter.CountSegments(withName));
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("Hello {{GuestName}}")]
    [InlineData("")]
    public void Validate_rejects_links_placeholders_and_empty_copy(string content) =>
        Assert.Throws<ValidationException>(() => ThankYouSmsText.Validate(content));
}

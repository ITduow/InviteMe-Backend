using InviteMe.Application.Features.AI;
using InviteMe.Application.Features.AI.ThankYouMessages;
using InviteMe.Application.Features.AI.ThankYouTemplates;
using InviteMe.Application.Features.Invitations;
using InviteMe.Domain.AI;

namespace InviteMe.UnitTests;

public class ThankYouVoiceTests
{
    [Theory]
    [InlineData("Bác", "Nguyễn Văn Hùng", "Bác Nguyễn Văn Hùng", "bác", "chúng cháu")]
    [InlineData("  cô  giáo ", "Mai", "Cô giáo Mai", "cô giáo", "chúng cháu")]
    [InlineData("Cô chú", "Bảy", "Cô chú Bảy", "cô chú", "chúng cháu")]
    [InlineData("Anh", "Trần Nam", "Anh Trần Nam", "anh", "chúng em")]
    [InlineData("Anh/Chị", "Linh", "Anh/Chị Linh", "anh/chị", "chúng em")]
    [InlineData("Bạn", "Lan", "Bạn Lan", "bạn", "chúng mình")]
    [InlineData("Bác", "Bác Hùng", "Bác Hùng", "bác", "chúng cháu")]
    [InlineData(null, "Lan", "Lan", "bạn", "chúng mình")]
    [InlineData("  ", "Lan", "Lan", "bạn", "chúng mình")]
    [InlineData("<b>", "Lan", "Lan", "bạn", "chúng mình")]
    public void VoiceFollowsTheInvitationWordingTable(string? honorific, string name, string expectedName, string guest, string couple) =>
        Assert.Equal(new ThankYouVoice(expectedName, guest, couple), ThankYouVoices.For(InvitationWording.Defaults(), name, honorific));

    [Fact]
    public void TheCouplesOwnWordingWinsAndAnEmptyPronounFallsBackToTheBuiltInTable()
    {
        WordingPreset[] presets =
        [
            new(Guid.NewGuid(), "Chung", "Mời {{recipientLabel}}", "", true, []),
            new(Guid.NewGuid(), "Thầy cô", "Mời {{recipientLabel}}", "chúng em", false, ["Thầy"]),
            new(Guid.NewGuid(), "Lớn tuổi", "Mời {{recipientLabel}}", "", false, ["Bác"])
        ];
        Assert.Equal("chúng em", ThankYouVoices.For(presets, "Long", "Thầy").CouplePronoun);
        Assert.Equal("chúng cháu", ThankYouVoices.For(presets, "Hùng", "Bác").CouplePronoun);
    }

    [Fact]
    public void LetterAddressesAnElderThroughoutAndCapitalizesSentenceStarts()
    {
        const string template = "Kính gửi {{GuestName}},\n{{CouplePronoun}} cảm ơn {{GuestPronoun}}. {{GuestPronoun}} nhớ giữ sức khỏe!\n{{GiftThanks}}";
        Assert.True(ThankYouContent.IsValid(template, includeGiftAmount: true));
        Assert.Equal("Kính gửi Bác Hùng,\nChúng cháu cảm ơn bác. Bác nhớ giữ sức khỏe!\nChúng cháu rất trân trọng món quà 500.000đ bác dành tặng.",
            ThankYouContent.Render(template, new("Bác Hùng", "bác", "chúng cháu"), 500_000));
    }

    [Fact]
    public void GuestDataIsNeverReadAsAPlaceholder() =>
        Assert.Equal("Cảm ơn {{CouplePronoun}} nhé", ThankYouMessageContent.Render("Cảm ơn {{GuestName}} nhé",
            new("{{CouplePronoun}}", "bác", "chúng cháu"), null));

    [Fact]
    public void DefaultSmsSpeaksToAnElder() =>
        Assert.Equal("Bác Hùng thân mến, Cảm ơn bác đã dành tình cảm cho chúng cháu!\n— Minh và Lan",
            ThankYouSmsText.Render(ThankYouSmsText.Validate(null), new("Bác Hùng", "bác", "chúng cháu"), "Minh và Lan"));

    [Theory]
    [InlineData("Chúng mình cảm ơn bạn.", "{{CouplePronoun}} cảm ơn {{GuestPronoun}}.")]
    [InlineData("Chúc anh/chị vui, chúc anh chị khỏe", "Chúc {{GuestPronoun}} vui, chúc {{GuestPronoun}} khỏe")]
    [InlineData("Cảm ơn bạn bè, các bạn, tình bạn và anh chị em", "Cảm ơn bạn bè, các bạn, tình bạn và anh chị em")]
    [InlineData("Bạn thật tốt", "{{GuestPronoun}} thật tốt")]
    public void FixedWordsBecomeBlanks(string text, string expected) =>
        Assert.Equal(expected, ThankYouPronouns.FromFixedWords(text));

    [Theory]
    [InlineData("FORMAL")]
    [InlineData("WARM")]
    [InlineData("FRIENDLY")]
    public void BuiltInLettersHaveNoFixedFormOfAddress(string tone)
    {
        foreach (var variant in Enumerable.Range(0, 3))
        {
            var letter = ThankYouGenerationPolicy.Fallback(tone, true, variant);
            Assert.Equal(letter, ThankYouPronouns.FromFixedWords(letter));
            var elder = ThankYouContent.Render(letter, new("Bác Hùng", "bác", "chúng cháu"), 500_000);
            Assert.DoesNotContain("bạn", elder, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("chúng mình", elder, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("Chị", "Hoa", "Chị Hoa", "chị", "chúng em")]
    [InlineData("Anh", "Minh", "Anh Minh", "anh", "chúng em")]
    [InlineData("Bác", "Hùng", "Bác Hùng", "bác", "chúng cháu")]
    [InlineData("Cô chú", "Bảy", "Cô chú Bảy", "cô chú", "chúng cháu")]
    [InlineData("Em", "Huy", "Em Huy", "em", "anh chị")]
    public void VoiceRespectsExplicitHonorificForSisterBrotherElderAndYounger(string? honorific, string name, string expectedName, string guest, string couple) =>
        Assert.Equal(new ThankYouVoice(expectedName, guest, couple), ThankYouVoices.For(InvitationWording.Defaults(), name, honorific));

    [Theory]
    [InlineData(null, "Anh Thư")]
    [InlineData("", "Anh Đào")]
    [InlineData("   ", "Anh Minh")]
    [InlineData(null, "Chị Hoa")]
    public void VoiceDoesNotGuessHonorificFromGuestNameWhenHonorificIsEmpty(string? honorific, string name)
    {
        var voice = ThankYouVoices.For(InvitationWording.Defaults(), name, honorific);
        Assert.Equal(new ThankYouVoice(name, "bạn", "chúng mình"), voice);

        var rendered = ThankYouContent.Render("Cảm ơn {{GuestPronoun}} đã gửi lời chúc đến {{CouplePronoun}}.", voice);
        Assert.DoesNotContain("Cảm ơn anh", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RenderAdaptsFixedChúngMìnhAndBạnForChịInBothEmailAndSms()
    {
        var voice = ThankYouVoices.For(InvitationWording.Defaults(), "Hoa", "Chị");
        const string template = "Gửi {{GuestName}} thân thương,\nChúng mình xin gửi lời cảm ơn chân thành đến bạn. Chúc bạn luôn hạnh phúc!";
        var rendered = ThankYouContent.Render(template, voice);
        Assert.Equal("Gửi Chị Hoa thân thương,\nChúng em xin gửi lời cảm ơn chân thành đến chị. Chúc chị luôn hạnh phúc!", rendered);

        var sms = ThankYouSmsText.Render("Chúng mình cảm ơn bạn rất nhiều!", voice, "Minh và Lan");
        Assert.Equal("Chị Hoa thân mến, Chúng em cảm ơn chị rất nhiều!\n— Minh và Lan", sms);
    }
}

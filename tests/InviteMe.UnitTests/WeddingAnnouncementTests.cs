using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Weddings.Announcements;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.UnitTests;

public sealed class WeddingAnnouncementTests
{
    [Fact]
    public void NormalizeAndValidateAcceptsCleanAnnouncementAndDeduplicatesGallery()
    {
        var (template, content) = AnnouncementRules.NormalizeAndValidate("elegant-ivory", new AnnouncementContent(
            Headline: "  Trân trọng\nbáo tin vui  ",
            CoupleNames: "Minh Anh & Quốc Bảo",
            Message: "Chúng mình rất hạnh phúc được chia sẻ tin vui ngày thành hôn cùng những người thân thương.",
            CeremonyDateText: "Chủ Nhật, 20 tháng 12 năm 2026",
            CoverImageUrl: "/media/weddings/cover.jpg",
            GalleryImageUrls: ["/media/weddings/1.jpg", "/media/weddings/1.jpg", "https://cdn.example.com/2.jpg"],
            ShowCeremonyDate: true,
            AllowWishes: true,
            ShowWebsiteLink: false));

        Assert.Equal("elegant-ivory", template);
        Assert.Equal("Trân trọng báo tin vui", content.Headline);
        Assert.Equal(["/media/weddings/1.jpg", "https://cdn.example.com/2.jpg"], content.GalleryImageUrls);
    }

    [Theory]
    [InlineData("unknown-theme", "Tiêu đề", "A & B", "Lời báo hỷ hợp lệ đủ dài hơn mười ký tự.", "ANNOUNCEMENT_TEMPLATE_INVALID")]
    [InlineData("classic-red", "A", "A & B", "Lời báo hỷ hợp lệ đủ dài hơn mười ký tự.", "ANNOUNCEMENT_HEADLINE_INVALID")]
    [InlineData("classic-red", "Tiêu đề hợp lệ", "X", "Lời báo hỷ hợp lệ đủ dài hơn mười ký tự.", "ANNOUNCEMENT_COUPLE_INVALID")]
    [InlineData("classic-red", "Tiêu đề hợp lệ", "Minh & Lan", "Ngắn", "ANNOUNCEMENT_MESSAGE_INVALID")]
    [InlineData("classic-red", "Tiêu đề hợp lệ", "Minh & Lan", "<script>alert(1)</script> lời báo hỷ", "ANNOUNCEMENT_MESSAGE_INVALID")]
    public void NormalizeAndValidateRejectsInvalidTemplateHeadlineCoupleOrMessage(
        string template, string headline, string couple, string message, string expectedCode)
    {
        var ex = Assert.Throws<ApplicationProblemException>(() => AnnouncementRules.NormalizeAndValidate(
            template, new AnnouncementContent(headline, couple, message)));
        Assert.Equal(expectedCode, ex.Code);
    }

    [Fact]
    public void NormalizeAndValidateRejectsMoreThanSixGalleryImagesOrJavascriptUrl()
    {
        var seven = Enumerable.Range(1, 7).Select(i => $"/media/weddings/{i}.jpg").ToArray();
        var tooMany = Assert.Throws<ApplicationProblemException>(() => AnnouncementRules.NormalizeAndValidate(
            "classic-red", new AnnouncementContent("Báo tin vui", "Minh & Lan", "Chúng mình trân trọng báo tin vui ngày thành hôn.", GalleryImageUrls: seven)));
        Assert.Equal("ANNOUNCEMENT_GALLERY_LIMIT", tooMany.Code);

        var badUrl = Assert.Throws<ApplicationProblemException>(() => AnnouncementRules.NormalizeAndValidate(
            "classic-red", new AnnouncementContent("Báo tin vui", "Minh & Lan", "Chúng mình trân trọng báo tin vui ngày thành hôn.", CoverImageUrl: "javascript:alert(1)")));
        Assert.Equal("ANNOUNCEMENT_IMAGE_INVALID", badUrl.Code);
    }

    [Theory]
    [InlineData("Chúng mình rất hạnh phúc báo tin vui lễ thành hôn đến những người thân thương dù ở xa.", true)]
    [InlineData("Quét mã VietQR để gửi tiền mừng cho chúng mình nhé mọi người ơi!", false)]
    [InlineData("Vui lòng xác nhận tham dự RSVP trước ngày 20 để sắp xếp bàn tiệc.", false)]
    [InlineData("Xem thêm tại https://example.com và gửi phong bì nhé.", false)]
    [InlineData("Quá ngắn.", false)]
    public void IsSafeAiCopyBlocksMoneyGiftRsvpLinksAndShortText(string candidate, bool expected)
    {
        Assert.Equal(expected, AnnouncementRules.IsSafeAiCopy(candidate));
    }

    [Fact]
    public void DomainLifecycleTracksDraftPublishAndUnpublishVersions()
    {
        var now = DateTimeOffset.UtcNow;
        var entity = WeddingAnnouncement.Create(Guid.NewGuid(), "classic-red", "{\"headline\":\"Báo hỷ\"}", now);
        Assert.Equal(AnnouncementPublicationStatus.DRAFT, entity.Status);
        Assert.Equal(1, entity.Version);

        entity.Publish("{\"templateKey\":\"classic-red\"}", now.AddMinutes(1));
        Assert.Equal(AnnouncementPublicationStatus.PUBLISHED, entity.Status);
        Assert.Equal(2, entity.Version);
        Assert.NotNull(entity.PublishedAt);

        entity.SaveDraft("photo-story", "{\"headline\":\"Bản nháp mới\"}", now.AddMinutes(2));
        Assert.Equal(AnnouncementPublicationStatus.PUBLISHED, entity.Status);
        Assert.Equal(3, entity.Version);
        Assert.Equal("{\"templateKey\":\"classic-red\"}", entity.PublishedSnapshotJson);

        entity.Unpublish(now.AddMinutes(3));
        Assert.Equal(AnnouncementPublicationStatus.UNPUBLISHED, entity.Status);
        Assert.Equal(4, entity.Version);
    }

    [Fact]
    public void DomainForceUnpublishLocksAndBlocksRepublishUntilAdminUnlocks()
    {
        var now = DateTimeOffset.UtcNow;
        var adminId = Guid.NewGuid();
        var entity = WeddingAnnouncement.Create(Guid.NewGuid(), "classic-red", "{}", now);
        entity.Publish("{}", now.AddMinutes(1));

        entity.ForceUnpublishByAdmin(adminId, "Spam content", now.AddMinutes(2));
        Assert.Equal(AnnouncementPublicationStatus.UNPUBLISHED, entity.Status);
        Assert.True(entity.IsAdminLocked);
        Assert.Equal(adminId, entity.AdminLockedBy);
        Assert.Equal("Spam content", entity.AdminLockReason);
        Assert.Throws<InvalidOperationException>(() => entity.Publish("{}", now.AddMinutes(3)));

        entity.UnlockByAdmin(now.AddMinutes(4));
        Assert.False(entity.IsAdminLocked);
        Assert.Null(entity.AdminLockReason);
        entity.Publish("{}", now.AddMinutes(5));
        Assert.Equal(AnnouncementPublicationStatus.PUBLISHED, entity.Status);
    }

    [Fact]
    public void SnapshotsEqualIgnoresPostgresJsonbReorderingAndDetectsContentOrTemplateEdits()
    {
        var content = new AnnouncementContent(
            Headline: "Hỷ tín",
            CoupleNames: "Minh & Lan",
            Message: "Chúng mình xin gửi lời báo hỷ chân thành đến mọi người.",
            GalleryImageUrls: ["/media/1.jpg", "/media/2.jpg"]);
        var reorderedJsonb =
            """{"content": {"message": "Chúng mình xin gửi lời báo hỷ chân thành đến mọi người.", "headline": "Hỷ tín", "fontPreset": "default", "photoFrame": "default", "allowWishes": true, "coupleNames": "Minh & Lan", "photoCaption": null, "ambientEffect": true, "coverImageUrl": null, "showFamilyInfo": false, "showWebsiteLink": false, "brideFamilyLabel": null, "ceremonyDateText": null, "galleryImageUrls": ["/media/1.jpg", "/media/2.jpg"], "groomFamilyLabel": null, "showCeremonyDate": true}, "templateKey": "classic-red"}""";

        Assert.True(AnnouncementRules.SnapshotsEqual(reorderedJsonb, "classic-red", content));
        Assert.False(AnnouncementRules.SnapshotsEqual(reorderedJsonb, "elegant-ivory", content));
        Assert.False(AnnouncementRules.SnapshotsEqual(reorderedJsonb, "classic-red", content with { Headline = "Hỷ tín mới" }));
        Assert.False(AnnouncementRules.SnapshotsEqual(reorderedJsonb, "classic-red", content with { GalleryImageUrls = ["/media/2.jpg", "/media/1.jpg"] }));
        Assert.False(AnnouncementRules.SnapshotsEqual(null, "classic-red", content));
    }

    [Fact]
    public void CustomTemplateKeyUpToSixtyCharactersMatchesDatabaseConfigurationAndValidation()
    {
        var key60 = new string('a', 55) + "-2026";
        Assert.Equal(60, key60.Length);
        var (normalizedKey, _) = AnnouncementRules.NormalizeAndValidate(
            key60,
            new AnnouncementContent("Trân trọng báo tin vui", "Minh & Lan", "Chúng mình xin gửi lời báo hỷ chân thành đến mọi người."),
            allowCustomTemplateKey: true);
        Assert.Equal(key60, normalizedKey);

        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<InviteMe.Infrastructure.Persistence.InviteMeDbContext>()
            .UseNpgsql("Host=localhost;Database=inviteme_unit_schema_check;Username=u;Password=p")
            .Options;
        using var db = new InviteMe.Infrastructure.Persistence.InviteMeDbContext(options);
        var maxLength = db.Model.FindEntityType(typeof(WeddingAnnouncement))!
            .FindProperty(nameof(WeddingAnnouncement.TemplateKey))!
            .GetMaxLength();
        Assert.Equal(60, maxLength);
    }

    [Fact]
    public void NormalizeAndValidateSupportsNewTemplatesFontFrameAndFamilyFields()
    {
        var (template, content) = AnnouncementRules.NormalizeAndValidate("botanical-sage", new AnnouncementContent(
            Headline: "Trân trọng báo tin vui",
            CoupleNames: "Minh Anh & Quốc Bảo",
            Message: "Chúng mình xin gửi lời báo hỷ chân thành đến những người thân thương ở xa.",
            FontPreset: "script",
            PhotoFrame: "polaroid",
            PhotoCaption: "Forever starts today",
            ShowFamilyInfo: true,
            GroomFamilyLabel: "Ông Nguyễn Văn A & Bà Trần Thị B",
            BrideFamilyLabel: "Ông Lê Văn C & Bà Phạm Thị D",
            AmbientEffect: true));

        Assert.Equal("botanical-sage", template);
        Assert.Equal("script", content.FontPreset);
        Assert.Equal("polaroid", content.PhotoFrame);
        Assert.Equal("Forever starts today", content.PhotoCaption);
        Assert.True(content.ShowFamilyInfo);

        var (midnight, _) = AnnouncementRules.NormalizeAndValidate("midnight-gold", content);
        Assert.Equal("midnight-gold", midnight);

        var badFont = Assert.Throws<ApplicationProblemException>(() => AnnouncementRules.NormalizeAndValidate(
            "botanical-sage", content with { FontPreset = "comic-sans" }));
        Assert.Equal("ANNOUNCEMENT_FONT_INVALID", badFont.Code);

        var badFrame = Assert.Throws<ApplicationProblemException>(() => AnnouncementRules.NormalizeAndValidate(
            "botanical-sage", content with { PhotoFrame = "hexagon" }));
        Assert.Equal("ANNOUNCEMENT_FRAME_INVALID", badFrame.Code);

        var badCaption = Assert.Throws<ApplicationProblemException>(() => AnnouncementRules.NormalizeAndValidate(
            "botanical-sage", content with { PhotoCaption = "<script>x</script>" }));
        Assert.Equal("ANNOUNCEMENT_CAPTION_INVALID", badCaption.Code);
    }
}

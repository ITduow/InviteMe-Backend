using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Weddings.Announcements;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Application.Ports.Invitations;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class AnnouncementTemplateTests
{
    private static AnnouncementTemplateConfig ValidConfig() => new(
        BgCanvas: "#6A111D",
        BgCanvasEnd: "#420912",
        SurfaceCanvas: "#FFF9F0",
        BorderCanvas: "#D4A359",
        AccentCanvas: "#A91D29",
        InkCanvas: "#3A191D",
        MutedInkCanvas: "#7E595C",
        EnvelopeBodyBg: "#7D1623",
        EnvelopeFlapBg: "#62101B",
        ParticleColor: "#EBC882",
        OrnamentStyle: "palace",
        DefaultFontPreset: "classic",
        DefaultPhotoFrame: "arch",
        IsDark: false);

    [Fact]
    public void ValidatePayloadNormalizesHexColorsAndKey()
    {
        var key = AnnouncementTemplateRules.NormalizeKey("  Rose-Velvet-2026  ");
        Assert.Equal("rose-velvet-2026", key);

        var (name, tagline, badge, order, config) = AnnouncementTemplateRules.ValidatePayload(
            "  Nhung Hồng  ", "  Ngọt ngào thanh lịch  ", "  Mới  ", 7,
            ValidConfig() with { BgCanvas = "#abcdef", OrnamentStyle = "BOTANICAL" });

        Assert.Equal("Nhung Hồng", name);
        Assert.Equal("Ngọt ngào thanh lịch", tagline);
        Assert.Equal("Mới", badge);
        Assert.Equal(7, order);
        Assert.Equal("#ABCDEF", config.BgCanvas);
        Assert.Equal("botanical", config.OrnamentStyle);
    }

    [Theory]
    [InlineData("A", "ANNOUNCEMENT_TEMPLATE_KEY_INVALID")]
    [InlineData("Bad Key!", "ANNOUNCEMENT_TEMPLATE_KEY_INVALID")]
    [InlineData("bad--key", "ANNOUNCEMENT_TEMPLATE_KEY_INVALID")]
    public void NormalizeKeyRejectsInvalidSlugs(string rawKey, string expectedCode)
    {
        var ex = Assert.Throws<ApplicationProblemException>(() => AnnouncementTemplateRules.NormalizeKey(rawKey));
        Assert.Equal(expectedCode, ex.Code);
    }

    [Fact]
    public void ValidatePayloadRejectsInvalidHexOrnamentFontFrameAndHtml()
    {
        var badHex = Assert.Throws<ApplicationProblemException>(() => AnnouncementTemplateRules.ValidatePayload(
            "Tên hợp lệ", "Mô tả hợp lệ", "Mới", 1, ValidConfig() with { AccentCanvas = "red" }));
        Assert.Equal("ANNOUNCEMENT_TEMPLATE_COLOR_INVALID", badHex.Code);

        var badOrnament = Assert.Throws<ApplicationProblemException>(() => AnnouncementTemplateRules.ValidatePayload(
            "Tên hợp lệ", "Mô tả hợp lệ", "Mới", 1, ValidConfig() with { OrnamentStyle = "fireworks" }));
        Assert.Equal("ANNOUNCEMENT_TEMPLATE_ORNAMENT_INVALID", badOrnament.Code);

        var badFont = Assert.Throws<ApplicationProblemException>(() => AnnouncementTemplateRules.ValidatePayload(
            "Tên hợp lệ", "Mô tả hợp lệ", "Mới", 1, ValidConfig() with { DefaultFontPreset = "default" }));
        Assert.Equal("ANNOUNCEMENT_TEMPLATE_FONT_INVALID", badFont.Code);

        var badFrame = Assert.Throws<ApplicationProblemException>(() => AnnouncementTemplateRules.ValidatePayload(
            "Tên hợp lệ", "Mô tả hợp lệ", "Mới", 1, ValidConfig() with { DefaultPhotoFrame = "circle" }));
        Assert.Equal("ANNOUNCEMENT_TEMPLATE_FRAME_INVALID", badFrame.Code);

        var badName = Assert.Throws<ApplicationProblemException>(() => AnnouncementTemplateRules.ValidatePayload(
            "<script>x</script>", "Mô tả hợp lệ", "Mới", 1, ValidConfig()));
        Assert.Equal("ANNOUNCEMENT_TEMPLATE_NAME_INVALID", badName.Code);
    }

    [Fact]
    public void TemplateDomainLifecycleTracksDraftPublishArchiveAndUnarchive()
    {
        var now = DateTimeOffset.UtcNow;
        var entity = AnnouncementTemplate.Create(Guid.NewGuid(), "rose-silk", "Lụa Hồng", "Nhẹ nhàng", "Mới", 10, "{}", now);
        Assert.Equal(AnnouncementTemplateStatus.DRAFT, entity.Status);
        Assert.Equal(1, entity.Version);

        entity.Publish(now.AddMinutes(1));
        Assert.Equal(AnnouncementTemplateStatus.PUBLISHED, entity.Status);
        Assert.Equal(2, entity.Version);

        entity.Archive(now.AddMinutes(2));
        Assert.Equal(AnnouncementTemplateStatus.ARCHIVED, entity.Status);
        Assert.Throws<InvalidOperationException>(() => entity.Publish(now.AddMinutes(3)));

        entity.Unarchive(now.AddMinutes(4));
        Assert.Equal(AnnouncementTemplateStatus.DRAFT, entity.Status);
        entity.Publish(now.AddMinutes(5));
        Assert.Equal(AnnouncementTemplateStatus.PUBLISHED, entity.Status);
    }

    [Fact]
    public async Task AdminForceUnpublishRequiresValidReasonAndUnpublishesAnnouncement()
    {
        var weddingId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var store = new FakeAnnouncementStore(weddingId);
        var handler = new WeddingAnnouncementHandler(
            store, new FakeAccess(), new FakeUser(adminId), new FakePlans(),
            new FakeWishes(), new FakeAi(), new FakeQr(), new InvitationMessagingLinks("http://localhost:3000", "http://localhost:5043"));

        var tooShort = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.AdminForceUnpublishAsync(weddingId, adminId, "abc", default));
        Assert.Equal("ADMIN_REASON_INVALID", tooShort.Code);

        var htmlReason = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            handler.AdminForceUnpublishAsync(weddingId, adminId, "<b>Spam content</b>", default));
        Assert.Equal("ADMIN_REASON_INVALID", htmlReason.Code);

        var result = await handler.AdminForceUnpublishAsync(weddingId, adminId, "Nội dung chứa quảng cáo không phù hợp", default);
        Assert.Equal("UNPUBLISHED", result.Status);
        Assert.Equal("Nội dung chứa quảng cáo không phù hợp", store.LastReason);
    }

    [Fact]
    public async Task PublishedAnnouncementWithPostgresJsonbReorderedSnapshotHasNoUnpublishedChanges()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var content = new AnnouncementContent(
            Headline: "Trân trọng báo tin vui",
            CoupleNames: "Minh Anh & Quốc Bảo",
            Message: "Chúng mình rất hạnh phúc được chia sẻ tin vui ngày thành hôn đến những người thân thương.",
            CeremonyDateText: "Chủ Nhật, 20 tháng 12 năm 2026",
            CoverImageUrl: "/media/weddings/cover.jpg",
            GalleryImageUrls: ["/media/weddings/1.jpg", "/media/weddings/2.jpg"],
            ShowCeremonyDate: true,
            AllowWishes: true,
            ShowWebsiteLink: false,
            FontPreset: "classic",
            PhotoFrame: "arch",
            PhotoCaption: "Save the date",
            ShowFamilyInfo: false,
            GroomFamilyLabel: null,
            BrideFamilyLabel: null,
            AmbientEffect: true);
        var draftJson = AnnouncementRules.Serialize(content);
        // Simulate PostgreSQL jsonb formatting: spaces after ':' and ',', and keys sorted by length then ASCII
        var postgresJsonbSnapshot =
            """{"content": {"message": "Chúng mình rất hạnh phúc được chia sẻ tin vui ngày thành hôn đến những người thân thương.", "headline": "Trân trọng báo tin vui", "fontPreset": "classic", "photoFrame": "arch", "allowWishes": true, "coupleNames": "Minh Anh & Quốc Bảo", "photoCaption": "Save the date", "ambientEffect": true, "coverImageUrl": "/media/weddings/cover.jpg", "showFamilyInfo": false, "showWebsiteLink": false, "brideFamilyLabel": null, "ceremonyDateText": "Chủ Nhật, 20 tháng 12 năm 2026", "galleryImageUrls": ["/media/weddings/1.jpg", "/media/weddings/2.jpg"], "groomFamilyLabel": null, "showCeremonyDate": true}, "templateKey": "classic-red"}""";

        var store = new FakeAnnouncementStore(weddingId, draftJson, postgresJsonbSnapshot);
        var handler = new WeddingAnnouncementHandler(
            store, new FakeOwnerAccess(weddingId, ownerId), new FakeUser(ownerId), new FakePlans(),
            new FakeWishes(), new FakeAi(), new FakeQr(), new InvitationMessagingLinks("http://localhost:3000", "http://localhost:5043"));

        var dto = await handler.GetAsync(weddingId, default);
        Assert.Equal("PUBLISHED", dto.Status);
        Assert.False(dto.HasUnpublishedChanges);
    }

    [Fact]
    public async Task OwnerCannotRepublishAnnouncementAfterAdminForceUnpublishUntilAdminUnlocks()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var store = new FakeAnnouncementStore(weddingId);
        var adminHandler = new WeddingAnnouncementHandler(
            store, new FakeAccess(), new FakeUser(adminId), new FakePlans(),
            new FakeWishes(), new FakeAi(), new FakeQr(), new InvitationMessagingLinks("http://localhost:3000", "http://localhost:5043"));
        var ownerHandler = new WeddingAnnouncementHandler(
            store, new FakeOwnerAccess(weddingId, ownerId), new FakeUser(ownerId), new FakePlans(),
            new FakeWishes(), new FakeAi(), new FakeQr(), new InvitationMessagingLinks("http://localhost:3000", "http://localhost:5043"));

        var locked = await adminHandler.AdminForceUnpublishAsync(weddingId, adminId, "Chứa nội dung quảng cáo vi phạm", default);
        Assert.Equal("UNPUBLISHED", locked.Status);
        Assert.True(locked.AdminLocked);
        Assert.Equal("Chứa nội dung quảng cáo vi phạm", locked.AdminLockReason);

        // Owner cannot immediately republish while admin lock is active
        var blocked = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            ownerHandler.PublishAsync(weddingId, locked.Version, default));
        Assert.Equal(ProblemKind.Forbidden, blocked.Kind);
        Assert.Equal("ANNOUNCEMENT_ADMIN_LOCKED", blocked.Code);

        // Owner can still edit draft to fix violating content while locked
        var edited = await ownerHandler.SaveAsync(weddingId, new SaveAnnouncementInput(
            "classic-red",
            new AnnouncementContent("Trân trọng báo tin vui", "Minh & Lan", "Chúng mình xin gửi lời báo hỷ chân thành đến người thân."),
            locked.Version), default);
        Assert.True(edited.AdminLocked);

        // Admin unlocks -> owner can now republish
        var unlocked = await adminHandler.AdminUnlockAsync(weddingId, adminId, default);
        Assert.False(unlocked.AdminLocked);
        Assert.Null(unlocked.AdminLockReason);

        var republished = await ownerHandler.PublishAsync(weddingId, unlocked.Version, default);
        Assert.Equal("PUBLISHED", republished.Status);
        Assert.False(republished.AdminLocked);
    }

    [Fact]
    public async Task ArchivedCustomTemplateIsReturnedWithHostAndPublicAnnouncement()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var archivedTemplate = new AnnouncementTemplateDto(
            "rose-custom", "Nhung Hồng Tự Tạo", "Ngọt ngào", "Đã lưu trữ", 10,
            ValidConfig() with { BgCanvas = "#881133" });
        var content = new AnnouncementContent("Trân trọng báo tin vui", "Minh & Lan", "Chúng mình xin gửi lời báo hỷ chân thành đến người thân.");
        var snapshotJson = System.Text.Json.JsonSerializer.Serialize(new { templateKey = "rose-custom", content }, AnnouncementRules.Json);
        var store = new FakeAnnouncementStore(weddingId, AnnouncementRules.Serialize(content), snapshotJson, templateKey: "rose-custom");
        var templateStore = new FakeArchivedTemplateStore(archivedTemplate);

        var handler = new WeddingAnnouncementHandler(
            store, new FakeOwnerAccess(weddingId, ownerId), new FakeUser(ownerId), new FakePlans(),
            new FakeWishes(), new FakeAi(), new FakeQr(), new InvitationMessagingLinks("http://localhost:3000", "http://localhost:5043"),
            templateStore);

        Assert.Empty(await templateStore.ListPublicAsync(default));

        var hostDto = await handler.GetAsync(weddingId, default);
        Assert.Equal("rose-custom", hostDto.TemplateKey);
        Assert.NotNull(hostDto.Template);
        Assert.Equal("#881133", hostDto.Template!.Config.BgCanvas);

        var publicDto = await handler.GetPublicAsync("demo-slug", default);
        Assert.Equal("rose-custom", publicDto.TemplateKey);
        Assert.NotNull(publicDto.Template);
        Assert.Equal("#881133", publicDto.Template!.Config.BgCanvas);
    }

    private sealed class FakeAnnouncementStore(Guid weddingId, string? draftJson = null, string? publishedSnapshotJson = "{}", string templateKey = "classic-red") : IWeddingAnnouncementStore
    {
        public string? LastReason { get; private set; }
        private StoredAnnouncement row = new(weddingId, "demo-slug", "Demo", "A & B", null, null, false,
            AnnouncementPublicationStatus.PUBLISHED, templateKey, draftJson, publishedSnapshotJson, 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        public Task<StoredAnnouncement?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult<StoredAnnouncement?>(row);
        public Task<StoredAnnouncement?> GetBySlugAsync(string slug, CancellationToken ct) => Task.FromResult<StoredAnnouncement?>(row);
        public Task<StoredAnnouncement> SaveDraftAsync(Guid id, Guid actorId, int expectedVersion, string key, string nextDraftJson, CancellationToken ct)
        {
            row = row with { TemplateKey = key, DraftJson = nextDraftJson, Version = row.Version + 1 };
            return Task.FromResult(row);
        }
        public Task<StoredAnnouncement> PublishAsync(Guid id, Guid actorId, int expectedVersion, string key, string nextDraftJson, string snapshotJson, CancellationToken ct)
        {
            row = row with { Status = AnnouncementPublicationStatus.PUBLISHED, TemplateKey = key, DraftJson = nextDraftJson, PublishedSnapshotJson = snapshotJson, Version = row.Version + 1 };
            return Task.FromResult(row);
        }
        public Task<StoredAnnouncement> UnpublishAsync(Guid id, Guid actorId, int expectedVersion, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoredAnnouncement> ForceUnpublishByAdminAsync(Guid id, Guid adminId, string reason, CancellationToken ct)
        {
            LastReason = reason;
            row = row with { Status = AnnouncementPublicationStatus.UNPUBLISHED, Version = row.Version + 1, AdminLocked = true, AdminLockReason = reason, AdminLockedAt = DateTimeOffset.UtcNow };
            return Task.FromResult(row);
        }
        public Task<StoredAnnouncement> UnlockByAdminAsync(Guid id, Guid adminId, CancellationToken ct)
        {
            row = row with { Version = row.Version + 1, AdminLocked = false, AdminLockReason = null, AdminLockedAt = null };
            return Task.FromResult(row);
        }
    }

    private sealed class FakeArchivedTemplateStore(AnnouncementTemplateDto archived) : IAnnouncementTemplateStore
    {
        public Task<IReadOnlyList<AdminAnnouncementTemplateDto>> ListAdminAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AdminAnnouncementTemplateDto>>([]);
        public Task<AdminAnnouncementTemplateDto?> GetAdminAsync(Guid id, CancellationToken ct) => Task.FromResult<AdminAnnouncementTemplateDto?>(null);
        public Task<IReadOnlyList<AnnouncementTemplateDto>> ListPublicAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AnnouncementTemplateDto>>([]);
        public Task<AnnouncementTemplateDto?> GetByKeyAsync(string key, CancellationToken ct) =>
            Task.FromResult<AnnouncementTemplateDto?>(string.Equals(key, archived.Key, StringComparison.Ordinal) ? archived : null);
        public Task<bool> IsSelectableForWeddingAsync(string key, string? currentWeddingTemplateKey, CancellationToken ct) =>
            Task.FromResult(string.Equals(key, currentWeddingTemplateKey, StringComparison.Ordinal));
        public Task<AdminAnnouncementTemplateDto> CreateAsync(CreateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> UpdateAsync(Guid id, UpdateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> PublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> ArchiveAsync(Guid id, int expectedVersion, bool archive, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class FakeOwnerAccess(Guid weddingId, Guid ownerId) : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid w, Guid u, CancellationToken ct) =>
            Task.FromResult<WeddingAccess?>(w == weddingId && u == ownerId ? new WeddingAccess(ownerId, true, new HashSet<WeddingPermission>()) : null);
    }

    private sealed class FakeAccess : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid weddingId, Guid userId, CancellationToken ct) => Task.FromResult<WeddingAccess?>(null);
    }
    private sealed class FakeUser(Guid id) : ICurrentUser
    {
        public Guid? UserId => id;
        public string? Email => "admin@inviteme.test";
        public bool IsAuthenticated => true;
    }
    private sealed class FakePlans : IWeddingEntitlements
    {
        public Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PlanDto>>([]);
        public Task<WeddingPlanDto> GetAsync(Guid weddingId, CancellationToken ct) => throw new NotImplementedException();
        public Task RequireQuotaAsync(Guid weddingId, PlanQuota quota, int adding, CancellationToken ct) => Task.CompletedTask;
        public Task RequireFeatureAsync(Guid weddingId, PlanFeature feature, CancellationToken ct) => Task.CompletedTask;
        public Task<PlanLimits> LimitsAsync(Guid weddingId, CancellationToken ct) => Task.FromResult(PlanLimits.Unlimited);
        public Task<bool> BrandingBadgeForSlugAsync(string slug, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> BrandingBadgeForGuestAsync(string invitationToken, CancellationToken ct) => Task.FromResult(false);
        public Task<bool?> PublicLinkOpenAsync(string slug, CancellationToken ct) => Task.FromResult<bool?>(true);
    }
    private sealed class FakeWishes : IStoryWishStore
    {
        public Task<IReadOnlyList<StoryWishDto>> ListAsync(string slug, string? visitorKeyHash, CancellationToken ct) => Task.FromResult<IReadOnlyList<StoryWishDto>>([]);
        public Task<StoryWishDto> AddAsync(string slug, string name, string message, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoryWishCommentPageDto?> ListCommentsAsync(string slug, Guid wishId, int skip, int take, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoryWishCommentDto?> AddCommentAsync(string slug, Guid wishId, string name, string message, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> DeleteWishAsync(Guid weddingId, Guid wishId, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> DeleteCommentAsync(Guid weddingId, Guid wishId, Guid commentId, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoryWishLikeDto?> SetLikedAsync(string slug, Guid wishId, string visitorKeyHash, bool liked, CancellationToken ct) => throw new NotImplementedException();
    }
    private sealed class FakeAi : IAiTextGenerator
    {
        public Task<AiTextResult> GenerateAsync(AiTextRequest input, CancellationToken ct) => throw new NotImplementedException();
    }
    private sealed class FakeQr : IQrCodeRenderer
    {
        public byte[] RenderPng(string content) => [];
        public string RenderSvg(string content) => "<svg></svg>";
    }
}

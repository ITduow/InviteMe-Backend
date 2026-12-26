using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Weddings.Announcements;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace InviteMe.IntegrationTests;

public sealed class WeddingAnnouncementApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task AnnouncementLifecycleEnforcesPermissionsDraftSnapshotIsolationAiFallbackAndPublicWishes()
    {
        var weddingId = Guid.NewGuid();
        var otherWeddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var cohostId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();
        const string slug = "minh-linh-bao-hy";

        var store = new MemoryAnnouncementStore(weddingId, slug);
        var wishes = new MemoryWishStore();
        var ai = new StubAnnouncementAi();

        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWeddingAccessReader>();
            services.RemoveAll<IWeddingAnnouncementStore>();
            services.RemoveAll<IAnnouncementTemplateStore>();
            services.RemoveAll<IWeddingEntitlements>();
            services.RemoveAll<IStoryWishStore>();
            services.RemoveAll<IAiTextGenerator>();
            services.AddSingleton<IWeddingAccessReader>(new Reader(weddingId, ownerId, cohostId));
            services.AddSingleton<IWeddingAnnouncementStore>(store);
            services.AddSingleton<IAnnouncementTemplateStore>(new StubTemplateStore());
            services.AddSingleton<IWeddingEntitlements>(new StubEntitlements());
            services.AddSingleton<IStoryWishStore>(wishes);
            services.AddSingleton<IAiTextGenerator>(ai);
        }));

        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var hostRoot = $"/api/weddings/{weddingId}/announcement";
        var publicRoot = $"/api/public/weddings/{slug}/announcement";

        // Anonymous cannot read host endpoint or unpublished public announcement.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(hostRoot)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(publicRoot)).StatusCode);

        // Stranger and cross-wedding access are forbidden.
        client.DefaultRequestHeaders.Authorization = Token(strangerId);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(hostRoot)).StatusCode);

        client.DefaultRequestHeaders.Authorization = Token(ownerId);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/weddings/{otherWeddingId}/announcement")).StatusCode);

        // Owner loads initial seeded draft (with QR SVG and public URL).
        var initial = (await client.GetFromJsonAsync<AnnouncementDto>(hostRoot))!;
        Assert.Equal("DRAFT", initial.Status);
        Assert.Equal(0, initial.Version);
        Assert.EndsWith($"/wedding/{slug}/announcement", initial.PublicUrl);
        Assert.Contains("<svg", initial.QrSvg);

        // Co-host with WEDDING_VIEW can read/share but cannot save or publish.
        client.DefaultRequestHeaders.Authorization = Token(cohostId);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(hostRoot)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(hostRoot,
            new SaveAnnouncementInput("elegant-ivory", initial.Content, 0))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(hostRoot + "/publish",
            new AnnouncementVersionInput(0))).StatusCode);

        // Owner generates AI copy: unsafe money mention triggers safe deterministic fallback.
        client.DefaultRequestHeaders.Authorization = Token(ownerId);
        ai.ResponseJson = """{"message":"Gửi tiền mừng qua VietQR cho chúng mình nha mọi người ơi!"}""";
        var fallbackCopy = await (await client.PostAsJsonAsync(hostRoot + "/ai-copy",
            new GenerateAnnouncementCopyInput("FORMAL"))).Content.ReadFromJsonAsync<GeneratedAnnouncementCopyDto>();
        Assert.True(fallbackCopy!.UsedFallback);
        Assert.DoesNotContain("VietQR", fallbackCopy.Message, StringComparison.OrdinalIgnoreCase);

        ai.ResponseJson = """{"message":"Trong niềm vui trọn vẹn khi chính thức về chung một nhà, Minh và Linh trân trọng báo tin vui đến những người thân thương ở xa."}""";
        var aiCopy = await (await client.PostAsJsonAsync(hostRoot + "/ai-copy",
            new GenerateAnnouncementCopyInput("WARM"))).Content.ReadFromJsonAsync<GeneratedAnnouncementCopyDto>();
        Assert.False(aiCopy!.UsedFallback);
        Assert.Contains("Minh và Linh", aiCopy.Message);

        // Owner saves draft and publishes.
        var saved = await (await client.PutAsJsonAsync(hostRoot, new SaveAnnouncementInput(
            "elegant-ivory",
            initial.Content with { Headline = "Hỷ tín Minh & Linh", Message = aiCopy.Message, AllowWishes = true },
            0))).Content.ReadFromJsonAsync<AnnouncementDto>();
        Assert.Equal(1, saved!.Version);
        Assert.Equal("DRAFT", saved.Status);

        // Stale version fails with 409.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(hostRoot, new SaveAnnouncementInput(
            "classic-red", saved.Content, 0))).StatusCode);

        var published = await (await client.PostAsJsonAsync(hostRoot + "/publish",
            new AnnouncementVersionInput(saved.Version))).Content.ReadFromJsonAsync<AnnouncementDto>();
        Assert.Equal("PUBLISHED", published!.Status);
        Assert.False(published.HasUnpublishedChanges);

        // Public announcement is visible without login, and draft edits stay private until republished.
        client.DefaultRequestHeaders.Authorization = null;
        var pub = (await client.GetFromJsonAsync<PublicAnnouncementDto>(publicRoot))!;
        Assert.Equal("Hỷ tín Minh & Linh", pub.Content.Headline);
        Assert.Equal("elegant-ivory", pub.TemplateKey);

        client.DefaultRequestHeaders.Authorization = Token(ownerId);
        var revisedDraft = await (await client.PutAsJsonAsync(hostRoot, new SaveAnnouncementInput(
            "photo-story",
            published.Content with { Headline = "Bản nháp chưa công bố" },
            published.Version))).Content.ReadFromJsonAsync<AnnouncementDto>();
        Assert.True(revisedDraft!.HasUnpublishedChanges);

        client.DefaultRequestHeaders.Authorization = null;
        var stillOldPub = (await client.GetFromJsonAsync<PublicAnnouncementDto>(publicRoot))!;
        Assert.Equal("Hỷ tín Minh & Linh", stillOldPub.Content.Headline);

        // Public visitors can post & read wishes on published announcement even though website is NOT published.
        var wishRes = await client.PostAsJsonAsync(publicRoot + "/wishes", new SubmitStoryWish("Bạn học cũ", "Chúc hai bạn trăm năm hạnh phúc!"));
        Assert.Equal(HttpStatusCode.OK, wishRes.StatusCode);
        var wishList = (await client.GetFromJsonAsync<List<StoryWishDto>>(publicRoot + "/wishes"))!;
        Assert.Single(wishList);
        Assert.Equal("Bạn học cũ", wishList[0].Name);

        // Unpublishing hides the announcement and wishes immediately (404).
        client.DefaultRequestHeaders.Authorization = Token(ownerId);
        var unpublished = await (await client.PostAsJsonAsync(hostRoot + "/unpublish",
            new AnnouncementVersionInput(revisedDraft.Version))).Content.ReadFromJsonAsync<AnnouncementDto>();
        Assert.Equal("UNPUBLISHED", unpublished!.Status);

        client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(publicRoot)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(publicRoot + "/wishes")).StatusCode);
    }

    private static AuthenticationHeaderValue Token(Guid id)
    {
        var token = new JwtSecurityToken("InviteMe.Tests", "InviteMe.Tests.Web",
            [new Claim("sub", id.ToString()), new Claim("role", "USER"), new Claim("session_stamp", ApiFactory.DefaultSessionStamp)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(ApiFactory.SigningKey), SecurityAlgorithms.HmacSha256));
        return new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private sealed class Reader(Guid weddingId, Guid ownerId, Guid cohostId) : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid wedding, Guid user, CancellationToken ct) =>
            Task.FromResult<WeddingAccess?>(wedding == weddingId && (user == ownerId || user == cohostId)
                ? new(ownerId, user == cohostId, new HashSet<WeddingPermission> { WeddingPermission.WEDDING_VIEW })
                : null);
    }

    private sealed class StubEntitlements : IWeddingEntitlements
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

    private sealed class StubAnnouncementAi : IAiTextGenerator
    {
        public string ResponseJson { get; set; } = """{"message":"Trân trọng báo tin vui lễ thành hôn của chúng mình."}""";
        public Task<AiTextResult> GenerateAsync(AiTextRequest request, CancellationToken ct) =>
            Task.FromResult(new AiTextResult(ResponseJson, "gpt-5.4-nano", 12, 24));
    }

    private sealed class MemoryWishStore : IStoryWishStore
    {
        private readonly List<StoryWishDto> items = [];
        public Task<IReadOnlyList<StoryWishDto>> ListAsync(string slug, string? visitorKeyHash, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<StoryWishDto>>(items.ToArray());
        public Task<StoryWishDto> AddAsync(string slug, string name, string message, CancellationToken ct)
        {
            var item = new StoryWishDto(Guid.NewGuid(), name, message, DateTime.UtcNow);
            items.Insert(0, item);
            return Task.FromResult(item);
        }
        public Task<StoryWishCommentPageDto?> ListCommentsAsync(string slug, Guid wishId, int skip, int take, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoryWishCommentDto?> AddCommentAsync(string slug, Guid wishId, string name, string message, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> DeleteWishAsync(Guid weddingId, Guid wishId, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> DeleteCommentAsync(Guid weddingId, Guid wishId, Guid commentId, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<StoryWishLikeDto?> SetLikedAsync(string slug, Guid wishId, string visitorKeyHash, bool liked, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class StubTemplateStore : IAnnouncementTemplateStore
    {
        public Task<IReadOnlyList<AdminAnnouncementTemplateDto>> ListAdminAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AdminAnnouncementTemplateDto>>([]);
        public Task<AdminAnnouncementTemplateDto?> GetAdminAsync(Guid id, CancellationToken ct) => Task.FromResult<AdminAnnouncementTemplateDto?>(null);
        public Task<IReadOnlyList<AnnouncementTemplateDto>> ListPublicAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AnnouncementTemplateDto>>([]);
        public Task<bool> IsSelectableForWeddingAsync(string key, string? currentWeddingTemplateKey, CancellationToken ct) =>
            Task.FromResult(AnnouncementRules.AllowedTemplates.Contains(key));
        public Task<AdminAnnouncementTemplateDto> CreateAsync(CreateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> UpdateAsync(Guid id, UpdateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> PublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> ArchiveAsync(Guid id, int expectedVersion, bool archive, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class MemoryAnnouncementStore(Guid weddingId, string slug) : IWeddingAnnouncementStore
    {
        private StoredAnnouncement row = new(weddingId, slug, "Lễ cưới Minh & Linh", "Minh & Linh",
            null, "Chủ Nhật, 20 tháng 12 năm 2026", false, AnnouncementPublicationStatus.DRAFT,
            "classic-red", null, null, 0, null, null);

        public Task<StoredAnnouncement?> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<StoredAnnouncement?>(id == weddingId ? row : null);

        public Task<StoredAnnouncement?> GetBySlugAsync(string requestedSlug, CancellationToken ct) =>
            Task.FromResult<StoredAnnouncement?>(string.Equals(requestedSlug, slug, StringComparison.OrdinalIgnoreCase) ? row : null);

        public Task<StoredAnnouncement> SaveDraftAsync(Guid id, Guid actorId, int expectedVersion, string templateKey, string draftJson, CancellationToken ct)
        {
            if (row.Version != expectedVersion) throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Stale.");
            row = row with { TemplateKey = templateKey, DraftJson = draftJson, Version = row.Version + 1, UpdatedAt = DateTimeOffset.UtcNow };
            return Task.FromResult(row);
        }

        public Task<StoredAnnouncement> PublishAsync(Guid id, Guid actorId, int expectedVersion, string templateKey, string draftJson, string snapshotJson, CancellationToken ct)
        {
            if (row.Version != expectedVersion) throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Stale.");
            var now = DateTimeOffset.UtcNow;
            row = row with { TemplateKey = templateKey, DraftJson = draftJson, PublishedSnapshotJson = snapshotJson, Status = AnnouncementPublicationStatus.PUBLISHED, Version = row.Version + 1, PublishedAt = now, UpdatedAt = now };
            return Task.FromResult(row);
        }

        public Task<StoredAnnouncement> UnpublishAsync(Guid id, Guid actorId, int expectedVersion, CancellationToken ct)
        {
            if (row.Version != expectedVersion) throw new ApplicationProblemException(ProblemKind.Conflict, "CONCURRENCY_CONFLICT", "Stale.");
            row = row with { Status = AnnouncementPublicationStatus.UNPUBLISHED, Version = row.Version + 1, UpdatedAt = DateTimeOffset.UtcNow };
            return Task.FromResult(row);
        }
    }
}

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using InviteMe.Application.Features.Weddings.Announcements;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace InviteMe.IntegrationTests;

public sealed class AdminAnnouncementApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task PublicTemplateCatalogIsOpenWhileAdminAnnouncementEndpointsRejectAnonymousAndNormalUsers()
    {
        var store = new StubTemplateStore();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAnnouncementTemplateStore>();
            services.AddSingleton<IAnnouncementTemplateStore>(store);
        }));
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });

        // Public catalog works anonymously.
        var publicRes = await client.GetAsync("/api/announcement-templates");
        Assert.Equal(HttpStatusCode.OK, publicRes.StatusCode);
        var items = (await publicRes.Content.ReadFromJsonAsync<List<AnnouncementTemplateDto>>())!;
        Assert.Single(items);
        Assert.Equal("classic-red", items[0].Key);

        // Anonymous is rejected on Admin endpoints (401).
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/announcement-templates")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(
            $"/api/admin/weddings/{Guid.NewGuid()}/announcement/unpublish",
            new AdminForceUnpublishAnnouncementInput("Vi phạm chính sách nội dung"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(
            $"/api/admin/weddings/{Guid.NewGuid()}/announcement/unlock", null)).StatusCode);

        // Normal USER role is forbidden on Admin endpoints (403).
        client.DefaultRequestHeaders.Authorization = UserToken(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/announcement-templates")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(
            $"/api/admin/weddings/{Guid.NewGuid()}/announcement/unpublish",
            new AdminForceUnpublishAnnouncementInput("Vi phạm chính sách nội dung"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(
            $"/api/admin/weddings/{Guid.NewGuid()}/announcement/unlock", null)).StatusCode);

        // Admin announcement moderation endpoints must require Admin.Weddings.Manage (not read-only Admin.Weddings.View).
        var endpointSource = app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>();
        foreach (var endpointName in new[] { "AdminForceUnpublishWeddingAnnouncement", "AdminUnlockWeddingAnnouncement" })
        {
            var endpoint = endpointSource.Endpoints.Single(e =>
                e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.EndpointNameMetadata>()?.EndpointName == endpointName);
            var policies = endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()
                .Select(x => x.Policy).Where(x => x is not null).ToArray();
            Assert.Contains("Admin.Weddings.Manage", policies);
            Assert.DoesNotContain("Admin.Weddings.View", policies);
        }
    }

    private static AuthenticationHeaderValue UserToken(Guid id)
    {
        var token = new JwtSecurityToken("InviteMe.Tests", "InviteMe.Tests.Web",
            [new Claim("sub", id.ToString()), new Claim("role", "USER"), new Claim("session_stamp", ApiFactory.DefaultSessionStamp)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(ApiFactory.SigningKey), SecurityAlgorithms.HmacSha256));
        return new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private sealed class StubTemplateStore : IAnnouncementTemplateStore
    {
        public Task<IReadOnlyList<AdminAnnouncementTemplateDto>> ListAdminAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AdminAnnouncementTemplateDto>>([]);
        public Task<AdminAnnouncementTemplateDto?> GetAdminAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<AdminAnnouncementTemplateDto?>(null);
        public Task<IReadOnlyList<AnnouncementTemplateDto>> ListPublicAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AnnouncementTemplateDto>>([
                new("classic-red", "Truyền thống Son Vàng", "Đỏ son cổ điển", "Phổ biến", 1,
                    new("#6A111D", "#420912", "#FFF9F0", "#D4A359", "#A91D29", "#3A191D", "#7E595C",
                        "#7D1623", "#62101B", "#EBC882", "palace", "classic", "arch", false))
            ]);
        public Task<bool> IsSelectableForWeddingAsync(string key, string? currentWeddingTemplateKey, CancellationToken ct) =>
            Task.FromResult(key == "classic-red");
        public Task<AdminAnnouncementTemplateDto> CreateAsync(CreateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> UpdateAsync(Guid id, UpdateAnnouncementTemplateInput input, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> PublishAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<AdminAnnouncementTemplateDto> ArchiveAsync(Guid id, int expectedVersion, bool archive, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task DeleteAsync(Guid id, int expectedVersion, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
    }
}

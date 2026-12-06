using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Infrastructure.Identity;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InviteMe.IntegrationTests;

public sealed class AccountAvatarApiTests
{
    private const string Password = "Test-only-Pass123!";
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13];
    private static readonly byte[] WebP = [0x52, 0x49, 0x46, 0x46, 0x10, 0, 0, 0, 0x57, 0x45, 0x42, 0x50];

    [Fact]
    public async Task AnonymousAvatarEndpointsReturn401()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateHttpsClient();

        using var form = ImageForm(Jpeg, "avatar.jpg");
        var postRes = await client.PostAsync("/api/auth/me/avatar", form);
        Assert.Equal(HttpStatusCode.Unauthorized, postRes.StatusCode);
        var postProblem = await postRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("AUTHENTICATION_REQUIRED", postProblem.GetProperty("code").GetString());

        var deleteRes = await client.DeleteAsync("/api/auth/me/avatar");
        Assert.Equal(HttpStatusCode.Unauthorized, deleteRes.StatusCode);
    }

    [Fact]
    public async Task UploadServeReplaceAndRemoveAvatarWorksWithLocalStorage()
    {
        await using var factory = new ApiFactory();
        var userId = Guid.NewGuid();
        using var client = CreateAuthenticatedClient(factory, userId);

        // 1. Upload JPEG
        var jpegRes = await client.PostAsync("/api/auth/me/avatar", ImageForm(Jpeg, "avatar.jpg"));
        Assert.Equal(HttpStatusCode.OK, jpegRes.StatusCode);
        var first = (await jpegRes.Content.ReadFromJsonAsync<AccountDto>())!;
        Assert.NotNull(first.AvatarUrl);
        Assert.StartsWith($"/media/user-avatars/{userId:N}/", first.AvatarUrl);

        // Serve anonymously with expected headers
        using var anon = factory.CreateHttpsClient();
        var served = await anon.GetAsync(first.AvatarUrl);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/jpeg", served.Content.Headers.ContentType!.MediaType);
        Assert.Contains("nosniff", served.Headers.GetValues("X-Content-Type-Options"));
        Assert.Equal(Jpeg, await served.Content.ReadAsByteArrayAsync());

        // 2. Replace with PNG -> deletes old file
        var pngRes = await client.PostAsync("/api/auth/me/avatar", ImageForm(Png, "avatar.png"));
        Assert.Equal(HttpStatusCode.OK, pngRes.StatusCode);
        var second = (await pngRes.Content.ReadFromJsonAsync<AccountDto>())!;
        Assert.NotEqual(first.AvatarUrl, second.AvatarUrl);
        Assert.EndsWith(".png", second.AvatarUrl);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(first.AvatarUrl)).StatusCode);

        var servedPng = await anon.GetAsync(second.AvatarUrl);
        Assert.Equal(HttpStatusCode.OK, servedPng.StatusCode);
        Assert.Equal("image/png", servedPng.Content.Headers.ContentType!.MediaType);

        // 3. Updating display name & phone without avatarUrl preserves uploaded avatar
        var putRes = await client.PutAsJsonAsync("/api/auth/me", new UpdateProfile("Nguyen Huu Anh", "0901234567"));
        Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
        var updatedProfile = (await putRes.Content.ReadFromJsonAsync<AccountDto>())!;
        Assert.Equal(second.AvatarUrl, updatedProfile.AvatarUrl);

        // 4. Delete avatar -> clears AvatarUrl and deletes file
        var deleteRes = await client.DeleteAsync("/api/auth/me/avatar");
        Assert.Equal(HttpStatusCode.OK, deleteRes.StatusCode);
        var removed = (await deleteRes.Content.ReadFromJsonAsync<AccountDto>())!;
        Assert.Null(removed.AvatarUrl);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(second.AvatarUrl)).StatusCode);
    }

    [Fact]
    public async Task UploadRejectsMissingEmptyUnsupportedAndOversizedImages()
    {
        await using var factory = new ApiFactory();
        using var client = CreateAuthenticatedClient(factory, Guid.NewGuid());

        // Missing image field in multipart form
        using var formWithoutImage = new MultipartFormDataContent();
        formWithoutImage.Add(new StringContent("1"), "unused");
        await ExpectProblem(HttpStatusCode.BadRequest, "AVATAR_IMAGE_REQUIRED",
            await client.PostAsync("/api/auth/me/avatar", formWithoutImage));

        // Empty file
        await ExpectProblem(HttpStatusCode.BadRequest, "AVATAR_IMAGE_EMPTY",
            await client.PostAsync("/api/auth/me/avatar", ImageForm([], "empty.jpg")));

        // Unsupported file (SVG / text)
        await ExpectProblem(HttpStatusCode.BadRequest, "AVATAR_IMAGE_UNSUPPORTED",
            await client.PostAsync("/api/auth/me/avatar", ImageForm("<svg/>"u8.ToArray(), "avatar.svg")));

        // Oversized (> 5 MB, <= 6 MB request envelope)
        await ExpectProblem(HttpStatusCode.RequestEntityTooLarge, "AVATAR_IMAGE_TOO_LARGE",
            await client.PostAsync("/api/auth/me/avatar", ImageForm(new byte[5 * 1024 * 1024 + 1], "large.png")));
    }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task UploadReplaceAndDeleteAvatarPersistsInPostgreSqlAndSurvivesProfileUpdate() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        var mediaRoot = Path.Combine(Path.GetTempPath(), "InviteMe-Avatar-PgTest", Guid.NewGuid().ToString("N"));
        try
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, mediaRoot);
            using var anon = factory.CreateHttpsClient();

            const string email = "avatar-pg@example.test";
            var reg = await anon.PostAsJsonAsync("/api/auth/register", new RegisterAccount(email, Password, "Avatar User"));
            Assert.Equal(HttpStatusCode.Created, reg.StatusCode);
            var login = await anon.PostAsJsonAsync("/api/auth/login", new LoginAccount(email, Password));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var tokens = (await login.Content.ReadFromJsonAsync<TokenDto>())!;

            using var authed = factory.CreateHttpsClient();
            authed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);

            // Upload WebP avatar
            var uploadRes = await authed.PostAsync("/api/auth/me/avatar", ImageForm(WebP, "avatar.webp"));
            Assert.Equal(HttpStatusCode.OK, uploadRes.StatusCode);
            var uploaded = (await uploadRes.Content.ReadFromJsonAsync<AccountDto>())!;
            Assert.NotNull(uploaded.AvatarUrl);
            Assert.EndsWith(".webp", uploaded.AvatarUrl);

            var userAfterUpload = await db.Set<ApplicationUser>().AsNoTracking().SingleAsync(u => u.Email == email);
            Assert.Equal(uploaded.AvatarUrl, userAfterUpload.AvatarUrl);

            // PUT /api/auth/me omitting avatarUrl must keep the uploaded avatar
            var putRes = await authed.PutAsJsonAsync("/api/auth/me", new UpdateProfile("Avatar User Updated", "0909998888"));
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            Assert.Equal(uploaded.AvatarUrl, (await putRes.Content.ReadFromJsonAsync<AccountDto>())!.AvatarUrl);

            // Serve image anonymously
            var getImg = await anon.GetAsync(uploaded.AvatarUrl);
            Assert.Equal(HttpStatusCode.OK, getImg.StatusCode);
            Assert.Equal("image/webp", getImg.Content.Headers.ContentType!.MediaType);

            // Delete avatar
            var delRes = await authed.DeleteAsync("/api/auth/me/avatar");
            Assert.Equal(HttpStatusCode.OK, delRes.StatusCode);
            Assert.Null((await delRes.Content.ReadFromJsonAsync<AccountDto>())!.AvatarUrl);
            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(uploaded.AvatarUrl)).StatusCode);

            var userAfterDelete = await db.Set<ApplicationUser>().AsNoTracking().SingleAsync(u => u.Email == email);
            Assert.Null(userAfterDelete.AvatarUrl);
        }
        finally
        {
            if (Directory.Exists(mediaRoot)) Directory.Delete(mediaRoot, recursive: true);
        }
    });

    private static MultipartFormDataContent ImageForm(byte[] bytes, string fileName)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "image", fileName);
        return form;
    }

    private static async Task ExpectProblem(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        Assert.Equal(status, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
    }

    private static HttpClient CreateAuthenticatedClient(ApiFactory factory, Guid userId)
    {
        var client = factory.CreateHttpsClient();
        using var scope = factory.Services.CreateScope();
        var issuer = scope.ServiceProvider.GetRequiredService<IAccessTokenIssuer>();
        var token = issuer.Issue(new AccountIdentity(userId, "Test User", "test@example.com", "USER", ApiFactory.DefaultSessionStamp, true));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessTokenValue);
        return client;
    }
}

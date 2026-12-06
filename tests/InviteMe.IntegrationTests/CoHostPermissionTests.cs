using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class CoHostPermissionTests
{
    private const string Password = "Test-only-Pass123!";

    // Permissions an owner can delegate to a co-host (CoHostPermissionCodes): WEDDING_VIEW comes with the membership,
    // wedding editing, invitations, gift money and analytics stay with the owner.
    internal static readonly string[] Delegable =
        ["GUEST_VIEW", "GUEST_EDIT", "RSVP_VIEW", "SEATING_VIEW", "SEATING_EDIT", "CHECKIN_MANAGE", "GIFT_RECORD", "WALK_IN_MANAGE"];

    internal static Task WithApi(Func<InviteMeDbContext, DatabaseApiFactory, Task> action) =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
            await action(db, factory);
        });

    internal static async Task<InviteMe.Domain.Weddings.Wedding> CreateWedding(InviteMeDbContext db, HttpClient client, string slug)
    {
        var owner = (await client.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var wedding = InviteMe.Domain.Weddings.Wedding.Create(owner.Id, "Co-Host Test Wedding", slug, 100);
        db.Weddings.Add(wedding);
        await db.SaveChangesAsync();
        return wedding;
    }

    internal static async Task<CoHostDto> AddCoHostAsync(HttpClient owner, HttpClient cohost, Guid weddingId, params string[] permissions)
    {
        var cohostAccount = (await cohost.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var grants = (permissions.Length == 0 ? ["GUEST_VIEW"] : permissions)
            .Select(p => new CoHostPermissionScopeInput(p, [], true))
            .ToArray();
        var invite = await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/co-host-invitations",
            new CreateCoHostInvitationInput(cohostAccount.Email, grants));
        Assert.Equal(HttpStatusCode.Accepted, invite.StatusCode);
        var token = DatabaseApiFactory.GetInvitationToken(cohostAccount.Email);
        var accept = await cohost.PostAsJsonAsync("/api/co-host-invitations/accept", new { Token = token });
        Assert.Equal(HttpStatusCode.NoContent, accept.StatusCode);
        if (permissions.Length == 0)
        {
            var clear = await owner.PutAsJsonAsync($"/api/weddings/{weddingId}/co-hosts/{cohostAccount.Id}/scopes", new UpdateCoHostScopesInput([]));
            Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        }
        return (await owner.GetFromJsonAsync<CoHostDto>($"/api/weddings/{weddingId}/co-hosts/{cohostAccount.Id}"))!;
    }

    internal static async Task<HttpClient> SignIn(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, string prefix)
    {
        var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var email = $"{prefix}-{Guid.NewGuid():N}@example.test";
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterAccount(email, Password, prefix));
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginAccount(email, Password));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var tokens = (await login.Content.ReadFromJsonAsync<TokenDto>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        return client;
    }
}

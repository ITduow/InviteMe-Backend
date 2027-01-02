using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class CoHostReceptionScopeTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task InvitationAndScopeChangesIsolateReceptionsAndGuestGroups() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-scope-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "reception-scope-cohost");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "cohost-reception-scope");
        var basePath = $"/api/weddings/{wedding.Id}";
        async Task<ReceptionDto> Reception(string name) =>
            await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions", new CreateReception(name)));
        var bride = await Reception("Tiệc nhà gái");
        var groom = await Reception("Tiệc nhà trai");
        var joint = await Reception("Tiệc chung");
        string Path(Guid receptionId) => $"{basePath}/receptions/{receptionId}";

        var account = await cohost.GetFromJsonAsync<JsonElement>("/api/auth/me");
        var email = account.GetProperty("email").GetString()!;
        var grants = new CoHostPermissionScopeInput[]
        {
            new("GUEST_EDIT", [GuestGroupKind.RELATIVES], ReceptionId: bride.Id),
            new("CHECKIN_MANAGE", [], true, bride.Id),
            new("GIFT_RECORD", [], true, bride.Id),
            new("SEATING_VIEW", [], true, joint.Id)
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(basePath + "/co-host-invitations",
            new CreateCoHostInvitationInput(email, [new("SEATING_VIEW", [], true, Guid.NewGuid())]))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(basePath + "/co-host-invitations",
            new CreateCoHostInvitationInput(email, grants))).StatusCode);
        var token = DatabaseApiFactory.GetInvitationToken(email);
        var preview = await Read<CoHostInvitationDto>(await cohost.PostAsJsonAsync("/api/co-host-invitations/preview", new { token }));
        Assert.Contains(preview.Grants, g => g.ReceptionId == bride.Id && g.ReceptionType == "Tiệc nhà gái" && g.ReceptionName == "Tiệc nhà gái");
        Assert.Equal(HttpStatusCode.NoContent, (await cohost.PostAsJsonAsync("/api/co-host-invitations/accept", new { token })).StatusCode);

        var visible = await cohost.GetFromJsonAsync<ReceptionDto[]>(basePath + "/receptions");
        Assert.Equal(new[] { bride.Id, joint.Id }.Order(), visible!.Select(r => r.Id).Order());
        async Task<PlanningGuestDto> Guest(Guid receptionId, string name, GuestGroupKind group)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Path(receptionId) + "/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(name, Group: group))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request));
        }
        var relative = await Guest(bride.Id, "Relative", GuestGroupKind.RELATIVES);
        var friend = await Guest(bride.Id, "Friend", GuestGroupKind.FRIENDS);
        var groomGuest = await Guest(groom.Id, "Groom guest", GuestGroupKind.RELATIVES);
        var guests = await cohost.GetFromJsonAsync<PlanningGuestPage>(Path(bride.Id) + "/guest-planning/guests");
        Assert.Equal(relative.Id, Assert.Single(guests!.Items).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await cohost.GetAsync(Path(groom.Id) + "/guest-planning/guests")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync(basePath + "/guest-planning/guests")).StatusCode);
        var access = await cohost.GetFromJsonAsync<JsonElement>(Path(joint.Id) + "/access");
        var permissions = access.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).ToArray();
        Assert.Contains("SEATING_VIEW", permissions);
        Assert.DoesNotContain("SEATING_EDIT", permissions);
        Assert.DoesNotContain("CHECKIN_MANAGE", permissions);
        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.PostAsync(Path(joint.Id) + "/guest-planning/seating-plan/publish", null)).StatusCode);
        var counter = await cohost.GetFromJsonAsync<JsonElement[]>(Path(bride.Id) + "/guest-planning/reception/search?q=Friend");
        Assert.Equal(friend.Id, Assert.Single(counter!).GetProperty("receptionInvitationId").GetGuid());
        var foreignToken = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == groomGuest.Id)
            .Select(g => g.InvitationToken).SingleAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await cohost.GetAsync(
            Path(bride.Id) + $"/guest-planning/seat-lookup?code={foreignToken}")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await cohost.PostAsJsonAsync(Path(bride.Id) + "/gifts",
            new RecordGift("CASH", ReceptionInvitationId: friend.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cohost.PostAsJsonAsync(Path(bride.Id) + "/gifts",
            new RecordGift("CASH", ReceptionInvitationId: groomGuest.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync(basePath + "/gifts/reception")).StatusCode);

        var memberPath = $"{basePath}/co-hosts/{account.GetProperty("id").GetGuid()}/scopes";
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(memberPath,
            new UpdateCoHostScopesInput([grants[^1]]))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cohost.GetAsync(Path(bride.Id) + "/access")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await cohost.GetAsync(Path(joint.Id) + "/access")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(memberPath,
            new UpdateCoHostScopesInput([new("WALK_IN_MANAGE", [], true, bride.Id)]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await cohost.GetAsync(Path(bride.Id) + "/rsvp-settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync(Path(bride.Id) + "/guest-planning/reception/search?q=Friend")).StatusCode);
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

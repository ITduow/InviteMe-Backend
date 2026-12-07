using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Rsvps;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class DemoRsvpJobTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoIsAlwaysAvailableButOnlyToTheWeddingOwner() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true", ["DemoRsvp:Enabled"] = "false" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "always-demo-owner");
        using var outsider = await CoHostPermissionTests.SignIn(factory, "always-demo-outsider");
        foreach (var name in new[] { "always-demo-one", "always-demo-two" })
        {
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, name);
            var receptionResponse = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type = "JOINT" });
            Assert.Equal(HttpStatusCode.Created, receptionResponse.StatusCode);
            var reception = (await receptionResponse.Content.ReadFromJsonAsync<ReceptionDto>())!;
            var path = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}/demo-rsvp";
            var response = await owner.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("NOT_STARTED", (await response.Content.ReadFromJsonAsync<DemoRsvpProgress>())!.Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(path, new StartDemoRsvp())).StatusCode);
        }
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoAnswersEveryInvitationAndRerunDoesNotDuplicateCashGifts() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "demo-rsvp-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-rsvp");
        var receptionResponse = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type = "JOINT" });
        Assert.Equal(HttpStatusCode.Created, receptionResponse.StatusCode);
        var reception = (await receptionResponse.Content.ReadFromJsonAsync<ReceptionDto>())!;
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.02))).StatusCode);
        using var outsider = await CoHostPermissionTests.SignIn(factory, "demo-rsvp-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.02))).StatusCode);
        for (var i = 0; i < 20; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/guest-planning/guests")
                { Content = JsonContent.Create(new CreatePlanningGuest($"Demo guest {i}", ExpectedPeople: 2)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(request)).StatusCode);
        }
        var path = root + "/demo-rsvp";
        // The demo must respect the reception-wide window, not just individual invitation locks.
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        var opened = await owner.PutAsJsonAsync(root + "/rsvp-window", new SetReceptionRsvp(reception.Version, DateTimeOffset.UtcNow, null, false));
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        reception = (await opened.Content.ReadFromJsonAsync<ReceptionDto>())!;
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        var first = await Wait(owner, path);
        Assert.Equal((20, 1, 20, 0, 12, 12), (first.Total, first.DeclinedTarget, first.Processed, first.Failed, first.GiftTarget, first.GiftSucceeded));
        var responses = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == wedding.Id).ToListAsync();
        Assert.Equal(19, responses.Count(x => x.Status == "ATTENDING"));
        Assert.Single(responses, x => x.Status == "DECLINED");
        var gifts = await db.Set<Gift>().IgnoreQueryFilters().AsNoTracking().Where(x => x.WeddingId == wedding.Id).ToListAsync();
        Assert.Equal(12, gifts.Count);
        Assert.All(gifts, x => { Assert.Equal(Gift.Cash, x.Method); Assert.Equal(Gift.Paid, x.Status); });
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
        Assert.Equal("COMPLETED", (await Wait(owner, path)).Status);
        Assert.Equal(12, await db.Set<Gift>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding.Id));
        var closed = await owner.PutAsJsonAsync(root + "/rsvp-window", new SetReceptionRsvp(reception.Version, reception.RsvpOpensAt, null, true));
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path, new StartDemoRsvp(0.02))).StatusCode);
    });

    private static async Task<DemoRsvpProgress> Wait(HttpClient client, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var state = (await client.GetFromJsonAsync<DemoRsvpProgress>(path, timeout.Token))!;
            if (state.Status is not ("QUEUED" or "RUNNING"))
            {
                Assert.True(state.Status == "COMPLETED", $"{state.Status}: {state.ErrorCode}");
                return state;
            }
            await Task.Delay(250, timeout.Token);
        }
    }
}


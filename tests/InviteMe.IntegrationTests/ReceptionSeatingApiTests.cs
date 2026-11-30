using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionSeatingApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ReceptionsIsolateSeatingPlansTablesPublicationAndPublicGuestSeats() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "seating-reception-owner");
        var at = DateTimeOffset.UtcNow.AddMonths(3);
        var wedding = await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings",
            new CreateWeddingInput("Seating receptions", "seating-receptions", at, "Shared hall", "Shared address", 200, at.AddDays(-7))), HttpStatusCode.Created);
        // Two receptions and public seat lookup both need a paid plan.
        await PlanApiTests.UseBasicPlan(db, wedding.Id);

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception(Domain.Weddings.WeddingReceptionType.GROOM)), HttpStatusCode.Created);
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception(Domain.Weddings.WeddingReceptionType.BRIDE)), HttpStatusCode.Created);

        // Side remains independent of Reception type: BRIDE-side guest in GROOM reception is valid.
        var groomGuest = await Read<PlanningGuestDto>(await CreateGuest(owner, wedding.Id, groom.Id,
            new CreatePlanningGuest("Khách nhà trai", ExpectedPeople: 1, Side: "BRIDE", Group: PlanningGroupKind.FRIENDS)), HttpStatusCode.Created);
        var brideGuest = await Read<PlanningGuestDto>(await CreateGuest(owner, wedding.Id, bride.Id,
            new CreatePlanningGuest("Khách nhà gái", ExpectedPeople: 1, Side: "GROOM", Group: PlanningGroupKind.FAMILY)), HttpStatusCode.Created);

        var groomSeating = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/seating-plan";
        var brideSeating = $"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/seating-plan";

        // Both receptions can create a table at the exact same (BRIDE, 1, 1) slot without colliding.
        var groomPlan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(groomSeating,
            new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn Trai 1", Capacity: 8, Side: "BRIDE", Row: 1, Column: 1)), HttpStatusCode.OK);
        var bridePlan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(brideSeating,
            new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn Gái 1", Capacity: 8, Side: "BRIDE", Row: 1, Column: 1)), HttpStatusCode.OK);

        Assert.Single(groomPlan.Tables);
        Assert.Single(bridePlan.Tables);
        Assert.NotEqual(groomPlan.Tables[0].Id, bridePlan.Tables[0].Id);

        // Cross-reception place assignment must be rejected.
        var crossAssign = await owner.PatchAsJsonAsync(groomSeating,
            new ChangePlanningSeating(groomPlan.Version, "MOVE_PLACES", TableId: groomPlan.Tables[0].Id, SeatNumber: 1, PlaceIds: [bridePlan.Places[0].Id]));
        Assert.Equal(HttpStatusCode.NotFound, crossAssign.StatusCode);

        // Assign each guest in their own reception.
        groomPlan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(groomSeating,
            new ChangePlanningSeating(groomPlan.Version, "MOVE_PLACES", TableId: groomPlan.Tables[0].Id, SeatNumber: 1, PlaceIds: [groomPlan.Places[0].Id])), HttpStatusCode.OK);
        Assert.Single(groomPlan.Assignments);

        // Publishing GROOM seating never publishes BRIDE seating.
        var groomPub = await Read<SeatingPublicationDto>(await owner.PostAsync($"{groomSeating}/publish", null), HttpStatusCode.OK);
        var bridePub = await Read<SeatingPublicationDto>(await owner.GetAsync($"{brideSeating}/publication"), HttpStatusCode.OK);
        Assert.True(groomPub.Published);
        Assert.False(bridePub.Published);

        // Guest public seats endpoint resolves the guest's reception seating plan.
        using var anon = factory.CreateClient();
        Assert.NotNull(groomGuest.InvitationPath);
        var groomToken = groomGuest.InvitationPath!.Split('/').Last();

        // Publish groom invitation so public seats returns 200.
        var savedDesign = await Read<InviteMe.Application.Features.Invitations.InvitationDesignDto>(
            await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{groom.Id}/invitation-design",
                new InviteMe.Application.Features.Invitations.SaveInvitationDesign(0, PublicationLifecycleTests.Design("Groom invitation"))),
            HttpStatusCode.OK);
        var publishDesign = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{groom.Id}/invitation-design/publish",
            new InviteMe.Application.Features.Invitations.PublishInvitationDesign(savedDesign.Version, 0));
        Assert.Equal(HttpStatusCode.OK, publishDesign.StatusCode);

        var publicSeats = await Read<GuestSeatsDto>(await anon.GetAsync($"/api/guest-invitations/{groomToken}/seats"), HttpStatusCode.OK);
        Assert.True(publicSeats.Published);
        Assert.Equal("Bàn Trai 1", Assert.Single(publicSeats.Seats).Table);
    });

    private static Task<HttpResponseMessage> CreateGuest(HttpClient owner, Guid wedding, Guid reception, CreatePlanningGuest input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding}/receptions/{reception}/guest-planning/guests")
        {
            Content = JsonContent.Create(input)
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return owner.SendAsync(request);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.True(response.StatusCode == status, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

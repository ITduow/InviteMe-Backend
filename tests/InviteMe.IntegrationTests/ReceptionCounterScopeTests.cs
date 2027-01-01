using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionCounterScopeTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CounterUsesSharedQuotaAndReceptionPolicyWithoutTokenOrDirectIdBypass() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "counter-scope-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "counter-scope");
        var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, 0, (PlanLimits.Unlimited with { GuestPlaces = 5 }).ToJson(), Plan.Active);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow)); await db.SaveChangesAsync();
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 5 }));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 5 }));
        string Root(Guid reception) => $"/api/weddings/{wedding.Id}/receptions/{reception}";
        foreach (var id in new[] { groom.Id, bride.Id })
            await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(Root(id) + "/rsvp-settings", new SaveRsvpSettings(0, "OPTIONAL", true)));
        async Task<HttpResponseMessage> Post(Guid reception, string suffix, object input)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Root(reception) + "/guest-planning/" + suffix) { Content = JsonContent.Create(input) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString()); return await owner.SendAsync(request);
        }
        var invited = await Read<PlanningGuestDto>(await Post(groom.Id, "guests", new CreatePlanningGuest("Invited party", ExpectedPeople: 2, Companions: ["Invited named companion"])));
        var walkIn = await Read<WalkInResultDto>(await Post(bride.Id, "walk-ins", new AddWalkIn(null, "Bride walk-in", 2, Names: ["Bride walk-in companion"])));
        var race = await Task.WhenAll(Post(groom.Id, "walk-ins", new AddWalkIn(null, "Groom final place", 1)),
            Post(bride.Id, "walk-ins", new AddWalkIn(null, "Bride final place", 1)));
        Assert.Single(race, r => r.StatusCode == HttpStatusCode.OK);
        var rejection = Assert.Single(race, r => r.StatusCode == HttpStatusCode.Forbidden);
        Assert.Equal(PlanRules.LimitReached, (await rejection.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var companion = await Post(groom.Id, "walk-ins", new AddWalkIn(invited.Id, null, 1, Names: ["Groom walk-in companion"]));
        Assert.Equal(HttpStatusCode.Forbidden, companion.StatusCode);
        Assert.Equal(5, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        Assert.Equal(2, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == invited.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await Post(bride.Id, "walk-ins", new AddWalkIn(invited.Id, null, 1))).StatusCode);
        var token = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == invited.Id).Select(g => g.InvitationToken).SingleAsync();
        var wrongReceptionLookup = await owner.GetAsync(Root(bride.Id) + $"/guest-planning/seat-lookup?code={token}");
        Assert.Equal(HttpStatusCode.Conflict, wrongReceptionLookup.StatusCode);
        var wrongReceptionBody = await wrongReceptionLookup.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("WRONG_RECEPTION", wrongReceptionBody.GetProperty("code").GetString());
        Assert.Equal(groom.Id, wrongReceptionBody.GetProperty("receptionId").GetGuid());
        // A+ (Sprint 1/7): WeddingReceptionType enum removed; WRONG_RECEPTION reports the custom reception Name.
        Assert.Equal("Tiệc nhà trai", wrongReceptionBody.GetProperty("receptionType").GetString());
        var legacyLookup = await owner.GetAsync($"/api/weddings/{wedding.Id}/guest-planning/seat-lookup?code={token}");
        Assert.Equal(HttpStatusCode.Conflict, legacyLookup.StatusCode);
        var legacyBody = await legacyLookup.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("WRONG_RECEPTION", legacyBody.GetProperty("code").GetString());
        Assert.Equal("Tiệc nhà trai", legacyBody.GetProperty("receptionType").GetString());
        var places = await db.Set<Guest>().Where(p => p.ReceptionInvitationId == invited.Id).OrderBy(p => p.InvitationOrder).Select(p => p.Id).ToListAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await Post(bride.Id, "check-ins", new CheckInGuests(null, invited.Id, places))).StatusCode);
        var wrongReceptionCheckIn = await Post(bride.Id, "check-ins", new CheckInGuests(token, null, places));
        Assert.Equal(HttpStatusCode.Conflict, wrongReceptionCheckIn.StatusCode);
        var wrongCheckInBody = await wrongReceptionCheckIn.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("WRONG_RECEPTION", wrongCheckInBody.GetProperty("code").GetString());
        Assert.Equal("Tiệc nhà trai", wrongCheckInBody.GetProperty("receptionType").GetString());
        var arrived = await Read<CheckInResultDto>(await Post(groom.Id, "check-ins", new CheckInGuests(null, invited.Id, places)));
        Assert.All(arrived.Places, p => Assert.Equal(CheckInMethod.CounterVerified, p.CheckInMethod));
        Assert.Equal(2, await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.Guest.ReceptionInvitationId == invited.Id && EF.Property<Guid?>(c, "ReceptionId") == groom.Id));
        await Read<VoidCheckInResultDto>(await Post(groom.Id, $"check-ins/{places[0]}/void", new VoidCheckIn("Wrong scan")));
        // The rule is only locked once the reception is receiving guests.
        await Read<ReceptionDto>(await owner.PostAsJsonAsync(Root(groom.Id) + "/start-reception", new StartReception(groom.Version)));
        var locked = await owner.PutAsJsonAsync(Root(groom.Id) + "/rsvp-settings", new SaveRsvpSettings(1, "REQUIRED", true));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, locked.StatusCode);
        var all = await owner.GetFromJsonAsync<PlanningGuestPage>($"/api/weddings/{wedding.Id}/ai/thank-you-messages/recipients");
        Assert.Equal(3, all!.Items.Count);
        var filtered = await owner.GetFromJsonAsync<PlanningGuestPage>($"/api/weddings/{wedding.Id}/ai/thank-you-messages/recipients?receptionId={bride.Id}");
        Assert.All(filtered!.Items, g => Assert.Equal(bride.Id, g.ReceptionId));
        Assert.Contains(filtered.Items, g => g.Id == walkIn.GuestId);
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

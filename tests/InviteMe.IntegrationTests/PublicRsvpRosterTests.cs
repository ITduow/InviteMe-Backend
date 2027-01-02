using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class PublicRsvpRosterTests
{
    [PostgreSqlFact]
    public Task SharedRosterKeepsNamesAndIdentitiesWhenUnselectedAndPreservesOtherReceptions() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "public-roster-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "public-roster");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 100 }));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 100 }));
        using var create = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("An", AdditionalGuestLimitOverride: 2)) };
        create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(create));
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == created.Id);
        using var createBride = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("An", AdditionalGuestLimitOverride: 2)) };
        createBride.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var createdBride = await Read<PlanningGuestDto>(await owner.SendAsync(createBride));
        var brideInvitationEntity = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == createdBride.Id);

        var party = invitation;
        var brideParty = brideInvitationEntity;

        await ReceptionRsvpFixture.Open(owner, wedding.Id, groom.Id);
        await ReceptionRsvpFixture.Open(owner, wedding.Id, bride.Id);
        using var guest = factory.CreateHttpsClient();
        var groomBasePath = $"/api/rsvp/{invitation.InvitationToken}";
        var brideBasePath = $"/api/rsvp/{brideInvitationEntity.InvitationToken}";
        var members = new CreateRsvpMembers([new(Guid.NewGuid(), "Nhi"), new(Guid.NewGuid(), "Nhi")]);
        var people = await Read<List<CreatedRsvpMemberDto>>(await guest.PostAsJsonAsync(groomBasePath + "/members/batch", members));
        var retry = await Read<List<CreatedRsvpMemberDto>>(await guest.PostAsJsonAsync(groomBasePath + "/members/batch", members));
        Assert.Equal(people.Select(x => x.Id), retry.Select(x => x.Id));
        Assert.NotEqual(people[0].Id, people[1].Id);
        var bridePeople = await Read<List<CreatedRsvpMemberDto>>(await guest.PostAsJsonAsync(brideBasePath + "/members/batch",
            new CreateRsvpMembers([new(Guid.NewGuid(), "Nhi")])));
        var hub = await Read<RsvpHubDto>(await guest.GetAsync(groomBasePath + "/hub"));
        Assert.Equal("An", hub.KnownCompanions.Single(p=>p.FullName=="An").FullName);
        Assert.Equal(3, hub.KnownCompanions.Count);
        // Typed names are not guests until the answer that includes them is accepted.
        Assert.Equal(2, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == party.Id || p.ReceptionInvitationId == brideParty.Id));
        var groomPath = groomBasePath + $"/receptions/{created.Id}";
        var brideInvitation = brideInvitationEntity.Id;
        var initialEmpty = await Read<RsvpDto>(await guest.PostAsJsonAsync(brideBasePath + $"/receptions/{brideInvitation}",
            new SubmitRsvp(0, "DECLINED", Attendees: [])));
        Assert.Equal("PENDING", initialEmpty.Status);
        Assert.NotNull(initialEmpty.SubmittedAt);
        var brideReply = await Read<RsvpDto>(await guest.PutAsJsonAsync(brideBasePath + $"/receptions/{brideInvitation}",
            new SubmitRsvp(initialEmpty.Version, "ATTENDING", Attendees: [new(null, null, "ATTENDING", bridePeople[0].Id)])));
        var first = await Read<RsvpDto>(await guest.PostAsJsonAsync(groomPath,
            new SubmitRsvp(0, "ATTENDING", Attendees:
            [new(null, "Changed leader", "ATTENDING", hub.KnownCompanions.Single(p=>p.FullName=="An").GuestId),
             new(null, "Changed Nhi", "ATTENDING", people[0].Id), new(null, null, "MAYBE", people[1].Id)])));
        Assert.Equal((2, 1), (first.PartySize, first.MaybePartySize));
        Assert.Equal("An", first.Participants.Single(x => x.GuestId == hub.KnownCompanions.Single(p=>p.FullName=="An").GuestId).FullName);
        Assert.All(first.Participants.Where(x => x.GuestId != hub.KnownCompanions.Single(p=>p.FullName=="An").GuestId), x => Assert.Equal("Nhi", x.FullName));
        Assert.DoesNotContain(first.Response!.Attendees!, x => x.FullName?.StartsWith("Changed") == true);
        var seatedSlot = first.Participants.Single(x => x.GuestId == people[0].Id).Id;
        Assert.Equal(people[0].Id, seatedSlot);
        var seatingPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/seating-plan";
        var seatPlan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seatingPath, new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Roster table", Capacity: 3)));
        var table = Assert.Single(seatPlan.Tables);
        seatPlan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seatingPath,
            new ChangePlanningSeating(seatPlan.Version, "MOVE_PLACES", table.Id, GuestIds: [seatedSlot])));
        Assert.Equal(seatedSlot, Assert.Single(seatPlan.Assignments).GuestId);
        var dashboardPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/rsvps/dashboard";
        var beforeEmpty = await Read<RsvpDashboardDto>(await owner.GetAsync(dashboardPath));
        Assert.Equal(new RsvpSeatStats(3, 2, 1, 0, 0, 1), beforeEmpty.Seats);
        var empty = await Read<RsvpDto>(await guest.PutAsJsonAsync(groomPath, new SubmitRsvp(first.Version, "DECLINED", Attendees: [])));
        Assert.Equal("PENDING", empty.Status);
        Assert.Equal((0, 0, 3, 3), (empty.PartySize, empty.MaybePartySize, empty.Places.Count, empty.Participants.Count));
        Assert.Empty(empty.Response!.Attendees!);
        Assert.All(empty.Places, x => Assert.Equal("PENDING", x.Status));
        Assert.NotNull(empty.SubmittedAt);
        var noChange = await Read<RsvpDto>(await guest.PutAsJsonAsync(groomPath, new SubmitRsvp(empty.Version, "DECLINED", Attendees: [])));
        Assert.Equal(empty.Version, noChange.Version);
        Assert.Equal(3, await db.Set<Guest>().CountAsync(x => x.ReceptionInvitationId == party.Id));
        Assert.Equal(5, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == party.Id || p.ReceptionInvitationId == brideParty.Id));
        Assert.True(await db.Set<SeatAssignment>().AnyAsync(x => x.GuestId == seatedSlot && x.TableId == table.Id));
        var afterEmptyBrideHub = await Read<RsvpHubDto>(await guest.GetAsync(brideBasePath + "/hub"));
        var unchanged = afterEmptyBrideHub.Receptions.Single(x => x.ReceptionInvitationId == brideReply.GuestId).Rsvp;
        Assert.Equal(brideReply.Version, unchanged.Version);
        Assert.Equal(bridePeople[0].Id, Assert.Single(unchanged.Participants, p => p.AttendanceStatus == "ATTENDING").GuestId);
        var stats = await Read<RsvpDashboardDto>(await owner.GetAsync(dashboardPath));
        Assert.Equal(0, stats.Invitations.Declined);
        Assert.Equal(0, stats.People.Expected);
        Assert.Equal(3, stats.Capacity.Allocated);
        Assert.Equal(new RsvpSeatStats(3, 0, 0, 3, 0, 0), stats.Seats);
        var again = await Read<RsvpDto>(await guest.PutAsJsonAsync(groomPath,
            new SubmitRsvp(empty.Version, "ATTENDING", Attendees: [new(null, null, "ATTENDING", people[0].Id)])));
        var arrived = Assert.Single(again.Participants, p => p.AttendanceStatus == "ATTENDING");
        var checkInPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/check-ins";
        var checkIn = await Read<CheckInResultDto>(await owner.PostAsJsonAsync(checkInPath, new CheckInGuests(null, created.Id, [arrived.Id])));
        Assert.Equal(arrived.Id, Assert.Single(checkIn.Guests).GuestId);
        Assert.Equal(arrived.Id, (await db.Set<GuestCheckIn>().IgnoreQueryFilters().SingleAsync(c => c.Guest.ReceptionInvitationId == created.Id)).GuestId);
        var blocked = await guest.PutAsJsonAsync(groomPath, new SubmitRsvp(again.Version, "DECLINED", Attendees: []));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        Assert.Contains("RSVP_ALREADY_CHECKED_IN", await blocked.Content.ReadAsStringAsync());
        var finalHub = await Read<RsvpHubDto>(await guest.GetAsync(groomBasePath + "/hub"));
        Assert.Equal(3, finalHub.KnownCompanions.Count);
        Assert.All(finalHub.KnownCompanions.Where(m=>m.FullName!="An"), x => Assert.Equal("Nhi", x.FullName));
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

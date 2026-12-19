using System.Net;
using System.Net.Http.Json;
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
        { Content = JsonContent.Create(new CreatePlanningGuest("An", ExpectedPeople: 3)) };
        create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(create));
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == created.Id);
        using var createBride = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("An", ExpectedPeople: 3)) };
        createBride.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var createdBride = await Read<PlanningGuestDto>(await owner.SendAsync(createBride));
        var brideInvitationEntity = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == createdBride.Id);

        var party = await db.Set<Party>().SingleAsync(x => x.Id == invitation.PartyId);
        var brideParty = await db.Set<Party>().SingleAsync(x => x.Id == brideInvitationEntity.PartyId);
        var legacyToken = new string('d', 64);
        party.InvitationToken = null;
        brideParty.InvitationToken = null;
        db.AddRange(
            new LegacyPartyInvitationLink
            {
                Id = Guid.NewGuid(),
                Token = legacyToken,
                WeddingId = wedding.Id,
                OriginalPartyId = party.Id,
                ReceptionInvitationId = invitation.Id,
                LocalPartyId = party.Id,
                GuestIdMapJson = $$"""{"{{party.LeaderGuestId}}":"{{party.LeaderGuestId}}"}"""
            },
            new LegacyPartyInvitationLink
            {
                Id = Guid.NewGuid(),
                Token = legacyToken,
                WeddingId = wedding.Id,
                OriginalPartyId = party.Id,
                ReceptionInvitationId = brideInvitationEntity.Id,
                LocalPartyId = brideParty.Id,
                GuestIdMapJson = $$"""{"{{party.LeaderGuestId}}":"{{brideParty.LeaderGuestId}}"}"""
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await ReceptionRsvpFixture.Open(owner, wedding.Id, groom.Id);
        await ReceptionRsvpFixture.Open(owner, wedding.Id, bride.Id);
        using var guest = factory.CreateHttpsClient();
        var path = $"/api/rsvp/{legacyToken}";
        var members = new CreateRsvpMembers([new(Guid.NewGuid(), "Nhi"), new(Guid.NewGuid(), "Nhi")]);
        var people = await Read<List<CreatedRsvpMemberDto>>(await guest.PostAsJsonAsync(path + "/members/batch", members));
        var retry = await Read<List<CreatedRsvpMemberDto>>(await guest.PostAsJsonAsync(path + "/members/batch", members));
        Assert.Equal(people.Select(x => x.Id), retry.Select(x => x.Id));
        Assert.NotEqual(people[0].Id, people[1].Id);
        var hub = await Read<RsvpHubDto>(await guest.GetAsync(path + "/hub"));
        Assert.Equal("An", hub.LeaderFullName);
        Assert.Equal(2, hub.KnownCompanions.Count);
        Assert.Equal(6, await db.Set<InvitationSlot>().CountAsync(x => x.PartyId == party.Id || x.PartyId == brideParty.Id));
        var groomPath = path + $"/receptions/{created.Id}";
        var brideInvitation = hub.Receptions.Single(x => x.ReceptionId == bride.Id).ReceptionInvitationId;
        var initialEmpty = await Read<RsvpDto>(await guest.PostAsJsonAsync(path + $"/receptions/{brideInvitation}",
            new SubmitRsvp(0, "DECLINED", Attendees: [])));
        Assert.Equal("PENDING", initialEmpty.Status);
        Assert.NotNull(initialEmpty.SubmittedAt);
        var brideReply = await Read<RsvpDto>(await guest.PutAsJsonAsync(path + $"/receptions/{brideInvitation}",
            new SubmitRsvp(initialEmpty.Version, "ATTENDING", Attendees: [new(null, null, "ATTENDING", people[0].Id)])));
        var first = await Read<RsvpDto>(await guest.PostAsJsonAsync(groomPath,
            new SubmitRsvp(0, "ATTENDING", Attendees:
            [new(null, "Changed leader", "ATTENDING", party.LeaderGuestId),
             new(null, "Changed Nhi", "DECLINED", people[0].Id), new(null, null, "MAYBE", people[1].Id)])));
        Assert.Equal((1, 1), (first.PartySize, first.MaybePartySize));
        Assert.Equal("An", first.Participants.Single(x => x.GuestId == party.LeaderGuestId).FullName);
        Assert.All(first.Participants.Where(x => x.GuestId != party.LeaderGuestId), x => Assert.Equal("Nhi", x.FullName));
        Assert.DoesNotContain(first.Response!.Attendees!, x => x.FullName?.StartsWith("Changed") == true);
        var seatedSlot = first.Participants.Single(x => x.GuestId == people[0].Id).Id;
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Roster table", Capacity = 3 };
        db.Add(table); db.Entry(table).Property("ReceptionId").CurrentValue = groom.Id;
        db.Add(new SeatAssignment { PlaceId = seatedSlot, TableId = table.Id, SeatNumber = 1 });
        await db.SaveChangesAsync();
        var dashboardPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/rsvps/dashboard";
        var beforeEmpty = await Read<RsvpDashboardDto>(await owner.GetAsync(dashboardPath));
        Assert.Equal(new RsvpSeatStats(3, 1, 1, 0, 1,
            first.Participants.Single(p => p.Id == seatedSlot).AttendanceStatus == "ATTENDING" ? 0 : 1), beforeEmpty.Seats);
        var empty = await Read<RsvpDto>(await guest.PutAsJsonAsync(groomPath, new SubmitRsvp(first.Version, "DECLINED", Attendees: [])));
        Assert.Equal("PENDING", empty.Status);
        Assert.Equal((0, 0, 3, 0), (empty.PartySize, empty.MaybePartySize, empty.Places.Count, empty.Participants.Count));
        Assert.Empty(empty.Response!.Attendees!);
        Assert.All(empty.Places, x => Assert.Equal("PENDING", x.Status));
        Assert.NotNull(empty.SubmittedAt);
        var noChange = await Read<RsvpDto>(await guest.PutAsJsonAsync(groomPath, new SubmitRsvp(empty.Version, "DECLINED", Attendees: [])));
        Assert.Equal(empty.Version, noChange.Version);
        Assert.Equal(3, await db.Set<Guest>().CountAsync(x => x.PartyId == party.Id));
        Assert.Equal(6, await db.Set<InvitationSlot>().CountAsync(x => x.PartyId == party.Id || x.PartyId == brideParty.Id));
        Assert.True(await db.Set<SeatAssignment>().AnyAsync(x => x.PlaceId == seatedSlot && x.TableId == table.Id));
        var afterEmptyHub = await Read<RsvpHubDto>(await guest.GetAsync(path + "/hub"));
        var unchanged = afterEmptyHub.Receptions.Single(x => x.ReceptionInvitationId == brideReply.GuestId).Rsvp;
        Assert.Equal(brideReply.Version, unchanged.Version);
        Assert.Equal(people[0].Id, Assert.Single(unchanged.Participants).GuestId);
        var stats = await Read<RsvpDashboardDto>(await owner.GetAsync(dashboardPath));
        Assert.Equal(0, stats.Invitations.Declined);
        Assert.Equal(0, stats.People.Expected);
        Assert.Equal(3, stats.Capacity.Allocated);
        Assert.Equal(new RsvpSeatStats(3, 0, 0, 3, 0, 0), stats.Seats);
        var again = await Read<RsvpDto>(await guest.PutAsJsonAsync(groomPath,
            new SubmitRsvp(empty.Version, "ATTENDING", Attendees: [new(null, null, "ATTENDING", people[0].Id)])));
        var arrived = Assert.Single(again.Participants);
        var checkIn = new GuestCheckIn { Id = Guid.NewGuid(), WeddingId = wedding.Id, GuestId = created.Id,
            PlaceId = arrived.Id, ParticipantId = arrived.Id, CheckedInAt = DateTimeOffset.UtcNow,
            CheckedInBy = wedding.OwnerUserId, Kind = "INVITED" };
        db.Add(checkIn); db.Entry(checkIn).Property("ReceptionId").CurrentValue = groom.Id;
        await db.SaveChangesAsync();
        var blocked = await guest.PutAsJsonAsync(groomPath, new SubmitRsvp(again.Version, "DECLINED", Attendees: []));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        Assert.Contains("RSVP_ALREADY_CHECKED_IN", await blocked.Content.ReadAsStringAsync());
        var finalHub = await Read<RsvpHubDto>(await guest.GetAsync(path + "/hub"));
        Assert.Equal(2, finalHub.KnownCompanions.Count);
        Assert.All(finalHub.KnownCompanions, x => Assert.Equal("Nhi", x.FullName));
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

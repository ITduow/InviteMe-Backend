using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Gifts;
using InviteMe.Domain.Gifts;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class AdditionalGuestAllowanceTests
{
    [PostgreSqlFact]
    public Task AllowanceDoesNotConsumeCapacityAndOnlyAcceptedNamesBecomeGuests() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "additional-guest-allowance");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "additional-guest-allowance");
            var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc gia đình", MaxCapacity: 2)));
            var route = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
            var planning = route + "/guest-planning";
            using var create = new HttpRequestMessage(HttpMethod.Post, planning + "/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Nguyễn Minh An", AdditionalGuestLimitOverride: 2)) };
            create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var guest = await Read<PlanningGuestDto>(await owner.SendAsync(create));
            var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == guest.Id);
            Assert.Equal(2, invitation.AdditionalGuestLimitOverride);
            Assert.Equal(1, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == invitation.Id));
            var quotaBefore = await Read<PlanningCapacityDto>(await owner.GetAsync(planning + "/capacity"));
            Assert.Equal(1, quotaBefore.Allocated);

            var partyPath = planning + $"/wedding-guests/{invitation.Id}";
            var allowancePath = partyPath + "/additional-guest-allowance";
            foreach (var payload in new object[] { new { }, new { expectedVersion = invitation.Version },
                new { additionalGuestLimitOverride = 0 }, new { allocations = Array.Empty<object>() },
                new { allocations = Array.Empty<object>(), additionalGuestLimitOverride = 0, expectedVersion = invitation.Version } })
            {
                var rejected = await owner.PutAsJsonAsync(allowancePath, payload);
                Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
            }
            var unchanged = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == guest.Id);
            Assert.Null(unchanged.ArchivedAt);
            Assert.Equal(invitation.InvitationToken, unchanged.InvitationToken);
            Assert.Equal(2, unchanged.AdditionalGuestLimitOverride);
            Assert.Equal(invitation.Version, unchanged.Version);
            var reset = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(allowancePath,
                new SetAdditionalGuestAllowance(0, invitation.Version)));
            Assert.Single(reset.Members);
            Assert.Equal(0, Assert.Single(reset.Receptions).AdditionalGuestLimitOverride);
            Assert.Equal(0, Assert.Single(reset.Receptions).EffectiveAdditionalGuestLimit);
            var inherited = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(allowancePath,
                new SetAdditionalGuestAllowance(null, reset.Version)));
            Assert.Null(Assert.Single(inherited.Receptions).AdditionalGuestLimitOverride);
            Assert.Equal(0, Assert.Single(inherited.Receptions).EffectiveAdditionalGuestLimit);
            var party = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(
                planning + $"/wedding-guests/{invitation.Id}/additional-guest-allowance",
                new SetAdditionalGuestAllowance(4, inherited.Version)));
            Assert.Equal(4, Assert.Single(party.Receptions).AdditionalGuestLimitOverride);
            Assert.Equal(4, Assert.Single(party.Receptions).EffectiveAdditionalGuestLimit);
            Assert.Equal(1, (await Read<PlanningCapacityDto>(await owner.GetAsync(planning + "/capacity"))).Allocated);
            var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(planning + "/imports/check",
                new PlanningImport([new(2, "Nguyễn Minh An")])));
            var candidate = Assert.Single(Assert.Single(preview.Rows).Matches, m => m.GuestId == invitation.Id);
            var snapshot = Assert.IsType<ImportGuestSnapshot>(candidate.Guest);
            Assert.Equal((1, 4, 4), (snapshot.GuestCount, snapshot.AdditionalGuestLimitOverride, snapshot.EffectiveAdditionalGuestLimit));
            var existingReception = Assert.Single(snapshot.ExistingReceptions!);
            Assert.Equal((1, 4, 4), (existingReception.GuestCount, existingReception.AdditionalGuestLimitOverride, existingReception.EffectiveAdditionalGuestLimit));
            Assert.DoesNotContain(candidate.Differences, difference => difference.Field == "guestCount");

            var original = await db.Set<Guest>().AsNoTracking().SingleAsync(p => p.ReceptionInvitationId == invitation.Id);

            await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
            using var publicClient = factory.CreateHttpsClient();
            var responsePath = $"/api/rsvp/{invitation.InvitationToken}/receptions/{invitation.Id}";
            var reply = await Read<RsvpDto>(await publicClient.PostAsJsonAsync(responsePath,
                new SubmitRsvp(0, "ATTENDING", Attendees:
                    [new(original.Id, null, "ATTENDING", original.Id), new(null, "Trần Ngọc Mai", "ATTENDING")])));
            Assert.Equal(2, reply.PartySize);
            var companion = Assert.Single(reply.Participants, p => p.FullName == "Trần Ngọc Mai");
            Assert.NotNull(companion.GuestId);
            var member = await db.Set<Guest>().AsNoTracking().SingleAsync(p => p.Id == companion.GuestId);
            Assert.Equal(invitation.Id, member.ReceptionInvitationId);
            Assert.Equal("ATTENDING", member.AttendanceStatus);
            var found = await Read<List<GiftDeskGuestSearchDto>>(await owner.GetAsync(route + "/gifts/guests/search?q=Mai"));
            Assert.Equal(member.Id, Assert.Single(found).GiverGuestId);
            var envelope = new RecordGift(Gift.Cash, ReceptionInvitationId: invitation.Id, GiverGuestId: member.Id, FromDesk: true);
            using var giftRequest = new HttpRequestMessage(HttpMethod.Post, route + "/gifts") { Content = JsonContent.Create(envelope) };
            giftRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var gift = await Read<GiftDto>(await owner.SendAsync(giftRequest));
            Assert.Equal(member.Id, gift.GiverGuestId);
            Assert.Equal("Trần Ngọc Mai", gift.GiverName);
            Assert.Equal(2, (await Read<PlanningCapacityDto>(await owner.GetAsync(planning + "/capacity"))).Allocated);

            var queued = await Read<RsvpDto>(await publicClient.PutAsJsonAsync(responsePath,
                new SubmitRsvp(reply.Version, "ATTENDING", Attendees:
                    [new(original.Id, null, "ATTENDING", original.Id),
                     new(companion.Id, null, "ATTENDING", companion.GuestId),
                     new(null, "Lê Thanh Hà", "ATTENDING")])));
            Assert.Equal("EXTRA_PEOPLE", queued.PendingRequest?.Reason);
            Assert.Equal(2, queued.PartySize);
            Assert.Equal("Lê Thanh Hà", Assert.Single(queued.PendingRequest!.ExtraAttendees!).FullName);
            Assert.Equal(2, await db.Set<Guest>().CountAsync(g => g.ReceptionInvitationId == invitation.Id));
            Assert.Equal(2, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == invitation.Id));
            Assert.Equal(2, (await Read<PlanningCapacityDto>(await owner.GetAsync(planning + "/capacity"))).Allocated);

            var settings = await Read<ReceptionDto>(await owner.GetAsync(route));
            await Read<ReceptionDto>(await owner.PutAsJsonAsync(route, new UpdateReception(
                settings.Version, settings.Name, settings.StartsAt, settings.EndsAt, settings.Timezone,
                settings.VenueName, settings.VenueAddress, settings.RsvpDeadline, 4)));
            var approved = await owner.PostAsync(route + $"/rsvps/requests/{queued.PendingRequest!.Id}/approve", null);
            Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
            Assert.Equal(3, (await Read<PlanningCapacityDto>(await owner.GetAsync(planning + "/capacity"))).Allocated);

            var added = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(
                planning + $"/wedding-guests/{invitation.Id}/members",
                new CreatePartyMember(Guid.NewGuid(), "Phạm Hồng Nhung")));
            Assert.True(await db.Set<Guest>().AnyAsync(p => p.ReceptionInvitationId == invitation.Id && p.Id == added.Id));
            Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM inviteme.archived_invitation_slots WHERE \"InvitationId\" = {invitation.Id}").SingleAsync());
            Assert.Equal(4, (await Read<PlanningCapacityDto>(await owner.GetAsync(planning + "/capacity"))).Allocated);
        });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

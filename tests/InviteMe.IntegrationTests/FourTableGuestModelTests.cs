using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.CheckIn;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class FourTableGuestModelTests
{
    [PostgreSqlFact]
    public Task ReimportAllocatesExistingPartyAtomicallyWithoutDuplicatingIdentity() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "reuse-import-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reuse-import");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 10 }));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 3 }));
        var unscopedPath = $"/api/weddings/{wedding.Id}/guest-planning/imports";
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PostAsJsonAsync(unscopedPath + "/check",
            new PlanningImport([new(2, "An", ExpectedPeople: 4)]))).StatusCode);

        string ScopedImportPath(Guid recId) => $"/api/weddings/{wedding.Id}/receptions/{recId}/guest-planning/imports";
        async Task<HttpResponseMessage> Commit(Guid recId, PlanningImport input, Guid key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ScopedImportPath(recId)) { Content = JsonContent.Create(input) };
            request.Headers.Add("Idempotency-Key", key.ToString());
            return await owner.SendAsync(request);
        }

        var first = new PlanningImport([new(2, "An", ExpectedPeople: 4)], Decisions: [new(2, "CREATE_SEPARATE")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(groom.Id) + "/check", first));
        var firstImported = await Read<PlanningImportResult>(await Commit(groom.Id, first with { PreviewToken = preview.PreviewToken }, Guid.NewGuid()));
        var groomInvId = Assert.Single(firstImported.Items).GuestId;

        // Under A+ Sprint 5, ALLOCATE_EXISTING is retired in favor of independent per-reception parties.
        var retiredAllocate = new PlanningImport([new(2, "An", ExpectedPeople: 2)], Decisions: [new(2, "ALLOCATE_EXISTING", groomInvId)]);
        var retiredPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(bride.Id) + "/check", retiredAllocate));
        Assert.Contains(retiredPreview.Errors, e => e.Code == "IMPORT_ACTION_NOT_SUPPORTED");

        var second = new PlanningImport([new(2, "An", ExpectedPeople: 2)], Decisions: [new(2, "CREATE_SEPARATE")]);
        preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(bride.Id) + "/check", second));
        var key = Guid.NewGuid();
        second = second with { PreviewToken = preview.PreviewToken };
        var result = await Read<PlanningImportResult>(await Commit(bride.Id, second, key));
        var retry = await Read<PlanningImportResult>(await Commit(bride.Id, second, key));
        Assert.Equal(result.ImportId, retry.ImportId);
        Assert.Equal(2, await db.Set<Party>().CountAsync(p => p.WeddingId == wedding.Id));
        Assert.Equal(2, await db.Set<Guest>().CountAsync(p => p.WeddingId == wedding.Id));
        Assert.Equal(2, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(p => p.WeddingId == wedding.Id));
        Assert.Equal(6, await db.Set<InvitationSlot>().CountAsync(p => p.WeddingId == wedding.Id));

        // Atomic capacity enforcement on bride (maxCapacity = 3, already 2 allocated): adding 2 more rolls back cleanly.
        var mixed = new PlanningImport([new(2, "An", ExpectedPeople: 3), new(3, "Binh", ExpectedPeople: 2)],
            Decisions: [new(2, "SKIP"), new(3, "CREATE_SEPARATE")]);
        preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(bride.Id) + "/check", mixed));
        var rejected = await Commit(bride.Id, mixed with { PreviewToken = preview.PreviewToken }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Contains("RECEPTION_CAPACITY_EXCEEDED", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(2, await db.Set<Guest>().CountAsync(p => p.WeddingId == wedding.Id));
        Assert.Equal(6, await db.Set<InvitationSlot>().CountAsync(p => p.WeddingId == wedding.Id));

        // A companion can hold the sole active slot on a reception without the leader occupying a slot.
        var ceremony = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Ceremony", maxCapacity = 1 }));
        using var ceremonyCreate = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{ceremony.Id}/guest-planning/guests")
        {
            Content = JsonContent.Create(new CreatePlanningGuest("Ceremony Leader", ExpectedPeople: 1))
        };
        ceremonyCreate.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var ceremonyGuest = await Read<PlanningGuestDto>(await owner.SendAsync(ceremonyCreate));
        var ceremonyPartyId = ceremonyGuest.PartyId!.Value;
        var memberPath = $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{ceremonyPartyId}";
        var ceremonyRow = await Read<WeddingGuestRowDto>(await owner.GetAsync(memberPath));
        var companion = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(memberPath + "/members",
            new CreatePartyMember(Guid.NewGuid(), "Nhi")));
        await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(memberPath + "/member-reception",
            new ToggleMemberReception(ceremonyRow.LeaderGuestId!.Value.ToString(), ceremony.Id, false)));
        await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(memberPath + "/member-reception",
            new ToggleMemberReception(companion.Id.ToString(), ceremony.Id, true, "PENDING")));
        var companionOnly = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(p => p.WeddingId == wedding.Id && p.ReceptionId == ceremony.Id && p.ArchivedAt == null);
        Assert.Equal(companion.Id, companionOnly.GuestId);
        Assert.Equal("PENDING", companionOnly.AttendanceStatus);
    });

    [PostgreSqlFact]
    public Task AnonymousConfirmedSeatsCanBeIdentifiedAfterArrivalButNotReplaced() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "anonymous-slots-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "anonymous-slots");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("An", ExpectedPeople: 4)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        var invitation = await db.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(g => g.Id == created.Id);
        var slots = invitation.Slots.OrderBy(s => s.Position).ToArray();
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Anonymous seats", Capacity = 4 };
        db.Add(table);
        for (var i = 0; i < slots.Length; i++) db.Add(new SeatAssignment { TableId = table.Id, PlaceId = slots[i].Id, SeatNumber = i + 1 });
        await db.SaveChangesAsync();
        using var guest = factory.CreateHttpsClient();
        var path = $"/api/rsvp/{invitation.InvitationToken}";
        var confirmed = await Read<RsvpDto>(await guest.PostAsJsonAsync(path, new SubmitRsvp(0, "ATTENDING", 4)));
        Assert.Equal(4, confirmed.PartySize);
        Assert.Equal(1, await db.Set<Guest>().CountAsync(g => g.PartyId == invitation.PartyId));
        Assert.Equal(3, await db.Set<InvitationSlot>().CountAsync(s => s.InvitationId == invitation.Id && s.GuestId == null));
        db.Add(new GuestCheckIn { Id = Guid.NewGuid(), WeddingId = wedding.Id, GuestId = invitation.Id,
            PlaceId = slots[1].Id, ParticipantId = slots[1].Id, CheckedInAt = DateTimeOffset.UtcNow,
            CheckedInBy = wedding.OwnerUserId, Kind = "INVITED" });
        await db.SaveChangesAsync();
        var mai = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(path + "/members", new CreateRsvpMember(Guid.NewGuid(), "Mai")));
        var people = confirmed.Participants.Select(p => new RsvpAttendee(p.Id, null, "ATTENDING",
            p.Id == slots[1].Id ? mai.Id : p.GuestId)).ToArray();
        var identified = await Read<RsvpDto>(await guest.PutAsJsonAsync(path, new SubmitRsvp(confirmed.Version, "ATTENDING", 4, Attendees: people)));
        Assert.Equal(mai.Id, identified.Participants.Single(p => p.Id == slots[1].Id).GuestId);
        var nhi = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(path + "/members", new CreateRsvpMember(Guid.NewGuid(), "Nhi")));
        people = people.Select(p => p.ParticipantId == slots[1].Id ? p with { GuestId = nhi.Id } : p).ToArray();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await guest.PutAsJsonAsync(path,
            new SubmitRsvp(identified.Version, "ATTENDING", 4, Attendees: people))).StatusCode);
        Assert.Equal(4, await db.Set<SeatAssignment>().CountAsync(a => a.TableId == table.Id));
    });

    [PostgreSqlFact]
    public Task PopulatedUpgradePreservesContactsPlaceIdsAndCheckInBindings() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.GetService<IMigrator>().MigrateAsync("20261203091347_IndividualRsvpResponses");
        var owner = Guid.NewGuid(); var wedding = Guid.NewGuid(); var invitation = Guid.NewGuid();
        var participant = Guid.NewGuid(); var place = Guid.NewGuid(); var checkIn = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inviteme.users(id,email,full_name) VALUES ({owner},'four-table-upgrade@example.test','Owner');
            INSERT INTO inviteme.weddings(id,owner_user_id,title,slug) VALUES ({wedding},{owner},'Upgrade','four-table-upgrade');
            INSERT INTO inviteme.planning_guests("Id","WeddingId","RecipientName","ExpectedPeople","Side","Group","Phone","Email","Version")
              VALUES ({invitation},{wedding},'An',4,'GROOM','FAMILY','0901234567','an@example.test',3);
            INSERT INTO inviteme.planning_participants("Id","GuestId","FullName","Role","AttendanceStatus")
              VALUES ({participant},{invitation},'An','PRIMARY','ATTENDING');
            INSERT INTO inviteme.planning_places("Id","GuestId","Position","ParticipantId") VALUES ({place},{invitation},1,{participant});
            INSERT INTO inviteme.planning_check_ins("Id","WeddingId","GuestId","PlaceId","ParticipantId","CheckedInAt","CheckedInBy","Kind")
              VALUES ({checkIn},{wedding},{invitation},{place},{participant},CURRENT_TIMESTAMP,{owner},'INVITED');
            """);
        await db.Database.MigrateAsync();
        var migrated = await db.Set<ReceptionInvitation>().SingleAsync(x => x.Id == invitation);
        Assert.Equal(4, migrated.ExpectedPeople);
        Assert.Equal("0901234567", migrated.Party!.Phone);
        Assert.Equal("an@example.test", migrated.Party.Email);
        var slot = await db.Set<InvitationSlot>().SingleAsync(x => x.Id == place);
        Assert.Equal(participant, slot.LegacyParticipantId);
        Assert.Equal(slot.Id, slot.ParticipantId);
        Assert.Equal(migrated.Party.LeaderGuestId, slot.GuestId);
        var binding = await db.Database.SqlQuery<Guid>($"SELECT \"ParticipantId\" AS \"Value\" FROM inviteme.guest_check_ins WHERE \"Id\"={checkIn}").SingleAsync();
        Assert.Equal(place, binding);
        Assert.Equal(1, await db.Set<Guest>().CountAsync());
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM information_schema.columns WHERE table_schema='inviteme' AND table_name='reception_invitations' AND column_name='ExpectedPeople'").SingleAsync());
    });

    [PostgreSqlFact]
    public Task SharedIdentityAnonymousSlotsMixedRepliesAndPartyTokenIsolation() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "four-table-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "four-table-business");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 100 }));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 100 }));
        var guestPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/guests";
        using var request = new HttpRequestMessage(HttpMethod.Post, guestPath)
        { Content = JsonContent.Create(new CreatePlanningGuest("An", ExpectedPeople: 3)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == created.Id);
        Assert.Equal(3, invitation.ExpectedPeople);
        Assert.Equal(1, await db.Set<Guest>().CountAsync(g => g.PartyId == invitation.PartyId));
        using var brideRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("An", ExpectedPeople: 3)) };
        brideRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var brideCreated = await Read<PlanningGuestDto>(await owner.SendAsync(brideRequest));
        var brideInvitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == brideCreated.Id);

        // Under A+ Sprint 3, pre-migration shared multi-reception links map two reception-scoped Party rows via LegacyPartyInvitationLink.
        var party = await db.Set<Party>().SingleAsync(p => p.Id == invitation.PartyId);
        var brideParty = await db.Set<Party>().SingleAsync(p => p.Id == brideInvitation.PartyId);
        var legacyToken = new string('c', 64);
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
                ReceptionInvitationId = brideInvitation.Id,
                LocalPartyId = brideParty.Id,
                GuestIdMapJson = $$"""{"{{party.LeaderGuestId}}":"{{brideParty.LeaderGuestId}}"}"""
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        foreach (var reception in new[] { groom, bride })
            await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{reception.Id}/rsvp-window",
                new { expectedVersion = reception.Version, opensAt = DateTimeOffset.UtcNow.AddMinutes(-1), locked = false }));
        using var guest = factory.CreateClient();
        var tokenPath = $"/api/rsvp/{legacyToken}";
        var hub = await Read<RsvpHubDto>(await guest.GetAsync(tokenPath + "/hub"));
        Assert.Equal(2, hub.Receptions.Count);
        var nhiRequest = new CreateRsvpMember(Guid.NewGuid(), "Nhi");
        var nhi = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(tokenPath + "/members", nhiRequest));
        var retry = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(tokenPath + "/members", nhiRequest));
        Assert.Equal(nhi.Id, retry.Id);
        var linh = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(tokenPath + "/members", new CreateRsvpMember(Guid.NewGuid(), "Linh")));
        var mai = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(tokenPath + "/members", new CreateRsvpMember(Guid.NewGuid(), "Mai")));
        foreach (var reception in hub.Receptions)
        {
            var isGroom = reception.ReceptionId == groom.Id;
            var reply = new SubmitRsvp(0, "ATTENDING", 2, Attendees:
            [new(null, "An", isGroom ? "DECLINED" : "ATTENDING", hub.LeaderGuestId),
             new(null, "Nhi", isGroom ? "ATTENDING" : "MAYBE", nhi.Id),
             new(null, isGroom ? "Linh" : "Mai", "ATTENDING", isGroom ? linh.Id : mai.Id)]);
            var response = await Read<RsvpDto>(await guest.PostAsJsonAsync(tokenPath + $"/receptions/{reception.ReceptionInvitationId}", reply));
            Assert.Equal(3, response.Places.Count);
            Assert.Equal(isGroom ? "ATTENDING" : "MAYBE", response.Participants.Single(p => p.GuestId == nhi.Id).AttendanceStatus);
        }
        Assert.Equal(4, await db.Set<Guest>().CountAsync(g => g.PartyId == party.Id));
        var nhiIds = await db.Set<Guest>().Where(g => g.WeddingId == wedding.Id && g.FullName == "Nhi").Select(g => g.Id).ToArrayAsync();
        Assert.Equal(2, await db.Set<InvitationSlot>().CountAsync(s => s.GuestId != null && nhiIds.Contains(s.GuestId.Value)));
        Assert.Equal(6, await db.Set<InvitationSlot>().CountAsync(s => s.PartyId == party.Id || s.PartyId == brideParty.Id));
        // Replacing an occupant keeps the stable slot/seat, but records a changed identity even at equal headcount.
        var occupied = await db.Set<InvitationSlot>().AsNoTracking().SingleAsync(s => s.GuestId == linh.Id && s.ReceptionId == groom.Id);
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Family table", Capacity = 10 };
        db.Add(table); db.Entry(table).Property("ReceptionId").CurrentValue = groom.Id;
        db.Add(new SeatAssignment { PlaceId = occupied.Id, TableId = table.Id, SeatNumber = 1 });
        await db.SaveChangesAsync();
        var refreshedHub = await Read<RsvpHubDto>(await guest.GetAsync(tokenPath + "/hub"));
        var groomReply = refreshedHub.Receptions.Single(r => r.ReceptionId == groom.Id).Rsvp;
        var replaced = await Read<RsvpDto>(await guest.PutAsJsonAsync(tokenPath + $"/receptions/{groomReply.GuestId}",
            new SubmitRsvp(groomReply.Version, "ATTENDING", 2, Attendees:
            [new(groomReply.Participants.Single(p => p.GuestId == hub.LeaderGuestId).Id, "An", "DECLINED", hub.LeaderGuestId),
             new(groomReply.Participants.Single(p => p.GuestId == nhi.Id).Id, "Nhi", "ATTENDING", nhi.Id),
             new(occupied.Id, "Mai", "ATTENDING", mai.Id)])));
        Assert.Equal(occupied.Id, replaced.Participants.Single(p => p.GuestId == mai.Id).Id);
        Assert.Equal(table.Id, (await db.Set<SeatAssignment>().AsNoTracking().SingleAsync(a => a.PlaceId == occupied.Id)).TableId);
        Assert.DoesNotContain(replaced.Participants, p => p.GuestId == linh.Id);
        Assert.True(await db.Set<Guest>().AnyAsync(g => g.Id == linh.Id));
        var history = await db.Set<RsvpResponseHistory>().Select(h => h.NewSnapshot).ToListAsync();
        Assert.Contains(history, snapshot => snapshot != null && snapshot.Contains(mai.Id.ToString()));
        Assert.Equal(6, await db.Set<InvitationSlot>().CountAsync(s => s.PartyId == party.Id || s.PartyId == brideParty.Id));
        // Two people may have the same name; adding a known member does not allocate more seats.
        var extra = await Read<PartyMemberDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{party.Id}/members",
            new CreatePartyMember(Guid.NewGuid(), "Nhi")));
        Assert.NotEqual(nhi.Id, extra.Id);
        Assert.Equal(2, await db.Set<Guest>().CountAsync(g => g.PartyId == party.Id && g.FullName == "Nhi"));
        Assert.Equal(6, await db.Set<InvitationSlot>().CountAsync(s => s.PartyId == party.Id || s.PartyId == brideParty.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await guest.PostAsJsonAsync(tokenPath + $"/receptions/{Guid.NewGuid()}",
            new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);
        // Database constraints protect the model even when an application guard is bypassed.
        var invalidScope = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE inviteme.invitation_slots SET \"ReceptionId\"={Guid.NewGuid()} WHERE \"Id\"={occupied.Id}"));
        Assert.Equal("23503", invalidScope.SqlState);
        var duplicatePerson = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE inviteme.invitation_slots SET \"PersonGuestId\"={nhi.Id} WHERE \"Id\"={occupied.Id}"));
        Assert.Equal("23505", duplicatePerson.SqlState);
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

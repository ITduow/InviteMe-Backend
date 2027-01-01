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
            new PlanningImport([new PlanningRow(2, "An", ExpectedPeople: 4).Named()]))).StatusCode);

        string ScopedImportPath(Guid recId) => $"/api/weddings/{wedding.Id}/receptions/{recId}/guest-planning/imports";
        async Task<HttpResponseMessage> Commit(Guid recId, PlanningImport input, Guid key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ScopedImportPath(recId)) { Content = JsonContent.Create(input) };
            request.Headers.Add("Idempotency-Key", key.ToString());
            return await owner.SendAsync(request);
        }

        var first = new PlanningImport([new PlanningRow(2, "An", ExpectedPeople: 4).Named()], Decisions: [new(2, "CREATE_SEPARATE")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(groom.Id) + "/check", first));
        var firstImported = await Read<PlanningImportResult>(await Commit(groom.Id, first with { PreviewToken = preview.PreviewToken }, Guid.NewGuid()));
        var groomInvId = Assert.Single(firstImported.Items).GuestId;

        // Under A+ Sprint 5, ALLOCATE_EXISTING is retired in favor of independent per-reception parties.
        var retiredAllocate = new PlanningImport([new PlanningRow(2, "An", ExpectedPeople: 2).Named()], Decisions: [new(2, "ALLOCATE_EXISTING", groomInvId)]);
        var retiredPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(bride.Id) + "/check", retiredAllocate));
        Assert.Contains(retiredPreview.Errors, e => e.Code == "IMPORT_ACTION_NOT_SUPPORTED");

        var second = new PlanningImport([new PlanningRow(2, "An", ExpectedPeople: 2).Named()], Decisions: [new(2, "CREATE_SEPARATE")]);
        preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(bride.Id) + "/check", second));
        var key = Guid.NewGuid();
        second = second with { PreviewToken = preview.PreviewToken };
        var result = await Read<PlanningImportResult>(await Commit(bride.Id, second, key));
        var retry = await Read<PlanningImportResult>(await Commit(bride.Id, second, key));
        Assert.Equal(result.ImportId, retry.ImportId);
        Assert.Equal(2, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(p => p.WeddingId == wedding.Id));
        Assert.Equal(6, await db.Set<Guest>().CountAsync(p => p.WeddingId == wedding.Id));

        // Atomic capacity enforcement on bride (maxCapacity = 3, already 2 allocated): adding 2 more rolls back cleanly.
        var mixed = new PlanningImport([new PlanningRow(2, "An", ExpectedPeople: 3).Named(), new PlanningRow(3, "Binh", ExpectedPeople: 2).Named()],
            Decisions: [new(2, "SKIP"), new(3, "CREATE_SEPARATE")]);
        preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(ScopedImportPath(bride.Id) + "/check", mixed));
        var rejected = await Commit(bride.Id, mixed with { PreviewToken = preview.PreviewToken }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Contains("RECEPTION_CAPACITY_EXCEEDED", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(6, await db.Set<Guest>().CountAsync(p => p.WeddingId == wedding.Id));

        // A companion can hold the sole active slot on a reception without the leader occupying a slot.
        var ceremony = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Ceremony", maxCapacity = 2 }));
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
            new ToggleMemberReception(ceremonyRow.Members.First().Key, ceremony.Id, false)));
        await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(memberPath + "/member-reception",
            new ToggleMemberReception(companion.Id.ToString(), ceremony.Id, true, "PENDING")));
        var companionOnly = await db.Set<Guest>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(p => p.WeddingId == wedding.Id && p.ReceptionInvitationId == ceremonyGuest.Id && p.ArchivedAt == null);
        Assert.Equal(companion.Id, companionOnly.Id);
        Assert.Equal("PENDING", companionOnly.AttendanceStatus);
    });

    [PostgreSqlFact]
    public Task SeatedPersonWhoHasArrivedCannotBeReplacedByAnotherName() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "anonymous-slots-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "anonymous-slots");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("An", ExpectedPeople: 4).Named()) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        var invitation = await db.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(g => g.Id == created.Id);
        var slots = await db.Set<Guest>().AsNoTracking().Where(s => s.ReceptionInvitationId == invitation.Id).OrderBy(s => s.InvitationOrder).ToArrayAsync();
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Anonymous seats", Capacity = 4 };
        db.Add(table);
        for (var i = 0; i < slots.Length; i++) db.Add(new SeatAssignment { TableId = table.Id, GuestId = slots[i].Id, SeatNumber = i + 1 });
        await db.SaveChangesAsync();
        using var guest = factory.CreateHttpsClient();
        var path = $"/api/rsvp/{invitation.InvitationToken}";
        var confirmed = await Read<RsvpDto>(await guest.PostAsJsonAsync(path, new SubmitRsvp(0, "ATTENDING", 4)));
        Assert.Equal(4, confirmed.PartySize);
        Assert.Equal(4, slots.Length);
        Assert.Equal(0, invitation.AdditionalGuestAllowance);
        db.Add(new GuestCheckIn { Id = Guid.NewGuid(), WeddingId = wedding.Id, GuestId = slots[1].Id,
            CheckedInAt = DateTimeOffset.UtcNow, CheckedInBy = wedding.OwnerUserId, Kind = "INVITED" });
        await db.SaveChangesAsync();
        var mai = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(path + "/members", new CreateRsvpMember(Guid.NewGuid(), "Mai")));
        var people = confirmed.Participants.Select(p => new RsvpAttendee(p.Id, null, "ATTENDING",
            p.Id == slots[1].Id ? mai.Id : p.GuestId)).ToArray();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await guest.PutAsJsonAsync(path,
            new SubmitRsvp(confirmed.Version, "ATTENDING", 4, Attendees: people))).StatusCode);
        Assert.Equal("ATTENDING", (await db.Set<Guest>().AsNoTracking().SingleAsync(s => s.Id == slots[1].Id)).AttendanceStatus);
        Assert.Equal(4, await db.Set<SeatAssignment>().CountAsync(a => a.TableId == table.Id));
    });

    [PostgreSqlFact]
    public Task PopulatedUpgradeArchivesOldSlotIdsAndMovesCheckInToGuestId() => SchemaV2MigrationTests.InDatabase(async db =>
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
        var migrated = await db.Set<ReceptionInvitation>().Include(x => x.Members).SingleAsync(x => x.Id == invitation);
        Assert.Equal(1, migrated.NamedGuestCount);
        Assert.Equal(4, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM inviteme.archived_invitation_slots WHERE \"InvitationId\" = {invitation}").SingleAsync());
        var person = await db.Set<Guest>().SingleAsync();
        Assert.Equal("0901234567", person.Phone);
        Assert.Equal("an@example.test", person.Email);
        Assert.Equal(invitation, person.ReceptionInvitationId);
        var archivedId = await db.Database.SqlQuery<Guid>($"SELECT \"LegacyParticipantId\" AS \"Value\" FROM inviteme.archived_invitation_slots WHERE \"Id\"={place}").SingleAsync();
        Assert.Equal(participant, archivedId);
        var binding = await db.Database.SqlQuery<Guid>($"SELECT \"GuestId\" AS \"Value\" FROM inviteme.guest_check_ins WHERE \"Id\"={checkIn}").SingleAsync();
        Assert.Equal(person.Id, binding);
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM information_schema.columns WHERE table_schema='inviteme' AND table_name='seat_assignments' AND column_name IN ('PlaceId','PersonGuestId')").SingleAsync());
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM information_schema.columns WHERE table_schema='inviteme' AND table_name='guest_check_ins' AND column_name IN ('PlaceId','ParticipantId','PersonGuestId','legacy_place_id','legacy_participant_id')").SingleAsync());
        Assert.Equal(1, await db.Set<Guest>().CountAsync());
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::integer AS \"Value\" FROM information_schema.columns WHERE table_schema='inviteme' AND table_name='reception_invitations' AND column_name='ExpectedPeople'").SingleAsync());
    });

    [PostgreSqlFact]
    public Task SeparatePartiesMixedRepliesAndTokenIsolation() => SchemaV2MigrationTests.InDatabase(async db =>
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
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).SingleAsync(x => x.Id == created.Id);
        Assert.Equal((1, 2), (invitation.NamedGuestCount, invitation.AdditionalGuestAllowance));
        Assert.Equal(1, await db.Set<Guest>().CountAsync(g => g.ReceptionInvitationId == invitation.Id));
        using var brideRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("An", ExpectedPeople: 3)) };
        brideRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var brideCreated = await Read<PlanningGuestDto>(await owner.SendAsync(brideRequest));
        var brideInvitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == brideCreated.Id);

        var party = invitation;
        var brideParty = brideInvitation;
        var groomToken = invitation.InvitationToken!;
        var brideToken = brideInvitation.InvitationToken!;

        foreach (var reception in new[] { groom, bride })
            await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{reception.Id}/rsvp-window",
                new { expectedVersion = reception.Version, opensAt = DateTimeOffset.UtcNow.AddMinutes(-1), locked = false }));
        using var guest = factory.CreateClient();
        var groomTokenPath = $"/api/rsvp/{groomToken}";
        var brideTokenPath = $"/api/rsvp/{brideToken}";
        var groomHub = await Read<RsvpHubDto>(await guest.GetAsync(groomTokenPath + "/hub"));
        var brideHub = await Read<RsvpHubDto>(await guest.GetAsync(brideTokenPath + "/hub"));
        Assert.Single(groomHub.Receptions);
        Assert.Single(brideHub.Receptions);

        var nhiRequest = new CreateRsvpMember(Guid.NewGuid(), "Nhi");
        var nhi = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(groomTokenPath + "/members", nhiRequest));
        var retry = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(groomTokenPath + "/members", nhiRequest));
        Assert.Equal(nhi.Id, retry.Id);
        var linh = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(groomTokenPath + "/members", new CreateRsvpMember(Guid.NewGuid(), "Linh")));
        var mai = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(groomTokenPath + "/members", new CreateRsvpMember(Guid.NewGuid(), "Mai")));

        var brideNhi = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(brideTokenPath + "/members", new CreateRsvpMember(Guid.NewGuid(), "Nhi")));
        var brideMai = await Read<RsvpMemberDto>(await guest.PostAsJsonAsync(brideTokenPath + "/members", new CreateRsvpMember(Guid.NewGuid(), "Mai")));

        var groomReplyInit = new SubmitRsvp(0, "ATTENDING", 2, Attendees:
        [new(null, "An", "DECLINED", groomHub.KnownCompanions.Single(m=>m.FullName=="An").GuestId),
         new(null, "Nhi", "ATTENDING", nhi.Id),
         new(null, "Linh", "ATTENDING", linh.Id)]);
        var groomResponse = await Read<RsvpDto>(await guest.PostAsJsonAsync(groomTokenPath + $"/receptions/{invitation.Id}", groomReplyInit));
        Assert.Equal(3, groomResponse.Places.Count); // Mai was typed but not answered for: not a guest yet
        Assert.Equal("ATTENDING", groomResponse.Participants.Single(p => p.GuestId == nhi.Id).AttendanceStatus);

        var brideReplyInit = new SubmitRsvp(0, "ATTENDING", 2, Attendees:
        [new(null, "An", "ATTENDING", brideHub.KnownCompanions.Single(m=>m.FullName=="An").GuestId),
         new(null, "Nhi", "MAYBE", brideNhi.Id),
         new(null, "Mai", "ATTENDING", brideMai.Id)]);
        var brideResponse = await Read<RsvpDto>(await guest.PostAsJsonAsync(brideTokenPath + $"/receptions/{brideInvitation.Id}", brideReplyInit));
        Assert.Equal(3, brideResponse.Places.Count);
        Assert.Equal("MAYBE", brideResponse.Participants.Single(p => p.GuestId == brideNhi.Id).AttendanceStatus);

        Assert.Equal(3, await db.Set<Guest>().CountAsync(g => g.ReceptionInvitationId == party.Id));
        var nhiIds = await db.Set<Guest>().Where(g => g.WeddingId == wedding.Id && g.FullName == "Nhi").Select(g => g.Id).ToArrayAsync();
        Assert.Equal(2, await db.Set<Guest>().CountAsync(s => nhiIds.Contains(s.Id)));
        Assert.Equal(6, await db.Set<Guest>().CountAsync(s => s.ReceptionInvitationId == party.Id || s.ReceptionInvitationId == brideParty.Id));
        // Another person cannot take over a seat: the seat stays with the person who declined, the newcomer waits for the hosts.
        var occupied = await db.Set<Guest>().AsNoTracking().SingleAsync(s => s.Id == linh.Id);
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Family table", Capacity = 10 };
        db.Add(table); db.Entry(table).Property("ReceptionId").CurrentValue = groom.Id;
        db.Add(new SeatAssignment { GuestId = occupied.Id, TableId = table.Id, SeatNumber = 1 });
        await db.SaveChangesAsync();
        var refreshedHub = await Read<RsvpHubDto>(await guest.GetAsync(groomTokenPath + "/hub"));
        var groomReply = refreshedHub.Receptions.Single(r => r.ReceptionId == groom.Id).Rsvp;
        Guid An() => groomReply.Participants.Single(p => p.FullName == "An").Id;
        var swap = await guest.PutAsJsonAsync(groomTokenPath + $"/receptions/{groomReply.GuestId}",
            new SubmitRsvp(groomReply.Version, "ATTENDING", 2, Attendees:
            [new(An(), null, "DECLINED"), new(nhi.Id, null, "ATTENDING"), new(occupied.Id, null, "DECLINED"), new(null, null, "ATTENDING", mai.Id)]));
        // The two places the hosts allowed are used, so Mai waits for them and is not a guest until they accept.
        Assert.Equal(HttpStatusCode.Accepted, swap.StatusCode);
        Assert.False(await db.Set<Guest>().AnyAsync(g => g.Id == mai.Id));
        var requests = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/rsvps/requests";
        var waiting = Assert.Single((await owner.GetFromJsonAsync<InviteMe.Application.Common.Models.PagedResult<RsvpRequestDto>>(requests))!.Items);
        Assert.Contains(waiting.Change.Attendees!, a => a.GuestId == mai.Id && a.FullName == "Mai");
        Assert.True((await owner.PostAsync($"{requests}/{waiting.Id}/approve", null)).IsSuccessStatusCode);
        var replaced = (await Read<RsvpHubDto>(await guest.GetAsync(groomTokenPath + "/hub"))).Receptions.Single(r => r.ReceptionId == groom.Id).Rsvp;
        Assert.Equal("ATTENDING", replaced.Participants.Single(p => p.Id == mai.Id).AttendanceStatus);
        Assert.Equal("DECLINED", replaced.Participants.Single(p => p.Id == linh.Id).AttendanceStatus);
        Assert.Equal(linh.Id, (await db.Set<SeatAssignment>().AsNoTracking().SingleAsync(a => a.TableId == table.Id)).GuestId);
        var history = await db.Set<RsvpResponseHistory>().Select(h => h.NewSnapshot).ToListAsync();
        Assert.Contains(history, snapshot => snapshot != null && snapshot.Contains(mai.Id.ToString()));
        Assert.Equal(7, await db.Set<Guest>().CountAsync(s => s.ReceptionInvitationId == party.Id || s.ReceptionInvitationId == brideParty.Id));
        // Two people may have the same name; each is a separate guest.
        var extra = await Read<PartyMemberDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{party.Id}/members",
            new CreatePartyMember(Guid.NewGuid(), "Nhi")));
        Assert.NotEqual(nhi.Id, extra.Id);
        Assert.Equal(2, await db.Set<Guest>().CountAsync(g => g.ReceptionInvitationId == party.Id && g.FullName == "Nhi"));
        Assert.Equal(8, await db.Set<Guest>().CountAsync(s => s.ReceptionInvitationId == party.Id || s.ReceptionInvitationId == brideParty.Id));
        Assert.Equal(HttpStatusCode.NotFound, (await guest.PostAsJsonAsync(groomTokenPath + $"/receptions/{Guid.NewGuid()}",
            new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);
        // Database constraints protect the model even when an application guard is bypassed.
        var invalidScope = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE inviteme.guests SET \"ReceptionInvitationId\"={Guid.NewGuid()} WHERE \"Id\"={occupied.Id}"));
        Assert.Equal("23503", invalidScope.SqlState);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GuestInvitationScopeTrigger_BlocksCrossWeddingAndCrossReceptionMoves() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "scope-trigger-owner");
        var weddingA = await CoHostPermissionTests.CreateWedding(db, owner, "scope-trigger-a");
        var weddingB = await CoHostPermissionTests.CreateWedding(db, owner, "scope-trigger-b");
        var recA1 = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingA.Id}/receptions", new { name = "Tiệc A1", maxCapacity = 20 }));
        var recA2 = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingA.Id}/receptions", new { name = "Tiệc A2", maxCapacity = 20 }));
        var recB1 = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingB.Id}/receptions", new { name = "Tiệc B1", maxCapacity = 20 }));

        async Task<Guid> AddInvitation(Guid wId, Guid rId, string name)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wId}/receptions/{rId}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest(name, ExpectedPeople: 1)) };
            req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return (await Read<PlanningGuestDto>(await owner.SendAsync(req))).Id;
        }

        var invA1 = await AddInvitation(weddingA.Id, recA1.Id, "Khách A1");
        var invA2 = await AddInvitation(weddingA.Id, recA2.Id, "Khách A2");
        var invB1 = await AddInvitation(weddingB.Id, recB1.Id, "Khách B1");
        var guestA1 = await db.Set<Guest>().AsNoTracking().SingleAsync(g => g.ReceptionInvitationId == invA1);

        // 1. Cross-wedding INSERT must be rejected by trigger (23514) / composite FK.
        var crossWeddingInsert = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inviteme.guests ("Id", "WeddingId", "ReceptionInvitationId", "FullName", "Side", "Group", "AttendanceStatus", "InvitationOrder", "Version")
                VALUES ({Guid.NewGuid()}, {weddingA.Id}, {invB1}, 'Cross Wedding', 'UNSPECIFIED', 'OTHER', 'PENDING', 1, 1)
                """));
        Assert.Contains(crossWeddingInsert.SqlState, new[] { "23514", "23503" });

        // 2. Cross-reception move within the same wedding must be rejected by trigger (ck_guest_reception_scope, 23514).
        var crossReceptionMove = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE inviteme.guests SET "ReceptionInvitationId" = {invA2} WHERE "Id" = {guestA1.Id}
                """));
        Assert.Equal("23514", crossReceptionMove.SqlState);
        Assert.Equal("ck_guest_reception_scope", crossReceptionMove.ConstraintName);

        // 3. Changing ReceptionInvitation.WeddingId while guests are attached must be rejected (23514 / 23503).
        var changeWedding = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE inviteme.reception_invitations SET "WeddingId" = {weddingB.Id} WHERE "Id" = {invA1}
                """));
        Assert.Contains(changeWedding.SqlState, new[] { "23514", "23503" });

        // 4. Same-wedding, same-reception move IS allowed.
        var invA1Sibling = await AddInvitation(weddingA.Id, recA1.Id, "Khách A1 khác");
        var moved = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE inviteme.guests SET "ReceptionInvitationId" = {invA1Sibling} WHERE "Id" = {guestA1.Id}
            """);
        Assert.Equal(1, moved);
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

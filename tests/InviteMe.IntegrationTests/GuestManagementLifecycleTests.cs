using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class GuestManagementLifecycleTests
{
    [PostgreSqlFact]
    public Task ManualGuestFlowsAllowTwelvePlacesPerReceptionAndCanReuseReservedPlaces() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "manual-party-limit");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "manual-party-limit");
        var root = $"/api/weddings/{wedding.Id}";
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception("Tiệc nhà trai", MaxCapacity: 50)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception("Tiệc nhà gái", MaxCapacity: 50)));
        var planning = root + "/guest-planning";
        async Task<HttpResponseMessage> Create(string path, CreatePlanningGuest input)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(input) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await owner.SendAsync(request);
        }

        var scopedPath = root + $"/receptions/{groom.Id}/guest-planning/guests";
        var scoped = await Read<PlanningGuestDto>(await Create(scopedPath, new("Scoped leader", ExpectedPeople: 12)));
        Assert.Equal(1, scoped.ExpectedPeople); // eleven more places without a name
        Assert.Equal(HttpStatusCode.BadRequest, (await Create(scopedPath, new("Too many", ExpectedPeople: 13))).StatusCode);
        var scopedParty = planning + $"/wedding-guests/{scoped.PartyId}";
        var member = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(scopedParty + "/members", new CreatePartyMember(Guid.NewGuid(), "Uses a reserved slot")));
        var reused = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(scopedParty + "/member-reception", new ToggleMemberReception(member.Id.ToString(), groom.Id, true, "PENDING")));
        Assert.Equal(12, reused.TotalSlots);
        Assert.Equal(10, reused.Receptions.Single(r => r.ReceptionId == groom.Id).AdditionalGuestAllowance);

        var guestsUrl = root + $"/receptions/{groom.Id}/guest-planning/wedding-guests";
        var summary = (await Read<WeddingGuestListPage>(await owner.GetAsync(guestsUrl))).Summary;
        Assert.Equal((2, 2, 2), (summary.TotalSlots, summary.NamedGuests, summary.PendingCount));
        // Simulate a partially answered group for the dashboard query.
        var memberPlace = db.Set<Guest>().IgnoreQueryFilters().Where(s => s.Id == member.Id);
        await memberPlace.ExecuteUpdateAsync(set => set.SetProperty(s => s.AttendanceStatus, "ATTENDING"));
        var pending = await Read<WeddingGuestListPage>(await owner.GetAsync(guestsUrl + "?status=PENDING"));
        Assert.Equal(scoped.PartyId, Assert.Single(pending.Items).Id);
        Assert.Equal((1, 1), (pending.Summary.AttendingCount, pending.Summary.PendingCount));
        Assert.Equal(2, pending.Summary.TotalSlots);
        await memberPlace.ExecuteUpdateAsync(set => set.SetProperty(s => s.AttendanceStatus, "PENDING"));

        var names = Enumerable.Range(1, 11).Select(i => $"Companion {i}").ToArray();
        var indexes = Enumerable.Range(0, 11).ToArray();
        // Under InviteMe A+, a single Party cannot span multiple receptions.
        var crossDraft = new ManualGuestInvitations(names, [new(groom.Id, indexes, 0), new(bride.Id, [], 11)]);
        await Problem("CROSS_RECEPTION_PARTY_FORBIDDEN", await Create(planning + "/guests", new("Cross leader", Invitations: crossDraft)));

        var draft = new ManualGuestInvitations(names, [new(bride.Id, indexes, 0)]);
        var created = await Read<PlanningGuestDto>(await Create(planning + "/guests", new("Wedding leader", Invitations: draft)));
        var invalid = draft with { Receptions = [new(bride.Id, indexes, 1)] };
        Assert.Equal(HttpStatusCode.BadRequest, (await Create(planning + "/guests", new("Invalid draft", Invitations: invalid))).StatusCode);
        var partyPath = planning + $"/wedding-guests/{created.PartyId}";
        var row = (await owner.GetFromJsonAsync<WeddingGuestRowDto>(partyPath))!;
        Assert.Equal(12, row.TotalSlots);
        Assert.Equal(12, row.Receptions.Single(r => r.ReceptionId == bride.Id).ExpectedPeople);

        await Problem("PARTY_SIZE_LIMIT", await owner.PutAsJsonAsync(partyPath + "/receptions",
            new SetWeddingGuestReceptions([new(bride.Id, 13)], row.Version)));
        await Problem("PARTY_SIZE_LIMIT", await owner.PostAsJsonAsync(partyPath + "/members", new CreatePartyMember(Guid.NewGuid(), "Member 13")));
        var latest = (await owner.GetFromJsonAsync<WeddingGuestRowDto>(partyPath))!;
        Assert.Equal(12, latest.Members.Count);
        Assert.Equal(12, latest.TotalSlots);
    });

    [PostgreSqlFact]
    public Task ManualAvailabilitySharesBothLimitsAndRevalidatesConcurrentSaves() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "manual-capacity-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "manual-capacity");
        wedding.UpdateSetup(wedding.Title, wedding.Slug, 7, null);
        await db.SaveChangesAsync();
        await PlanApiTests.UseBasicPlan(db, wedding.Id);
        var basic = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Basic);
        basic.Update(basic.Name, basic.Price, (PlanLimits.Parse(basic.LimitsJson) with { GuestPlaces = 6 }).ToJson(), basic.Status);
        await db.SaveChangesAsync();
        var path = $"/api/weddings/{wedding.Id}";
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(path + "/receptions", new CreateReception("Tiệc nhà trai", MaxCapacity: 4)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(path + "/receptions", new CreateReception("Tiệc nhà gái", MaxCapacity: 3)));
        var root = path + "/guest-planning";
        async Task<HttpResponseMessage> Save(string name, ManualReceptionInvitation[] receptions, Guid key, string[]? companions = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(name, Invitations: new(companions ?? [], receptions)))
            };
            request.Headers.Add("Idempotency-Key", key.ToString());
            return await owner.SendAsync(request);
        }

        var initial = (await owner.GetFromJsonAsync<ManualGuestCapacityDto>(root + "/manual-capacity"))!;
        Assert.Equal((7, 6, 4, 3), (initial.WeddingRemaining, initial.PlanRemaining, initial.ReceptionRemaining[groom.Id], initial.ReceptionRemaining[bride.Id]));
        var firstKey = Guid.NewGuid();
        var first = new ManualReceptionInvitation[] { new(groom.Id, [0, 1, 2], 0) };
        var created = await Read<PlanningGuestDto>(await Save("Leader", first, firstKey, ["Named companion", "Second companion", "Third companion"]));
        var replayed = await Read<PlanningGuestDto>(await Save("Leader", first, firstKey, ["Named companion", "Second companion", "Third companion"]));
        Assert.Equal(created.Id, replayed.Id);
        var party = (await owner.GetFromJsonAsync<WeddingGuestRowDto>(root + $"/wedding-guests/{created.PartyId}"))!;
        Assert.Equal(4, party.TotalSlots);
        Assert.Contains(party.Members, member => member.FullName == "Named companion" && member.StatusByReception.ContainsKey(groom.Id));
        var updated = (await owner.GetFromJsonAsync<ManualGuestCapacityDto>(root + "/manual-capacity"))!;
        Assert.Equal((3, 2, 0, 3), (updated.WeddingRemaining, updated.PlanRemaining, updated.ReceptionRemaining[groom.Id], updated.ReceptionRemaining[bride.Id]));
        var scoped = (await owner.GetFromJsonAsync<ManualGuestCapacityDto>(path + $"/receptions/{bride.Id}/guest-planning/manual-capacity"))!;
        Assert.Equal((3, 2), (scoped.WeddingRemaining, scoped.PlanRemaining));
        Assert.Equal((bride.Id, 3), (Assert.Single(scoped.ReceptionRemaining).Key, scoped.ReceptionRemaining[bride.Id]));

        var rejected = new ManualReceptionInvitation[] { new(bride.Id, [0, 1], 0) };
        var quota = await Save("Over plan", rejected, Guid.NewGuid(), ["Companion one", "Companion two"]);
        Assert.Equal(HttpStatusCode.Forbidden, quota.StatusCode);
        Assert.Contains("PLAN_LIMIT_REACHED", await quota.Content.ReadAsStringAsync());
        wedding.UpdateSetup(wedding.Title, wedding.Slug, 6, null);
        basic.Update(basic.Name, basic.Price, (PlanLimits.Parse(basic.LimitsJson) with { GuestPlaces = 7 }).ToJson(), basic.Status);
        await db.SaveChangesAsync();
        var capacity = await Save("Over wedding capacity", rejected, Guid.NewGuid(), ["Companion one", "Companion two"]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, capacity.StatusCode);
        Assert.Contains("weddingCapacity", await capacity.Content.ReadAsStringAsync());

        await Read<ReceptionDto>(await owner.PutAsJsonAsync(path + $"/receptions/{groom.Id}",
            new UpdateReception(groom.Version, groom.Name, groom.StartsAt, groom.EndsAt, groom.Timezone, null, null, null, 5)));
        // Under InviteMe A+, two independent single-reception parties race for the remaining 2 wedding capacity places (1 on groom + 2 on bride = 3 > 2).
        var contenderGroom = new ManualReceptionInvitation[] { new(groom.Id, [], 0) };
        var contenderBride = new ManualReceptionInvitation[] { new(bride.Id, [0], 0) };
        var race = await Task.WhenAll(Save("Concurrent A", contenderGroom, Guid.NewGuid()), Save("Concurrent B", contenderBride, Guid.NewGuid(), ["Companion B"]));
        var winner = await Read<PlanningGuestDto>(Assert.Single(race, response => response.StatusCode == HttpStatusCode.Created));
        Assert.Single(race, response => response.StatusCode == HttpStatusCode.UnprocessableEntity);
        Assert.Equal(2, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(p => p.WeddingId == wedding.Id));
        var winnerParty = (await owner.GetFromJsonAsync<WeddingGuestRowDto>(root + $"/wedding-guests/{winner.PartyId}"))!;
        Assert.Contains(winnerParty.TotalSlots, new[] { 1, 2 });
        Assert.Equal(1, winnerParty.Receptions.Count(r => r.ReceptionInvitationId is not null));
    });

    [PostgreSqlFact]
    public Task PartyDrawerCanIncreaseOneSlotToTwoAndHonorsTheMemberLimit() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "party-slot-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "party-slot-limit");
        var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai", MaxCapacity: 2)));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{reception.Id}/guest-planning/guests")
        {
            Content = JsonContent.Create(new CreatePlanningGuest("Party leader", ExpectedPeople: 1))
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == created.Id);
        var root = $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{invitation.Id}";
        var row = await Read<WeddingGuestRowDto>(await owner.GetAsync(root));
        var slots = new SetWeddingGuestReceptions([new(reception.Id, 2)], row.Version,
            row.Receptions.ToDictionary(r => r.ReceptionId, r => r.Version));
        var updated = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/receptions", slots));
        Assert.Equal(2, updated.TotalSlots);
        var conflict = await owner.PutAsJsonAsync(root + "/receptions", slots);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("GUEST_VERSION_CONFLICT", await conflict.Content.ReadAsStringAsync());
        // Capacity counts named people: one is on the list, so two more do not fit in a reception for two.
        using var overfull = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{reception.Id}/guest-planning/guests")
        {
            Content = JsonContent.Create(new CreatePlanningGuest("Other party", ExpectedPeople: 2).Named())
        };
        overfull.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        await Problem("RECEPTION_CAPACITY_EXCEEDED", await owner.SendAsync(overfull));

        db.AddRange(Enumerable.Range(1, 48).Select(i => new Guest
        {
            Id = Guid.NewGuid(), WeddingId = wedding.Id, ReceptionInvitationId = invitation.Id, FullName = $"Member {i}"
        }));
        await db.SaveChangesAsync();
        var lastMember = new CreatePartyMember(Guid.NewGuid(), "Member 50");
        var added = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(root + "/members", lastMember));
        var retried = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(root + "/members", lastMember));
        Assert.Equal(added.Id, retried.Id);
        await Problem("PARTY_MEMBER_LIMIT_REACHED", await owner.PostAsJsonAsync(root + "/members", new CreatePartyMember(Guid.NewGuid(), "Member 51")));
    });

    [PostgreSqlFact]
    public Task GroupMatrixAndEditsFollowPublicationAndEachReceptionLock() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "guest-lifecycle-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "guest-lifecycle");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai", MaxCapacity: 20, DefaultPartySlots: 2, AllowExtraSlotRequests: false)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà gái", MaxCapacity: 20, DefaultPartySlots: 3)));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/guests") { Content = JsonContent.Create(new CreatePlanningGuest("An")) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        Assert.Equal(1, created.ExpectedPeople); // the default of two is one named person and one place left to fill
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == created.Id);
        var root = $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{invitation.Id}";
        async Task<WeddingGuestRowDto> Get() => await Read<WeddingGuestRowDto>(await owner.GetAsync(root));
        var row = await Get();
        Assert.False(row.Published);
        Assert.Equal("NOT_OPEN", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);
        Assert.Single(row.Members);
        Assert.Equal(1, row.Receptions.Single(r => r.ReceptionId == groom.Id).AdditionalGuestAllowance);
        var nhi = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(root + "/members", new CreatePartyMember(Guid.NewGuid(), "Nhi")));
        row = await Get();
        await Problem("CROSS_RECEPTION_PARTY_FORBIDDEN", await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 2), new(bride.Id, 3)], row.Version)));
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 2)], row.Version)));
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, true, "PENDING")));
        Assert.Equal("PENDING", row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception[groom.Id]);
        Assert.False(row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception.ContainsKey(bride.Id));
        var slot = await db.Set<Guest>().IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.Id == nhi.Id);
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Family table", Capacity = 5 };
        db.Add(table); db.Entry(table).Property("ReceptionId").CurrentValue = groom.Id;
        var seat = new SeatAssignment { PlaceId = slot.Id, PersonGuestId = slot.Id, TableId = table.Id, SeatNumber = 1 };
        db.Add(seat);
        await db.SaveChangesAsync();
        // Somebody who has a seat has to leave it before they can be taken off the invitation.
        await Problem("SEATED_PLACE_LOCKED", await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, false)));
        Assert.True(await db.Set<SeatAssignment>().IgnoreQueryFilters().AnyAsync(s => s.PlaceId == slot.Id));
        await db.Set<SeatAssignment>().IgnoreQueryFilters().Where(s => s.PlaceId == slot.Id).ExecuteDeleteAsync();
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, false)));
        Assert.Equal(1, row.TotalSlots); // the place Nhi had filled goes with her
        groom = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{groom.Id}/rsvp-window", new SetReceptionRsvp(groom.Version, DateTimeOffset.UtcNow.AddDays(-2), null, false)));
        row = await Get();
        Assert.True(row.Published);
        Assert.Equal("OPEN", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);
        await Problem("RSVP_OPEN_EDIT_BLOCKED", await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, true, "ATTENDING")));
        await Problem("PARTY_IDENTITY_LOCKED", await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([], row.Version)));
        await Problem("PARTY_NAME_RSVP_OPEN", await owner.PutAsJsonAsync(root, new UpdateParty(row.Version, row.RecipientName, row.Honorific, row.Side, row.Group, row.Phone, row.Email, row.Note, nhi.Id)));
        var stale = row;
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 3)], row.Version)));
        var conflict = await owner.PutAsJsonAsync(root, new UpdateParty(stale.Version, stale.RecipientName, stale.Honorific, stale.Side, stale.Group, stale.Phone, stale.Email, "stale", Guid.Parse(stale.Members.First().Key)));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        // While answers are open only the places left to fill can change, never below the named people.
        await Problem("PARTY_SIZE_LIMIT", await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 0)], row.Version)));
        var lockPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/rsvps/locks";
        Assert.True((await owner.PutAsJsonAsync(lockPath, new LockRsvps(true, [created.Id]))).IsSuccessStatusCode);
        row = await Get();
        Assert.Equal("LOCKED", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, true, "ATTENDING")));
        Assert.Equal(1, row.Receptions.Single(r => r.ReceptionId == groom.Id).ConfirmedPartySize);
        Assert.Equal("ATTENDING", row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception[groom.Id]);
        var beforeRename = await db.Set<RsvpResponse>().AsNoTracking().IgnoreQueryFilters().SingleAsync(r => r.GuestId == created.Id);
        var originalId = Guid.Parse(row.Members.Single(m=>m.Key!=nhi.Id.ToString()).Key);
        var rename = new UpdateParty(row.Version, "Ân", "Anh", row.Side, row.Group, row.Phone, row.Email, row.Note, originalId);
        Assert.True((await owner.PutAsJsonAsync(lockPath, new LockRsvps(false, [created.Id]))).IsSuccessStatusCode);
        await Problem("PARTY_NAME_RSVP_OPEN", await owner.PutAsJsonAsync(root, rename));
        Assert.True((await owner.PutAsJsonAsync(lockPath, new LockRsvps(true, [created.Id]))).IsSuccessStatusCode);
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root, rename));
        Assert.Equal("Anh", row.Members.Single(m => m.Key == originalId.ToString()).Honorific);
        Assert.Equal("Ân", row.Members.Single(m => m.Key == originalId.ToString()).FullName);
        var afterRename = await db.Set<RsvpResponse>().AsNoTracking().IgnoreQueryFilters().SingleAsync(r => r.GuestId == created.Id);
        Assert.Equal((beforeRename.Id, beforeRename.Version, beforeRename.Status, beforeRename.ConfirmedPartySize, beforeRename.ResponsePayload),
            (afterRename.Id, afterRename.Version, afterRename.Status, afterRename.ConfirmedPartySize, afterRename.ResponsePayload));
        await Problem("MEMBER_HAS_SLOTS", await owner.DeleteAsync(root + $"/members/{nhi.Id}?expectedVersion={row.Version}"));
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, false)));
        Assert.Equal(2, row.TotalSlots);
        Assert.Equal(0, row.TotalConfirmed);
        Assert.False(row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception.ContainsKey(groom.Id));
        var page = await Read<WeddingGuestListPage>(await owner.GetAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests?search=Nhi"));
        Assert.Single(page.Items);
        Assert.Equal(2, page.Summary.NamedGuests);
        Assert.DoesNotContain(page.Items.SelectMany(p => p.Members), m => m.Key.StartsWith("SLOT:"));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(root + $"/members/{nhi.Id}?expectedVersion={row.Version}")).StatusCode);
        row = await Get();
        Assert.True(row.Published);
        Assert.DoesNotContain(row.Members, member => member.Key == nhi.Id.ToString());
        Assert.Equal(2, row.TotalSlots);
        Assert.True(await db.Set<Guest>().IgnoreQueryFilters().AnyAsync(g => g.Id == nhi.Id && g.ArchivedAt != null));
        Assert.True(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(r => r.GuestId == created.Id));
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(row.Members.First().Key, groom.Id, false)));
        await db.Set<SeatAssignment>().IgnoreQueryFilters().Where(s => s.PlaceId == slot.Id).ExecuteDeleteAsync();
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 0)], row.Version)));
        var zero = row.Receptions.Single(r => r.ReceptionId == groom.Id);
        Assert.NotNull(zero.ReceptionInvitationId);
        Assert.Equal(0, zero.ExpectedPeople);
        Assert.Equal("LOCKED", zero.Phase);
        var newer = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{groom.Id}", new UpdateReception(groom.Version, groom.Name, null, null, groom.Timezone, null, null, DateTimeOffset.UtcNow.AddHours(-1), 20)));
        await Problem("RSVP_REOPEN_BLOCKED", await owner.PutAsJsonAsync(lockPath, new LockRsvps(false, [created.Id])));
        row = await Get();
        Assert.Equal("EXPIRED", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);

        // Verify CLOSED reception phase on bride's own independent Party.
        using var brideReq = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/guests") { Content = JsonContent.Create(new CreatePlanningGuest("Bride Leader")) };
        brideReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var brideCreated = await Read<PlanningGuestDto>(await owner.SendAsync(brideReq));
        var brideInv = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == brideCreated.Id);
        var brideRoot = $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{brideInv.Id}";
        var linh = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(brideRoot + "/members", new CreatePartyMember(Guid.NewGuid(), "Linh")));
        await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(brideRoot + "/member-reception",
            new ToggleMemberReception(linh.Id.ToString(), bride.Id, true, "PENDING")));
        var past = DateTimeOffset.UtcNow.AddHours(-1);
        await db.Set<WeddingReception>().Where(r => r.Id == bride.Id).ExecuteUpdateAsync(update => update
            .SetProperty(r => r.StartsAt, past.AddHours(-2))
            .SetProperty(r => r.EndsAt, past));
        var brideRow = await Read<WeddingGuestRowDto>(await owner.GetAsync(brideRoot));
        Assert.Equal("CLOSED", brideRow.Receptions.Single(r => r.ReceptionId == bride.Id).Phase);
        var chosen = brideRow.Members.Single(m => m.Key != linh.Id.ToString());
        brideRow = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(brideRoot,
            new UpdateParty(brideRow.Version, chosen.FullName, "Chú", brideRow.Side, brideRow.Group, chosen.Phone, chosen.Email, brideRow.Note, Guid.Parse(chosen.Key))));
        Assert.Equal("Chú", brideRow.Members.Single(m => m.Key == chosen.Key).Honorific);
        Assert.Null(brideRow.Members.Single(m => m.Key == linh.Id.ToString()).Honorific);
        Assert.Null(brideRow.Honorific);
        await Problem("RECEPTION_CLOSED", await owner.PutAsJsonAsync(brideRoot + "/member-reception",
            new ToggleMemberReception(linh.Id.ToString(), bride.Id, false)));
        await Problem("MEMBER_HAS_SLOTS", await owner.DeleteAsync(brideRoot + $"/members/{linh.Id}?expectedVersion={brideRow.Version}"));
    });

    [PostgreSqlFact]
    public Task MixedMembersImportAndFiltersUseTheSamePerson() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "member-details-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "member-details");
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc", MaxCapacity: 50)));
        var path = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}/guest-planning";
        var input = new PlanningImport([new(2, "An", ExpectedPeople: 2, Side: "GROOM", Group: GuestGroupKind.FRIENDS, Note: "University",
            Members: [new(3, "Mai", Side: "BRIDE", Group: GuestGroupKind.COLLEAGUES, Note: "Work")])], Decisions: [new(2, "CREATE_SEPARATE")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(path + "/imports/check", input));
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "/imports") { Content = JsonContent.Create(input with { PreviewToken = preview.PreviewToken }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Single((await Read<PlanningImportResult>(await owner.SendAsync(request))).Items);
        var list = await owner.GetFromJsonAsync<WeddingGuestListPage>(path + "/wedding-guests?side=BRIDE&group=COLLEAGUES");
        var row = Assert.Single(list!.Items);
        Assert.Equal(2, row.Members.Count);
        Assert.Equal("University", row.Members.Single(m => m.FullName == "An").Note);
        Assert.Equal("Work", row.Members.Single(m => m.FullName == "Mai").Note);
        Assert.Null(row.PartyName);
        var labelPath = path + $"/wedding-guests/{row.Id}/name";
        var named = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(labelPath,
            new RenameParty(row.Version, "  Gia đình   mẫu  ")));
        Assert.Equal("Gia đình mẫu", named.PartyName);
        Assert.Equal(row.RecipientName, named.RecipientName);
        Assert.Equal(row.Members.Select(m => m.FullName), named.Members.Select(m => m.FullName));
        Assert.Equal(row.Receptions.Single().InvitationPath, named.Receptions.Single().InvitationPath);
        var found = await Read<WeddingGuestListPage>(await owner.GetAsync(path + "/wedding-guests?search=" + Uri.EscapeDataString("Gia đình mẫu")));
        Assert.Equal(row.Id, Assert.Single(found.Items).Id);
        var staleName = await owner.PutAsJsonAsync(labelPath, new RenameParty(row.Version, "Stale"));
        Assert.Equal(HttpStatusCode.Conflict, staleName.StatusCode);
        Assert.Contains("GUEST_VERSION_CONFLICT", await staleName.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(labelPath, new RenameParty(named.Version, new string('a', 151)))).StatusCode);
        var cleared = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(labelPath, new RenameParty(named.Version, " ")));
        Assert.Null(cleared.PartyName);
        var crossed = await owner.GetFromJsonAsync<WeddingGuestListPage>(path + "/wedding-guests?side=GROOM&group=COLLEAGUES");
        Assert.Empty(crossed!.Items);
        var csv = await owner.GetStringAsync(path + "/guests/export?side=BRIDE&group=COLLEAGUES");
        Assert.Contains("Work", csv);
        Assert.DoesNotContain("University", csv);
    });

    [PostgreSqlFact]
    public Task ReceptionDefaultsApplyToBlankImportAndExtraRequestsCanBeDisabled() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "default-slots-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "default-slots");
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai", DefaultPartySlots: 2, AllowExtraSlotRequests: false, MaxCapacity: 50)));
        var unscopedPath = $"/api/weddings/{wedding.Id}/guest-planning/imports";
        await Problem("RECEPTION_SCOPE_REQUIRED", await owner.PostAsJsonAsync(unscopedPath + "/check",
            new PlanningImport([new(2, "An", ExpectedPeople: null)], Decisions: [new(2, "CREATE_SEPARATE")])));

        var path = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}/guest-planning/imports";
        var input = new PlanningImport([new(2, "An", ExpectedPeople: null)], Decisions: [new(2, "CREATE_SEPARATE")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(path + "/check", input));
        Assert.Equal(1, preview.ProposedPlaces); // named people only; the second default place is an allowance
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(input with { PreviewToken = preview.PreviewToken }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await Read<PlanningImportResult>(await owner.SendAsync(request));
        var id = Assert.Single(imported.Items).GuestId;
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == id);
        var updated = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{rec.Id}", new UpdateReception(rec.Version, rec.Name, null, null, rec.Timezone, null, null, null, 50, DefaultPartySlots: 4, AllowExtraSlotRequests: false)));
        Assert.Equal(4, updated.DefaultPartySlots);
        Assert.Equal((1, 1), (invitation.ExpectedPeople, invitation.AdditionalGuestAllowance)); // a new default does not change old invitations
        updated = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{rec.Id}/rsvp-window", new SetReceptionRsvp(updated.Version, DateTimeOffset.UtcNow, null, false)));
        using var guest = factory.CreateHttpsClient();
        await Problem("RSVP_EXTRA_PEOPLE", await guest.PostAsJsonAsync($"/api/rsvp/{invitation.InvitationToken}",
            await guest.AnswerFor($"/api/rsvp/{invitation.InvitationToken}", 0, "ATTENDING", 3)));
        // Two extra people exceed the one place left to fill, and this reception takes no extra requests.
        Assert.False(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(r => r.GuestId == invitation.Id));
    });

    [PostgreSqlFact]
    public Task ReceptionWindowAppliesToEveryPartyAndPrivateUnlockCannotOverrideIt() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "window-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "rsvp-window");
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai", MaxCapacity: 50)));
        var recPath = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}";
        async Task<PlanningGuestDto> Add(string name)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, recPath + "/guest-planning/guests") { Content = JsonContent.Create(new CreatePlanningGuest(name)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request));
        }
        var an = await Add("An"); var nhi = await Add("Nhi");
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == an.Id);
        using var guest = factory.CreateHttpsClient();
        var publicPath = $"/api/rsvp/{invitation.InvitationToken}";
        Assert.Equal("NOT_OPEN", (await Read<RsvpDto>(await guest.GetAsync(publicPath))).Phase);
        var hub = await Read<RsvpHubDto>(await guest.GetAsync(publicPath + "/hub"));
        Assert.Equal("NOT_OPEN", hub.Receptions.Single().Rsvp.Phase);
        await Problem("RSVP_UNAVAILABLE", await guest.PostAsJsonAsync(publicPath, new SubmitRsvp(0, "ATTENDING", 1)));
        var opens = DateTimeOffset.UtcNow.AddDays(-2);
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(recPath + "/rsvp-window", new SetReceptionRsvp(rec.Version, opens, DateTimeOffset.UtcNow.AddDays(1), false)));
        var page = await Read<WeddingGuestListPage>(await owner.GetAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests"));
        opens = rec.RsvpOpensAt!.Value;
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, row => Assert.Equal("OPEN", Assert.Single(row.Receptions).Phase));
        var mai = await Add("Mai");
        var maiRow = await Read<WeddingGuestRowDto>(await owner.GetAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{mai.PartyId}"));
        Assert.Equal("OPEN", Assert.Single(maiRow.Receptions).Phase);
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(recPath + "/rsvp-window", new SetReceptionRsvp(rec.Version, opens, rec.RsvpDeadline, true)));
        var locks = recPath + "/rsvps/locks";
        Assert.True((await owner.PutAsJsonAsync(locks, new LockRsvps(true, [an.Id]))).IsSuccessStatusCode);
        Assert.True((await owner.PutAsJsonAsync(locks, new LockRsvps(false, [an.Id]))).IsSuccessStatusCode);
        Assert.Equal("LOCKED", (await Read<RsvpDto>(await guest.GetAsync(publicPath))).Phase);
        var queued = await guest.PostAsJsonAsync(publicPath, new SubmitRsvp(0, "ATTENDING", 1));
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        Assert.False(await db.Set<InviteMe.Domain.Rsvps.RsvpResponse>().IgnoreQueryFilters().AnyAsync(r => r.GuestId == an.Id));
        Assert.True((await owner.PutAsJsonAsync(locks, new LockRsvps(true, [nhi.Id]))).IsSuccessStatusCode);
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(recPath + "/rsvp-window", new SetReceptionRsvp(rec.Version, opens, DateTimeOffset.UtcNow.AddHours(-1), true)));
        Assert.Equal("EXPIRED", rec.RsvpPhase);
        await Problem("RSVP_WINDOW_INVALID", await owner.PutAsJsonAsync(recPath + "/rsvp-window", new SetReceptionRsvp(rec.Version, opens, rec.RsvpDeadline, false)));
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(recPath + "/rsvp-window", new SetReceptionRsvp(rec.Version, opens, DateTimeOffset.UtcNow.AddDays(2), true)));
        Assert.Equal("LOCKED", rec.RsvpPhase);
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(recPath + "/rsvp-window", new SetReceptionRsvp(rec.Version, opens, rec.RsvpDeadline, false)));
        page = await Read<WeddingGuestListPage>(await owner.GetAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests"));
        Assert.Equal("LOCKED", page.Items.Single(p => p.Id == nhi.PartyId).Receptions.Single().Phase);
        Assert.Equal("OPEN", page.Items.Single(p => p.Id == mai.PartyId).Receptions.Single().Phase);
    });

    [PostgreSqlFact]
    public Task WeddingDeadlineDoesNotBlockCreationOrChangeReceptionWindowAndGuestView() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "deadline-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "deadline-inheritance");
        var weddingPath = $"/api/weddings/{wedding.Id}";
        async Task SetCommon(DateTimeOffset due)
        {
            var setup = await Read<InviteMe.Application.Features.Weddings.Setup.WeddingSetupDto>(await owner.GetAsync(weddingPath));
            await Read<InviteMe.Application.Features.Weddings.Setup.WeddingSetupDto>(await owner.PutAsJsonAsync(weddingPath,
                new InviteMe.Application.Features.Weddings.Setup.UpdateWeddingInput(setup.Name, setup.Slug, setup.EventDateTime, setup.VenueName, setup.VenueAddress, setup.Capacity, due, setup.Version, setup.CoverImageUrl)));
        }
        await SetCommon(DateTimeOffset.UtcNow.AddDays(5));
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync(weddingPath + "/receptions", new CreateReception("Tiệc nhà trai", StartsAt: DateTimeOffset.UtcNow.AddDays(2), MaxCapacity: 50)));
        var other = await Read<ReceptionDto>(await owner.PostAsJsonAsync(weddingPath + "/receptions", new CreateReception("Tiệc nhà gái", RsvpDeadline: DateTimeOffset.UtcNow.AddDays(3), MaxCapacity: 50)));
        Assert.Null(rec.RsvpDeadline);
        var path = weddingPath + $"/receptions/{rec.Id}";
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(path + "/rsvp-window", new SetReceptionRsvp(rec.Version, DateTimeOffset.UtcNow.AddDays(-2), null, true, AllowExtraSlotRequests: false)));
        Assert.False(rec.AllowExtraSlotRequests);
        var stale = rec;
        await SetCommon(DateTimeOffset.UtcNow.AddDays(6));
        rec = await Read<ReceptionDto>(await owner.GetAsync(path));
        Assert.Null(rec.RsvpDeadline);
        Assert.Equal(stale.Version, rec.Version);
        Assert.Equal("LOCKED", rec.RsvpPhase);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync(path + "/rsvp-window", new SetReceptionRsvp(stale.Version - 1, stale.RsvpOpensAt, null, false))).StatusCode);
        var unchanged = await Read<ReceptionDto>(await owner.GetAsync(weddingPath + $"/receptions/{other.Id}"));
        Assert.NotNull(other.RsvpDeadline);
        Assert.NotNull(unchanged.RsvpDeadline);
        Assert.True(Math.Abs((other.RsvpDeadline.Value - unchanged.RsvpDeadline.Value).Ticks) < 10,
            $"Expected unchanged deadline {other.RsvpDeadline}, got {unchanged.RsvpDeadline}");
        using var request = new HttpRequestMessage(HttpMethod.Post, path + "/guest-planning/guests") { Content = JsonContent.Create(new CreatePlanningGuest("An")) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var an = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == an.Id);
        using var guest = factory.CreateHttpsClient();
        var publicPath = $"/api/rsvp/{invitation.InvitationToken}";
        Assert.Equal(rec.RsvpDeadline, (await Read<RsvpDto>(await guest.GetAsync(publicPath))).RsvpDeadline);
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(path + "/rsvp-window", new SetReceptionRsvp(rec.Version, rec.RsvpOpensAt, null, false)));
        Assert.Equal("OPEN", rec.RsvpPhase);
        Assert.Equal("OPEN", (await Read<RsvpDto>(await guest.GetAsync(publicPath))).Phase);
        await SetCommon(DateTimeOffset.UtcNow.AddHours(-1));
        Assert.Equal("OPEN", (await Read<RsvpDto>(await guest.GetAsync(publicPath))).Phase);
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(path + "/rsvp-window", new SetReceptionRsvp(rec.Version, rec.RsvpOpensAt, DateTimeOffset.UtcNow.AddMinutes(-1), false)));
        Assert.False(rec.AllowExtraSlotRequests);
        Assert.Equal("EXPIRED", (await Read<RsvpDto>(await guest.GetAsync(publicPath))).Phase);
        Assert.Equal("EXPIRED", (await Read<ReceptionDto>(await owner.GetAsync(path))).RsvpPhase);
    });

    private static async Task Problem(string code, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
    }
    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

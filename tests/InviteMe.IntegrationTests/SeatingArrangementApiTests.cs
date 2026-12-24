using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;
public sealed class SeatingArrangementApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PreviewPreservesSeatsAndApplyIsStaleSafeAtomicAndDoesNotMoveTables() => CoHostPermissionTests.WithApi(async (db,factory) =>
    {
        using var owner=await CoHostPermissionTests.SignIn(factory,"arrange-owner");
        var wedding=await CoHostPermissionTests.CreateWedding(db,owner,"arrange-existing");
        var guests=await PlanningTestData.Guests(db,wedding.Id,"PENDING","A","B");
        guests[0].Side="BRIDE"; guests[1].Side="MUTUAL";
        guests[0].Group=GuestGroupKind.RELATIVES;guests[1].Group=GuestGroupKind.FRIENDS;
        // The party copies side and group from its people whenever one of them changes.
        foreach(var guest in guests)foreach(var member in guest.Members){member.Side=guest.Side;member.Group=guest.Group!.Value;}
        PlanningTestData.AddNamedMembers(db, guests[0], 3, "PENDING");
        PlanningTestData.AddNamedMembers(db, guests[1], 2, "PENDING");
        await db.SaveChangesAsync();
        var url=$"/api/weddings/{wedding.Id}/guest-planning/seating-plan";
        var created=await owner.PatchAsJsonAsync(url,new ChangePlanningSeating(0,"CREATE_TABLE",Name:"T01",Capacity:10,Side:"GROOM",Row:1,Column:1));
        Assert.Equal(HttpStatusCode.OK,created.StatusCode);
        var plan=(await created.Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        var table=Assert.Single(plan.Tables);
        var first=plan.Places.First(p=>p.GuestId==guests[0].Id);
        var pinnedResponse=await owner.PatchAsJsonAsync(url,new ChangePlanningSeating(plan.Version,"MOVE_PLACES",table.Id,PlaceIds:[first.Id],SeatNumber:7));
        plan=(await pinnedResponse.Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        var pinned=Assert.Single(plan.Assignments);
        async Task<SeatingArrangementPreview> Preview()
        {
            var response=await owner.PostAsJsonAsync(url+"/arrange-preview",new ArrangeSeating(plan.Version));
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<SeatingArrangementPreview>())!;
        }
        var preview=await Preview();Assert.Equal(4,preview.NewlyAssignedCount);Assert.Equal(1,preview.PreservedCount);Assert.Contains(pinned,preview.Assignments);
        Assert.Equal(1,await db.Set<SeatAssignment>().CountAsync());
        var input=new ArrangeSeating(preview.SourceVersion,preview.SourceFingerprint,preview.AlgorithmVersion);
        Assert.Equal(HttpStatusCode.Conflict,(await owner.PostAsJsonAsync(url+"/arrange-apply",input with{SourceFingerprint="wrong"})).StatusCode);
        guests[0].Note="Changed without seating version increment";await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict,(await owner.PostAsJsonAsync(url+"/arrange-apply",input)).StatusCode);
        preview=await Preview();input=new(preview.SourceVersion,preview.SourceFingerprint,preview.AlgorithmVersion);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION inviteme.fail_arrangement() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected arrangement failure'; END $$;
            CREATE TRIGGER fail_arrangement BEFORE INSERT ON inviteme.seat_assignments FOR EACH ROW EXECUTE FUNCTION inviteme.fail_arrangement();
            """);
        Assert.Equal(HttpStatusCode.InternalServerError,(await owner.PostAsJsonAsync(url+"/arrange-apply",input)).StatusCode);
        Assert.Equal(1,await db.Set<SeatAssignment>().CountAsync());
        Assert.Equal(plan.Version,(await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!.Version);
        Assert.Equal(GuestGroupKind.OTHER,(await db.Set<SeatingTable>().AsNoTracking().SingleAsync()).Group);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_arrangement ON inviteme.seat_assignments; DROP FUNCTION inviteme.fail_arrangement();");
        var race=await Task.WhenAll(owner.PostAsJsonAsync(url+"/arrange-apply",input),owner.PostAsJsonAsync(url+"/arrange-apply",input));
        Assert.Single(race,r=>r.StatusCode==HttpStatusCode.OK);Assert.Single(race,r=>r.StatusCode==HttpStatusCode.Conflict);
        var after=(await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!;
        Assert.Equal(5,after.Assignments.Count);Assert.Contains(pinned,after.Assignments);
        var saved=Assert.Single(after.Tables);Assert.Equal((table.Id,table.Side,table.Row,table.Column),(saved.Id,saved.Side,saved.Row,saved.Column));
        Assert.Null(saved.Group);Assert.Equal(plan.Version+1,after.Version);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SubsequentSuggestionsPreserveReleaseReuseAndReseat() => CoHostPermissionTests.WithApi(async (db, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "arrange-rsvp-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "arrange-rsvp");
        var root = $"/api/weddings/{wedding.Id}";
        var url = root + "/guest-planning/seating-plan";

        async Task<ReceptionInvitation[]> AddGuests(string side, GuestGroupKind group, params string[] names)
        {
            var guests = await PlanningTestData.Guests(db, wedding.Id, "PENDING", names);
            foreach (var guest in guests) { guest.Side = side; guest.Group = group; foreach (var member in guest.Members) { member.Side = side; member.Group = group; } }
            await db.SaveChangesAsync();
            return guests;
        }
        async Task<T> Read<T>(HttpResponseMessage response)
        {
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
        async Task<RsvpDto> Rsvp(ReceptionInvitation guest, int version, string decision, int? size = null)
        {
            if (version == 0)
                await Read<LockRsvpsResult>(await owner.PutAsJsonAsync(root + "/rsvps/locks", new LockRsvps(true, [guest.Id])));
            return await Read<RsvpDto>(await owner.PutAsJsonAsync(root + $"/rsvps/{guest.Id}",
                new SubmitRsvp(version, decision, size, Source: RsvpSource.Phone)));
        }
        async Task<SeatingArrangementPreview> Preview(PlanningSeatingDto plan) =>
            await Read<SeatingArrangementPreview>(await owner.PostAsJsonAsync(url + "/arrange-preview", new ArrangeSeating(plan.Version)));
        Task<HttpResponseMessage> Apply(SeatingArrangementPreview preview) => owner.PostAsJsonAsync(url + "/arrange-apply",
            new ArrangeSeating(preview.SourceVersion, preview.SourceFingerprint, preview.AlgorithmVersion));

        var original = await AddGuests("BRIDE", GuestGroupKind.FAMILY, Enumerable.Range(1, 8).Select(i => $"Original {i}").ToArray());
        var initialConfig = new GenerateSeating(0, TableCapacity: 8, ReceptionMode: "GROOM");
        var initial = await Read<SeatingGenerationPreview>(await owner.PostAsJsonAsync(url + "/generate-preview", initialConfig));
        var plan = await Read<PlanningSeatingDto>(await owner.PostAsJsonAsync(url + "/generate-apply", initialConfig with
        {
            SourceFingerprint = initial.SourceFingerprint, AlgorithmVersion = initial.AlgorithmVersion
        }));
        var originalAssignments = plan.Assignments.ToDictionary(a => a.PlaceId);
        var table = Assert.Single(plan.Tables);
        var placeIds = plan.Places.ToDictionary(p => p.GuestId, p => p.Id);

        // Case 5: fully seated, without writing a new version.
        var unchanged = await Preview(plan);
        Assert.Equal(8, unchanged.PreservedCount);
        Assert.Empty(unchanged.ReleasedAssignments);
        Assert.Empty(unchanged.Unassigned);
        Assert.Equal(0, unchanged.NewlyAssignedCount);
        Assert.Equal(plan.Version, (await Read<PlanningSeatingDto>(await Apply(unchanged))).Version);

        // Case 2: release two seats while keeping attending, pending and maybe guests seated.
        await Rsvp(original[2], 0, "ATTENDING", 1);
        await Rsvp(original[3], 0, "MAYBE", 1);
        var firstDecline = await Rsvp(original[0], 0, "DECLINED");
        var secondDecline = await Rsvp(original[1], 0, "DECLINED");
        var releaseOnly = await Preview(plan);
        Assert.Equal(6, releaseOnly.PreservedCount);
        Assert.Equal(0, releaseOnly.NewlyAssignedCount);
        Assert.Equal(2, releaseOnly.ReleasedAssignments.Count);
        Assert.Equal(8, await db.Set<SeatAssignment>().CountAsync());
        plan = await Read<PlanningSeatingDto>(await Apply(releaseOnly));
        Assert.Equal(6, plan.Assignments.Count);
        Assert.Equal(table, Assert.Single(plan.Tables));

        // Case 4: a confirmed return goes back into the unseated pool and can be assigned again.
        var firstReturn = await Rsvp(original[0], firstDecline.Version, "ATTENDING", 1);
        var secondReturn = await Rsvp(original[1], secondDecline.Version, "ATTENDING", 1);
        Assert.Equal(6, (await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!.Assignments.Count);
        var reseat = await Preview(plan);
        Assert.Equal(2, reseat.NewlyAssignedCount);
        Assert.Empty(reseat.ReleasedAssignments);
        plan = await Read<PlanningSeatingDto>(await Apply(reseat));
        Assert.Equal(8, plan.Assignments.Count);
        var beforeSwap = plan.Assignments.ToDictionary(a => a.PlaceId);

        // Case 1: no available chairs for new invitations, including unresponded guests.
        var matching = await AddGuests("BRIDE", GuestGroupKind.FAMILY, "New A", "New B");
        var wrongSide = Assert.Single(await AddGuests("GROOM", GuestGroupKind.FAMILY, "Wrong side"));
        var wrongGroup = Assert.Single(await AddGuests("BRIDE", GuestGroupKind.VIP, "Wrong group"));
        var full = await Preview(plan);
        Assert.Equal(8, full.PreservedCount);
        Assert.Equal(0, full.NewlyAssignedCount);
        Assert.Equal(4, full.Unassigned.Sum(p => p.PlaceIds.Count));

        // Case 3: reuse both released chairs with matching guests, leaving both mismatches pending.
        await Rsvp(matching[0], 0, "ATTENDING", 1);
        firstDecline = await Rsvp(original[0], firstReturn.Version, "DECLINED");
        await Rsvp(original[1], secondReturn.Version, "DECLINED");
        var swap = await Preview(plan);
        Assert.Equal(6, swap.PreservedCount);
        Assert.Equal(2, swap.NewlyAssignedCount);
        Assert.Equal(2, swap.ReleasedAssignments.Count);
        Assert.Equal(new[] { wrongSide.Id, wrongGroup.Id }.Order(), swap.Unassigned.Select(p => p.GuestId).Order());
        foreach (var guest in original.Skip(2)) Assert.Contains(originalAssignments[placeIds[guest.Id]], swap.Assignments);
        Assert.Equal(swap.ReleasedAssignments.Select(a => a.SeatNumber).Order(), swap.Assignments
            .Where(a => !beforeSwap.ContainsKey(a.PlaceId)).Select(a => a.SeatNumber).Order());

        firstReturn = await Rsvp(original[0], firstDecline.Version, "ATTENDING", 1);
        Assert.Equal(HttpStatusCode.Conflict, (await Apply(swap)).StatusCode);
        Assert.Equal(8, await db.Set<SeatAssignment>().CountAsync());
        await Rsvp(original[0], firstReturn.Version, "DECLINED");
        swap = await Preview(plan);

        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION inviteme.fail_swap() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected swap failure'; END $$;
            CREATE TRIGGER fail_swap BEFORE INSERT ON inviteme.seat_assignments FOR EACH ROW EXECUTE FUNCTION inviteme.fail_swap();
            """);
        Assert.Equal(HttpStatusCode.InternalServerError, (await Apply(swap)).StatusCode);
        Assert.Equal(beforeSwap.Values.OrderBy(a => a.PlaceId),
            (await owner.GetFromJsonAsync<PlanningSeatingDto>(url))!.Assignments.OrderBy(a => a.PlaceId));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_swap ON inviteme.seat_assignments; DROP FUNCTION inviteme.fail_swap();");
        var saved = await Read<PlanningSeatingDto>(await Apply(swap));
        Assert.Equal(8, saved.Assignments.Count);
        Assert.Equal(table, Assert.Single(saved.Tables));
        Assert.Equal(swap.Assignments.OrderBy(a => a.PlaceId), saved.Assignments.OrderBy(a => a.PlaceId));
    });
}

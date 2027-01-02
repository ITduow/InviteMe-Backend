using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Notifications;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Notifications;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;
using static InviteMe.IntegrationTests.WalkInDeskFlowTests;

namespace InviteMe.IntegrationTests;

// Seats while guests are arriving: a person who said yes keeps their chair, a person marked as not coming does not get a new one.
public sealed class SeatingWhileReceivingTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AWalkInGroupIsNamedOnce() => Desk("seat-names", 20, 20, async desk =>
    {
        await Read<RsvpSettingsDto>(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-settings", new SaveRsvpSettings(0, "REQUIRED", true)));
        using var request = new HttpRequestMessage(HttpMethod.Post, desk.Planning + "/walk-ins")
        { Content = JsonContent.Create(new AddWalkIn(null, "Khách Lạ Một", 2, Names: ["Khách Lạ Hai"])) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var added = await Read<WalkInResultDto>(await desk.Owner.SendAsync(request));
        Assert.Equal("Khách Lạ Một & Khách Lạ Hai", added.RecipientName);
        Assert.Equal(2, (await desk.People(new(added.ReceptionInvitationId, 1, "", null, 2, "", GuestGroupKind.OTHER, null, null))).Length);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AutoArrangeDoesNotSeatAPersonMarkedAsNotComing() => Desk("seat-released", 20, 20, async desk =>
    {
        var (group, ids) = await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
        var (_, late) = await desk.Confirm("Lê Văn Chi");
        var table = await AddTable(desk, "Bàn 1", 6, "GROOM");
        await Change(desk, "MOVE_PLACES", table, places: ids);
        await desk.Start();
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, group, ids[..1]));
        Assert.True((await desk.Staff.PostAsJsonAsync($"{desk.Planning}/guests/{group.Id}/release-seats", new ReleaseSeats([ids[1]]))).IsSuccessStatusCode);

        var plan = await Plan(desk);
        Assert.True(plan.Places.Single(p => p.Id == ids[1]).SeatReleased);
        var preview = await Read<SeatingArrangementPreview>(await desk.Owner.PostAsJsonAsync(desk.Seating + "/arrange-preview", new ArrangeSeating(plan.Version)));
        plan = await Read<PlanningSeatingDto>(await desk.Owner.PostAsJsonAsync(desk.Seating + "/arrange-apply",
            new ArrangeSeating(preview.SourceVersion, preview.SourceFingerprint, preview.AlgorithmVersion)));
        // The confirmed person without a chair gets one; the person marked "Không đến" does not, and is not reported as waiting either.
        Assert.Equal(new[] { ids[0], late[0] }.Order(), plan.Assignments.Select(a => a.GuestId).Order());
        Assert.Empty(preview.Unassigned);

        // They came after all: the hosts can still seat them by hand.
        plan = await Change(desk, "MOVE_PLACES", table, places: [ids[1]]);
        Assert.Contains(plan.Assignments, a => a.GuestId == ids[1]);
        Assert.False(plan.Places.Single(p => p.Id == ids[1]).SeatReleased);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SomeoneMarkedAbsentWhoThenSaysYesIsExpectedAgain() => Desk("seat-back", 4, 20, async desk =>
    {
        var maybe = await desk.Invite("Tú", "Lan");
        var ids = await desk.People(maybe);
        await desk.Answer(maybe, "MAYBE", (ids[0], "Tú", "MAYBE"), (ids[1], "Lan", "MAYBE"));
        await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
        await desk.Start();
        Assert.True((await desk.Staff.PostAsJsonAsync($"{desk.Planning}/guests/{maybe.Id}/release-seats", new ReleaseSeats(ids))).IsSuccessStatusCode);
        await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Khách Lạ")));
        async Task<HttpResponseMessage> Coming(int people) => await desk.Owner.PutAsJsonAsync($"{desk.Root}/rsvps/{maybe.Id}", new SubmitRsvp(
            (await desk.Owner.GetFromJsonAsync<RsvpDto>($"{desk.Root}/rsvps/{maybe.Id}"))!.Version, "ATTENDING", people, Source: "PHONE"));
        Task<bool[]> Released() => desk.Db.Set<Guest>().AsNoTracking().Where(p => p.ReceptionInvitationId == maybe.Id)
            .OrderBy(p => p.InvitationOrder).Select(p => p.SeatReleasedAt != null).ToArrayAsync();

        // Four places, two promised and one walk-in: the two of them no longer fit, and nothing is saved.
        await Refused(await Coming(2), "RSVP_NO_ROOM");
        Assert.Equal(new[] { true, true }, await Released());
        await Read<RsvpDto>(await Coming(1));
        Assert.Equal(new[] { false, true }, await Released());

        // Marked absent again while the answer stays "yes": saving a note does not undo what the desk recorded.
        Assert.True((await desk.Staff.PostAsJsonAsync($"{desk.Planning}/guests/{maybe.Id}/release-seats", new ReleaseSeats([ids[0]]))).IsSuccessStatusCode);
        await Read<RsvpDto>(await Coming(1));
        Assert.Equal(new[] { true, true }, await Released());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NobodyIsToldToFindAChairWhenTheReceptionHasNoTables() => Desk("seat-notables", 20, 20, async desk =>
    {
        Task<int> Alerts() => desk.Db.Set<Notification>().IgnoreQueryFilters().CountAsync(n => n.WeddingId == desk.WeddingId && n.NotificationType == NotificationTypes.CheckInNoSeat);
        var (guest, ids) = await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
        await desk.Start();
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, guest, ids[..1]));
        await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Khách Lạ")));
        Assert.Equal(0, await Alerts());

        // Once there is a table, people without a chair are reported again.
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = desk.WeddingId, Name = "Bàn 1", Capacity = 10 };
        desk.Db.Add(table);
        desk.Db.Entry(table).Property("ReceptionId").CurrentValue = desk.ReceptionId;
        await desk.Db.SaveChangesAsync();
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, guest, ids[1..]));
        var invited = await Alerts();
        Assert.True(invited > 0);
        await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Khách Lạ Khác")));
        Assert.True(await Alerts() > invited);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MergingTablesWhileReceivingKeepsEveryoneWhoSaidYes() => Desk("seat-merge", 30, 30, async desk =>
    {
        var source = await AddTable(desk, "Bàn 1", 4);
        var target = await AddTable(desk, "Bàn 2", 4);
        var (first, a) = await Seated(desk, source, ("An", "ATTENDING"), ("Hoa", "ATTENDING"), ("Bận", "DECLINED"));
        var (second, b) = await Seated(desk, target, ("Bình", "ATTENDING"), ("Chi", "ATTENDING"), ("Dũng", "DECLINED"), ("Em", "DECLINED"));
        await desk.Start();
        await Refused(await Merge(desk, source, target), "MERGE_SOURCE_EMPTY"); // nobody has arrived yet
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, first, a[..1]));
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, second, b[..1]));

        Assert.Equal(HttpStatusCode.Forbidden, (await Merge(desk, source, target, desk.Viewer)).StatusCode);
        var plan = await Read<PlanningSeatingDto>(await Merge(desk, source, target));
        // An moved with Hoa, who said yes and is still on the way; Chi was not pushed out. Only people who said no lost their chairs.
        Assert.Equal(new[] { a[0], a[1], b[0], b[1] }.Order(), plan.Assignments.Where(x => x.TableId == target).Select(x => x.GuestId).Order());
        Assert.Equal(4, plan.Assignments.Count);
        Assert.Equal([1, 2, 3, 4], plan.Assignments.Select(x => x.SeatNumber).Order());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MergingFreesTheChairsOfPeopleWhoSaidNoAtBothTablesEvenWithRoomLeft() => Desk("seat-merge-roomy", 30, 30, async desk =>
    {
        var source = await AddTable(desk, "Bàn 1", 8);
        var target = await AddTable(desk, "Bàn 2", 8);
        var (first, a) = await Seated(desk, source, ("An", "ATTENDING"), ("Bận", "DECLINED"));
        var (_, b) = await Seated(desk, target, ("Bình", "ATTENDING"), ("Dũng", "DECLINED"));
        await desk.Start();
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, first, a[..1]));

        var plan = await Read<PlanningSeatingDto>(await Merge(desk, source, target));
        Assert.Equal(new[] { a[0], b[0] }.Order(), plan.Assignments.Select(x => x.GuestId).Order());
        Assert.All(plan.Assignments, x => Assert.Equal(target, x.TableId));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MergingTablesIsRefusedWhenPeopleWhoSaidYesWouldNotFit() => Desk("seat-merge-full", 30, 30, async desk =>
    {
        var source = await AddTable(desk, "Bàn 1", 4);
        var target = await AddTable(desk, "Bàn 2", 4);
        var (first, a) = await Seated(desk, source, ("An", "ATTENDING"), ("Hoa", "ATTENDING"));
        var (second, b) = await Seated(desk, target, ("Bình", "ATTENDING"), ("Chi", "ATTENDING"), ("Dũng", "MAYBE"), ("Em", "DECLINED"));
        await desk.Start("OPTIONAL");
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, first, a[..1]));
        var before = await Plan(desk);
        await Refused(await Merge(desk, source, target), "TABLE_FULL");
        var after = await Plan(desk);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Assignments.OrderBy(x => x.GuestId), after.Assignments.OrderBy(x => x.GuestId));

        // Marking Hoa as not coming frees the missing chair.
        Assert.True((await desk.Staff.PostAsJsonAsync($"{desk.Planning}/guests/{first.Id}/release-seats", new ReleaseSeats([a[1]]))).IsSuccessStatusCode);
        after = await Read<PlanningSeatingDto>(await Merge(desk, source, target));
        Assert.Equal(new[] { a[0], b[0], b[1], b[2] }.Order(), after.Assignments.Select(x => x.GuestId).Order());
        Assert.All(after.Assignments, x => Assert.Equal(target, x.TableId));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AReserveTableCanBeRemovedOnceItsGuestsMoved() => Desk("seat-reserve", 30, 30, async desk =>
    {
        var main = await AddTable(desk, "Bàn 1", 8);
        var plan = await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(desk.Seating,
            new ChangePlanningSeating((await Plan(desk)).Version, "SET_RESERVE_TABLES", Capacity: 8, TableCount: 2)));
        var reserve = plan.Tables.Where(t => t.IsReserve).Select(t => t.Id).ToArray();
        await desk.Start();
        foreach (var id in reserve)
            Assert.Equal(HttpStatusCode.NoContent, (await desk.Owner.PostAsync($"{desk.Planning}/reserve-tables/{id}/open", null)).StatusCode);
        async Task<ArrivalDto> Seat(ArrivalDto row, Guid table) => await Read<ArrivalDto>(await desk.Staff.PutAsJsonAsync($"{desk.Arrivals}/{row.Id}/table", new AssignArrivalTable(row.Version, table)));
        async Task<HttpResponseMessage> Delete(Guid table) => await desk.Owner.PatchAsJsonAsync(desk.Seating, new ChangePlanningSeating((await Plan(desk)).Version, "DELETE_TABLE", table));

        var walkIn = await Seat(await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Khách Một", "Khách Hai"))), reserve[0]);
        await Refused(await Delete(reserve[0]), "RESERVE_TABLE_NOT_EMPTY");
        var people = walkIn.OfficialIds(desk.Db);
        await Change(desk, "MOVE_PLACES", main, places: people[..1]);
        await Refused(await Delete(reserve[0]), "RESERVE_TABLE_NOT_EMPTY"); // one person is still sitting there
        await Change(desk, "MOVE_PLACES", main, places: people[1..]);
        plan = await Read<PlanningSeatingDto>(await Delete(reserve[0]));
        Assert.DoesNotContain(plan.Tables, t => t.Id == reserve[0]);
        Assert.Equal((main, 2), ((await desk.Page()).Items.Single(i => i.Id == walkIn.Id).TableId, plan.Assignments.Count(x => x.TableId == main)));

        // A reserve table that still seats an admitted walk-in cannot be deleted.
        var walkInOnSecond = await Seat(await desk.AdmitWalkIn(null, "Khách Ba"), reserve[1]);
        await Refused(await Delete(reserve[1]), "RESERVE_TABLE_NOT_EMPTY");
        Assert.Equal(reserve[1], (await desk.Page()).Items.Single(i => i.Id == walkInOnSecond.Id).TableId);
    });

    private static async Task<PlanningSeatingDto> Plan(DeskContext desk) => (await desk.Owner.GetFromJsonAsync<PlanningSeatingDto>(desk.Seating))!;

    private static async Task<PlanningSeatingDto> Change(DeskContext desk, string action, Guid? table, Guid[]? places = null) =>
        await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(desk.Seating, new ChangePlanningSeating((await Plan(desk)).Version, action, table, GuestIds: places)));

    private static async Task<HttpResponseMessage> Merge(DeskContext desk, Guid source, Guid target, HttpClient? client = null) =>
        await (client ?? desk.Owner).PatchAsJsonAsync(desk.Seating, new ChangePlanningSeating((await Plan(desk)).Version, "MERGE_TABLES", source, TargetTableId: target, ArrivedOnly: true));

    private static async Task<Guid> AddTable(DeskContext desk, string name, int capacity, string? side = null) =>
        (await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(desk.Seating,
            new ChangePlanningSeating((await Plan(desk)).Version, "CREATE_TABLE", Name: name, Capacity: capacity, Side: side)))).Tables.Single(t => t.Name == name).Id;

    // Seated while the hosts were planning, answered afterwards: a "no" keeps the chair until somebody frees it.
    private static async Task<(PlanningGuestDto Guest, Guid[] Ids)> Seated(DeskContext desk, Guid table, params (string Name, string Answer)[] people)
    {
        var guest = await desk.Invite(people.Select(p => p.Name).ToArray());
        var ids = await desk.People(guest);
        await Change(desk, "MOVE_PLACES", table, places: ids);
        await desk.Answer(guest, "ATTENDING", people.Select((p, i) => (ids[i], p.Name, p.Answer)).ToArray());
        return (guest, ids);
    }
}

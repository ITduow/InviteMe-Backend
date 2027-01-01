using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using Microsoft.EntityFrameworkCore;
using static InviteMe.IntegrationTests.WalkInDeskFlowTests;

namespace InviteMe.IntegrationTests;

// Confirmed guests always get in; unanswered guests share the places that are left with walk-ins.
public sealed class CheckInCapacityRuleTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task UnansweredGuestsNeedAReasonOnceWalkInsUsedTheFreePlaces() => Desk("rule-unanswered", 5, 20, async desk =>
    {
        var (confirmed, confirmedIds) = await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa", "Nguyễn Văn Bé");
        var maybe = await desk.Invite("Lê Chưa Trả Lời");
        var maybeIds = await desk.People(maybe);
        await desk.Start("OPTIONAL");
        await desk.AdmitWalkIn(null, "Khách Lạ Một", "Khách Lạ Hai");
        var page = await desk.Page();
        Assert.Equal((0, 3, 2, 1), (page.WalkInRoom, page.ConfirmedPeople, page.OtherPeopleInside, page.UnansweredPeople));

        var refused = await Refused(await desk.CheckIn(desk.Staff, maybe, maybeIds), "CAPACITY_COMMITTED_EXCEEDED");
        Assert.True(refused.GetProperty("canOverride").GetBoolean());
        Assert.Equal((2, 5), (refused.GetProperty("arrived").GetInt32(), refused.GetProperty("committed").GetInt32()));
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.CheckIn(desk.Viewer, maybe, maybeIds, "Thử")).StatusCode);
        Assert.False((await desk.CheckIn(desk.Stranger, maybe, maybeIds, "Thử")).IsSuccessStatusCode);
        Assert.Equal(0, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, maybe, maybeIds, "Cô dâu gọi xác nhận"))).OverCapacityBy);
        Assert.Contains("Cô dâu gọi xác nhận", (await desk.Db.AuditLogs.SingleAsync(a => a.EntityId == maybeIds[0] && a.Action == "GUEST_CHECKED_IN")).Metadata);

        // 3 inside, 3 confirmed on their way, 5 places: they all get in and the desk sees how many are over.
        Assert.Equal(0, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, confirmed, confirmedIds[..2]))).OverCapacityBy);
        Assert.Equal(1, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, confirmed, confirmedIds[2..]))).OverCapacityBy);
        Assert.Equal(-1, (await desk.Page()).WalkInRoom);
        // Confirming the same people again changes nothing and warns about nothing.
        Assert.Equal(0, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, confirmed, confirmedIds))).OverCapacityBy);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AMixedGroupFollowsTheUnansweredRuleWhileTheConfirmedPersonAloneGetsIn() => Desk("rule-mixed", 3, 20, async desk =>
    {
        var mixed = await desk.Invite("Phạm Báo Đi", "Phạm Phân Vân");
        var ids = await desk.People(mixed);
        await desk.Answer(mixed, "ATTENDING", (ids[0], "Phạm Báo Đi", "ATTENDING"), (ids[1], "Phạm Phân Vân", "MAYBE"));
        await desk.Start("OPTIONAL");
        await desk.AdmitWalkIn(null, "Khách Lạ Một", "Khách Lạ Hai");

        // 2 inside and 1 kept of 3: a full hall for two more people, whatever the reason.
        await Refused(await desk.CheckIn(desk.Staff, mixed, ids, "Cố vào"), "CAPACITY_EXCEEDED");
        await desk.AdmitWalkIn("Người quen", "Khách Lạ Ba");
        await Refused(await desk.CheckIn(desk.Staff, mixed, ids, "Cố vào"), "CAPACITY_EXCEEDED");
        Assert.Equal(0, await desk.Db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.Guest.ReceptionInvitationId == mixed.Id));
        Assert.Equal(1, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, mixed, ids[..1]))).OverCapacityBy);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AMixedGroupNeedsAReasonWhenOnlyKeptPlacesAreLeft() => Desk("rule-mixed-room", 4, 20, async desk =>
    {
        var mixed = await desk.Invite("Phạm Báo Đi", "Phạm Phân Vân");
        var ids = await desk.People(mixed);
        await desk.Answer(mixed, "ATTENDING", (ids[0], "Phạm Báo Đi", "ATTENDING"), (ids[1], "Phạm Phân Vân", "MAYBE"));
        await desk.Confirm("Nguyễn Văn An");
        await desk.Start("OPTIONAL");
        await desk.AdmitWalkIn(null, "Khách Lạ Một", "Khách Lạ Hai");
        await Refused(await desk.CheckIn(desk.Staff, mixed, ids), "CAPACITY_COMMITTED_EXCEEDED");
        Assert.Equal(0, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, mixed, ids[..1]))).OverCapacityBy);
        Assert.Equal(0, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, mixed, ids[1..], "Đi cùng"))).OverCapacityBy);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheWarningCountsEveryoneWhoNeedsAFreePlace() => Desk("rule-requested", 5, 20, async desk =>
    {
        var mixed = await desk.Invite("Phạm Báo Đi", "Phạm Phân Vân");
        var ids = await desk.People(mixed);
        await desk.Answer(mixed, "ATTENDING", (ids[0], "Phạm Báo Đi", "ATTENDING"), (ids[1], "Phạm Phân Vân", "MAYBE"));
        await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
        await desk.Start("OPTIONAL");
        await Read<ReleaseSeatsResultDto>(await desk.Staff.PostAsJsonAsync($"{desk.Planning}/guests/{mixed.Id}/release-seats", new ReleaseSeats([ids[0]])));
        await desk.AdmitWalkIn(null, "Khách Lạ Một", "Khách Lạ Hai");

        // One place is free. The person marked absent gave theirs back, so both of them need one.
        Assert.Equal(1, (await desk.Page()).WalkInRoom);
        var refused = await Refused(await desk.CheckIn(desk.Staff, mixed, ids), "CAPACITY_COMMITTED_EXCEEDED");
        Assert.Equal(2, refused.GetProperty("requested").GetInt32());
        // The unanswered person alone fits.
        Assert.Equal(0, (await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, mixed, ids[1..]))).OverCapacityBy);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AnAnswerEnteredForAGuestWhileReceivingNeedsAFreePlace() => Desk("rule-host-rsvp", 6, 20, async desk =>
    {
        var (confirmed, confirmedIds) = await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
        var silent = await desk.Invite("Lê Một", "Lê Hai", "Lê Ba");
        var ids = await desk.People(silent);
        var absent = await desk.Confirm("Vũ Vắng Mặt");
        await desk.Start();
        await Read<ReleaseSeatsResultDto>(await desk.Staff.PostAsJsonAsync($"{desk.Planning}/guests/{absent.Guest.Id}/release-seats", new ReleaseSeats(absent.Ids)));
        await desk.AdmitWalkIn(null, "Khách Lạ Một", "Khách Lạ Hai");

        async Task<HttpResponseMessage> Enter(PlanningGuestDto guest, params (Guid? Id, string Name, string Decision)[] people)
        {
            var version = await desk.Db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().Where(r => r.ReceptionInvitationId == guest.Id).Select(r => r.Version).SingleOrDefaultAsync();
            return await desk.Owner.PutAsJsonAsync($"{desk.Root}/rsvps/{guest.Id}", new SubmitRsvp(version,
                people.Any(p => p.Decision == "ATTENDING") ? "ATTENDING" : "DECLINED", people.Count(p => p.Decision == "ATTENDING"), Source: "PHONE",
                Attendees: people.Select(p => new RsvpAttendee(p.Id, p.Name, p.Decision, GuestId: p.Id)).ToArray()));
        }
        string[] names = ["Lê Một", "Lê Hai", "Lê Ba"];
        (Guid?, string, string)[] Answers(params string[] decisions) => decisions.Select((d, i) => ((Guid?)ids[i], names[i], d)).ToArray();

        // 6 places, 2 kept and 2 walk-ins inside: three more do not fit, two do.
        await Refused(await Enter(silent, Answers("ATTENDING", "ATTENDING", "ATTENDING")), "RSVP_NO_ROOM");
        Assert.Equal(0, await desk.Db.Set<RsvpResponse>().IgnoreQueryFilters().CountAsync(r => r.ReceptionInvitationId == silent.Id));
        Assert.True((await Enter(silent, Answers("ATTENDING", "ATTENDING", "DECLINED"))).IsSuccessStatusCode);
        Assert.Equal(0, (await desk.Page()).WalkInRoom);
        // Swapping who comes needs no extra place, and saying no gives places back.
        Assert.True((await Enter(silent, Answers("DECLINED", "ATTENDING", "ATTENDING"))).IsSuccessStatusCode);
        Assert.True((await Enter(silent, Answers("DECLINED", "DECLINED", "DECLINED"))).IsSuccessStatusCode);
        Assert.Equal(2, (await desk.Page()).WalkInRoom);
        // New people belong to the walk-in desk now.
        await Refused(await Enter(confirmed, (confirmedIds[0], "Nguyễn Văn An", "ATTENDING"), (confirmedIds[1], "Trần Thị Hoa", "ATTENDING"),
            (null, "Người Mới", "ATTENDING")), "RECEPTION_ALREADY_STARTED");

        var rec = await desk.Reception();
        await Refused(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-window", new { expectedVersion = rec.Version, opensAt = rec.RsvpOpensAt, locked = false }), "RSVP_WINDOW_INVALID");
        Assert.True((await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-window", new { expectedVersion = rec.Version, opensAt = rec.RsvpOpensAt, locked = true })).IsSuccessStatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheRuleForUnansweredGuestsIsChosenWhenTheReceptionStarts() => Desk("rule-policy", 5, 20, async desk =>
    {
        var (_, early) = await desk.Confirm("Nguyễn Đến Sớm", "Trần Báo Đi");
        var silent = await desk.Invite("Lê Chưa Trả Lời");
        var refusing = await desk.Invite("Đỗ Từ Chối");
        var refusingIds = await desk.People(refusing);
        await desk.Answer(refusing, "DECLINED", (refusingIds[0], "Đỗ Từ Chối", "DECLINED"));
        var plan = await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(desk.Seating, new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn 1", Capacity: 6)));
        await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(desk.Seating, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", TableId: plan.Tables[0].Id, PlaceIds: [refusingIds[0], early[0]])));

        // A trial check-in before the start does not decide the rule for the day.
        var guest = (await desk.Db.Set<Guest>().AsNoTracking().SingleAsync(g => g.Id == early[0])).ReceptionInvitationId;
        await Read<CheckInResultDto>(await desk.Staff.PostAsJsonAsync(desk.Planning + "/check-ins", new CheckInGuests(null, guest, [early[0]])));
        async Task<RsvpSettingsDto> Settings() => (await desk.Owner.GetFromJsonAsync<RsvpSettingsDto>(desk.Root + "/rsvp-settings"))!;
        async Task<HttpResponseMessage> Save(string policy) => await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-settings", new SaveRsvpSettings((await Settings()).Version, policy, false));
        Assert.True((await Save("OPTIONAL")).IsSuccessStatusCode);
        Assert.True((await Save("REQUIRED")).IsSuccessStatusCode);

        var page = await desk.Page();
        Assert.Equal((3, 2, 0, 1, 1), (page.WalkInRoom, page.ConfirmedPeople, page.OtherPeopleInside, page.UnansweredPeople, page.DeclinedSeated));

        var version = (await desk.Reception()).Version;
        Assert.Equal(HttpStatusCode.BadRequest, (await desk.Owner.PostAsJsonAsync(desk.Root + "/start-reception", new StartReception(version, true, "ANYTHING"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.Staff.PostAsJsonAsync(desk.Root + "/start-reception", new StartReception(version, true, "OPTIONAL"))).StatusCode);
        Assert.Null((await desk.Reception()).ReceptionStartedAt);
        await desk.Start("OPTIONAL");
        Assert.Equal(("OPTIONAL", true), ((await Settings()).RsvpCheckInPolicy, (await Settings()).AllowWalkIns));
        // Pressing start again, or changing the rule later, does not change what the counter is already using.
        await desk.Start("REQUIRED");
        Assert.Equal("OPTIONAL", (await Settings()).RsvpCheckInPolicy);
        await Refused(await Save("REQUIRED"), "CHECKIN_POLICY_LOCKED");
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, silent, await desk.People(silent)));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task StartingWithoutARuleKeepsTheSavedOneAndPendingRequestsAreShown() => Desk("rule-keep", 5, 20, async desk =>
    {
        var (guest, ids) = await desk.Confirm("Nguyễn Văn An");
        var silent = await desk.Invite("Lê Chưa Trả Lời");
        var rec = await desk.Reception();
        await Read<ReceptionDto>(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-window", new { expectedVersion = rec.Version, opensAt = rec.RsvpOpensAt, locked = true }));
        var version = await desk.Db.Set<RsvpResponse>().IgnoreQueryFilters().Where(r => r.ReceptionInvitationId == guest.Id).Select(r => r.Version).SingleAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await desk.Anon.PutAsJsonAsync("/api/rsvp/" + guest.InvitationPath!.Split('/').Last(), new SubmitRsvp(version, "DECLINED", 0,
            Attendees: [new RsvpAttendee(ids[0], "Nguyễn Văn An", "DECLINED", GuestId: ids[0])]))).StatusCode);
        Assert.Equal(1, (await desk.Page()).PendingRsvpRequests);
        await desk.Start();
        await Refused(await desk.CheckIn(desk.Staff, silent, await desk.People(silent)), "RSVP_CONFIRMATION_REQUIRED");
    });
}

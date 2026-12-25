using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

// RSVP says 4 people, 2 arrive: the counter settles the real number so the other 2 seats and places can be reused.
public sealed class AbsentGuestSeatReleaseTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CounterReleasesSeatsOfAbsentPeopleAndLateArrivalStillChecksIn() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "release-owner");
        using var staff = await CoHostPermissionTests.SignIn(factory, "release-staff");
        using var viewer = await CoHostPermissionTests.SignIn(factory, "release-viewer");
        using var stranger = await CoHostPermissionTests.SignIn(factory, "release-stranger");
        using var anon = factory.CreateHttpsClient();
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "release-main");
        var foreign = await CoHostPermissionTests.CreateWedding(db, stranger, "release-foreign");
        var free = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 20, SeatingTables = 5, Checkin = true, Receptions = 3, CoHosts = 5 }).ToJson(), free.Status);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        await CoHostPermissionTests.AddCoHostAsync(owner, staff, wedding.Id, "CHECKIN_MANAGE");
        await CoHostPermissionTests.AddCoHostAsync(owner, viewer, wedding.Id, "GUEST_VIEW");

        // The hall holds exactly the 4 confirmed people.
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 4 }));
        var root = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}";
        var planning = root + "/guest-planning";
        var request = new HttpRequestMessage(HttpMethod.Post, planning + "/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("Nguyễn Văn An", ExpectedPeople: 4, Companions: ["Trần Thị Hoa", "Nguyễn Văn Bé", "Nguyễn Thị Na"])) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var guest = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(root + "/rsvp-window", new { expectedVersion = rec.Version, opensAt = DateTimeOffset.UtcNow.AddMinutes(-1), locked = false }));
        await Read<RsvpDto>(await anon.PostAsJsonAsync("/api/rsvp/" + guest.InvitationPath!.Split('/').Last(), new SubmitRsvp(0, "ATTENDING", 4)));

        var plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(planning + "/seating-plan", new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn 1", Capacity: 4)));
        var ids = plan.Places.OrderBy(p => p.Position).Select(p => p.Id).ToArray();
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(planning + "/seating-plan", new ChangePlanningSeating(plan.Version, "MOVE_PLACES", TableId: plan.Tables[0].Id, PlaceIds: ids)));
        Assert.Equal(4, plan.Assignments.Count);

        var url = $"{planning}/guests/{guest.Id}/release-seats";
        var absent = new ReleaseSeats([ids[2], ids[3]]);
        await Rejected(await staff.PostAsJsonAsync(url, absent), HttpStatusCode.UnprocessableEntity, "RECEPTION_NOT_RECEIVING");

        await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/start-reception", new StartReception(rec.Version, EnableWalkIns: true)));
        await Read<CheckInResultDto>(await staff.PostAsJsonAsync(planning + "/check-ins", new CheckInGuests(null, guest.Id, [ids[0], ids[1]])));

        // Permission, other weddings and wrong input change nothing.
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(url, absent)).StatusCode);
        Assert.False((await stranger.PostAsJsonAsync(url, absent)).IsSuccessStatusCode);
        Assert.False((await stranger.PostAsJsonAsync($"/api/weddings/{foreign.Id}/guest-planning/guests/{guest.Id}/release-seats", absent)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync(url, new ReleaseSeats([]))).StatusCode);
        await Rejected(await staff.PostAsJsonAsync(url, new ReleaseSeats([Guid.NewGuid()])), HttpStatusCode.UnprocessableEntity, "PLACE_NOT_IN_INVITATION");
        await Rejected(await staff.PostAsJsonAsync(url, new ReleaseSeats([ids[1], ids[2]])), HttpStatusCode.UnprocessableEntity, "PLACE_ALREADY_CHECKED_IN");
        Assert.Equal(4, (await owner.GetFromJsonAsync<PlanningSeatingDto>(planning + "/seating-plan"))!.Assignments.Count);

        async Task<HttpResponseMessage> WalkIn(string name)
        {
            var arrival = await Read<ArrivalDto>(await owner.PostAsJsonAsync(planning + "/arrivals", new RecordArrival(Guid.NewGuid(), name, 1, MemberNames: [name])));
            return await owner.PostAsJsonAsync($"{planning}/arrivals/{arrival.Id}/admit", new AdmitArrival(arrival.Version, MemberNames: [name]));
        }
        await Rejected(await WalkIn("Khách Lạ Một"), HttpStatusCode.UnprocessableEntity, "CAPACITY_COMMITTED_EXCEEDED");

        // Two counters press at once: same result, one audit entry per person.
        var released = await Task.WhenAll(staff.PostAsJsonAsync(url, absent), staff.PostAsJsonAsync(url, absent));
        foreach (var response in released)
        {
            var result = await Read<ReleaseSeatsResultDto>(response);
            Assert.All(result.Seats.Where(s => absent.PlaceIds.Contains(s.PlaceId)), s => { Assert.NotNull(s.SeatReleasedAt); Assert.Null(s.Table); });
            Assert.All(result.Seats.Where(s => !absent.PlaceIds.Contains(s.PlaceId)), s => { Assert.Null(s.SeatReleasedAt); Assert.Equal("Bàn 1", s.Table); });
        }
        Assert.Equal(2, await db.AuditLogs.CountAsync(a => a.WeddingId == wedding.Id && a.Action == "GUEST_SEAT_RELEASED"));
        plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(planning + "/seating-plan"))!;
        Assert.Equal(ids.Take(2).Order(), plan.Assignments.Select(a => a.PlaceId).Order());

        // The RSVP answer stays, so reports can still tell who confirmed and did not come.
        Assert.Equal(4, await db.Set<Guest>().CountAsync(p => ids.Contains(p.Id) && p.AttendanceStatus == "ATTENDING"));

        // One freed place goes to someone else, the other to a person who turns up late after all.
        await Read<ArrivalDto>(await WalkIn("Khách Lạ Hai"));
        await Read<CheckInResultDto>(await staff.PostAsJsonAsync(planning + "/check-ins", new CheckInGuests(null, guest.Id, [ids[2]])));
        Assert.Null(await db.Set<Guest>().Where(p => p.Id == ids[2]).Select(p => p.SeatReleasedAt).SingleAsync());
        // The hall is full now, but someone who confirmed is never turned away: the counter sees one person too many.
        var late = await Read<CheckInResultDto>(await staff.PostAsJsonAsync(planning + "/check-ins", new CheckInGuests(null, guest.Id, [ids[3]])));
        Assert.Equal(1, late.OverCapacityBy);
        Assert.Null(await db.Set<Guest>().Where(p => p.Id == ids[3]).Select(p => p.SeatReleasedAt).SingleAsync());
        await Rejected(await WalkIn("Khách Lạ Ba"), HttpStatusCode.UnprocessableEntity, "CAPACITY_EXCEEDED");
        await Read<VoidCheckInResultDto>(await staff.PostAsJsonAsync($"{planning}/check-ins/{ids[3]}/void", new VoidCheckIn("Bấm nhầm")));
        await Read<ReleaseSeatsResultDto>(await staff.PostAsJsonAsync(url, new ReleaseSeats([ids[3]])));
        Assert.NotNull(await db.Set<Guest>().Where(p => p.Id == ids[3]).Select(p => p.SeatReleasedAt).SingleAsync());

        // Giving a released person a seat again takes the release back.
        await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(planning + "/seating-plan", new ChangePlanningSeating(
            (await owner.GetFromJsonAsync<PlanningSeatingDto>(planning + "/seating-plan"))!.Version, "MOVE_PLACES", TableId: plan.Tables[0].Id, PlaceIds: [ids[3]])));
        Assert.Null(await db.Set<Guest>().Where(p => p.Id == ids[3]).Select(p => p.SeatReleasedAt).SingleAsync());
    });

    private static async Task Rejected(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"HTTP {(int)response.StatusCode}: {body}");
        Assert.Contains(code, body);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

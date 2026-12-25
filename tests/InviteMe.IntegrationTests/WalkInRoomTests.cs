using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

// Confirmed guests keep their place until the counter settles them as absent; walk-ins only use what is left.
public sealed class WalkInRoomTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WalkInsNeverTakeThePlacesOfConfirmedGuestsStillOnTheirWay() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "room-owner");
        using var staff = await CoHostPermissionTests.SignIn(factory, "room-staff");
        using var viewer = await CoHostPermissionTests.SignIn(factory, "room-viewer");
        using var stranger = await CoHostPermissionTests.SignIn(factory, "room-stranger");
        using var anon = factory.CreateHttpsClient();
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "room-main");
        var foreign = await CoHostPermissionTests.CreateWedding(db, stranger, "room-foreign");
        var free = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 20, SeatingTables = 5, Checkin = true, Receptions = 3, CoHosts = 5 }).ToJson(), free.Status);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        await CoHostPermissionTests.AddCoHostAsync(owner, staff, wedding.Id, "CHECKIN_MANAGE", "WALK_IN_MANAGE");
        await CoHostPermissionTests.AddCoHostAsync(owner, viewer, wedding.Id, "GUEST_VIEW");

        // The hall holds 5 people and 3 have confirmed, so 2 places are free for walk-ins.
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 5 }));
        var root = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}";
        var planning = root + "/guest-planning";
        var arrivals = planning + "/arrivals";
        var request = new HttpRequestMessage(HttpMethod.Post, planning + "/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("Nguyễn Văn An", ExpectedPeople: 3, Companions: ["Trần Thị Hoa", "Nguyễn Văn Bé"])) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var guest = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        async Task<int?> Room() => (await owner.GetFromJsonAsync<ArrivalPage>(arrivals))!.WalkInRoom;
        Assert.Equal(5, await Room());
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(root + "/rsvp-window", new { expectedVersion = rec.Version, opensAt = DateTimeOffset.UtcNow.AddMinutes(-1), locked = false }));
        await Read<RsvpDto>(await anon.PostAsJsonAsync("/api/rsvp/" + guest.InvitationPath!.Split('/').Last(), new SubmitRsvp(0, "ATTENDING", 3)));
        Assert.Equal(2, await Room());
        var ids = (await owner.GetFromJsonAsync<PlanningSeatingDto>(planning + "/seating-plan"))!.Places.OrderBy(p => p.Position).Select(p => p.Id).ToArray();
        await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/start-reception", new StartReception(rec.Version, EnableWalkIns: true)));

        async Task<ArrivalDto> Waiting(params string[] names) => await Read<ArrivalDto>(await staff.PostAsJsonAsync(arrivals,
            new RecordArrival(Guid.NewGuid(), names[0], names.Length, MemberNames: names)));
        Task<HttpResponseMessage> Admit(HttpClient client, ArrivalDto row, string? reason = null) =>
            client.PostAsJsonAsync($"{arrivals}/{row.Id}/admit-walk-in", new AdmitArrival(row.Version, CapacityOverrideReason: reason));

        // Nobody has arrived yet, but 3 people do not fit in the 2 free places.
        var three = await Waiting("Khách Ba Một", "Khách Ba Hai", "Khách Ba Ba");
        var full = await Refused(await Admit(staff, three), "CAPACITY_COMMITTED_EXCEEDED");
        Assert.Equal((5, 0, 3, 3), (full.GetProperty("maxCapacity").GetInt32(), full.GetProperty("arrived").GetInt32(),
            full.GetProperty("committed").GetInt32(), full.GetProperty("requested").GetInt32()));

        // Two counters take the last 2 places at once: exactly one group gets them.
        var pairs = new[] { await Waiting("Khách Đôi Một", "Khách Đôi Hai"), await Waiting("Khách Cặp Một", "Khách Cặp Hai") };
        var attempts = await Task.WhenAll(Admit(staff, pairs[0]), Admit(owner, pairs[1]));
        var pair = await Read<ArrivalDto>(Assert.Single(attempts, r => r.IsSuccessStatusCode));
        await Refused(Assert.Single(attempts, r => !r.IsSuccessStatusCode), "CAPACITY_COMMITTED_EXCEEDED");
        Assert.Equal(0, await Room());

        // A group let in by an older version can still be made official.
        var one = await Waiting("Khách Lẻ");
        Assert.Equal("OFFICIAL", (await Read<ArrivalDto>(await staff.PostAsJsonAsync($"{arrivals}/{pair.Id}/admit", new AdmitArrival(pair.Version)))).Status);
        Assert.Equal(0, await Room());

        // The desk may go past the kept places, and must say why.
        Task<HttpResponseMessage> LetIn(HttpClient client, ArrivalDto row, string? reason = null) =>
            client.PostAsJsonAsync($"{arrivals}/{row.Id}/admit", new AdmitArrival(row.Version, CapacityOverrideReason: reason));
        Assert.True((await Refused(await LetIn(staff, one), "CAPACITY_COMMITTED_EXCEEDED")).GetProperty("canOverride").GetBoolean());
        await Refused(await LetIn(staff, one, "  "), "CAPACITY_COMMITTED_EXCEEDED");
        Assert.Equal(HttpStatusCode.BadRequest, (await LetIn(staff, one, new string('x', 2001))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await LetIn(viewer, one, "Thử")).StatusCode);
        Assert.False((await LetIn(stranger, one, "Thử")).IsSuccessStatusCode);
        Assert.False((await stranger.PostAsJsonAsync($"/api/weddings/{foreign.Id}/guest-planning/arrivals/{one.Id}/admit",
            new AdmitArrival(one.Version, CapacityOverrideReason: "Thử"))).IsSuccessStatusCode);
        Assert.False((await stranger.GetAsync(arrivals)).IsSuccessStatusCode);
        var allowed = await Read<ArrivalDto>(await LetIn(staff, one, "Họ hàng ở quê ra"));
        Assert.Equal(("OFFICIAL", 1), (allowed.Status, allowed.OfficialCheckedIn));
        Assert.Equal("Họ hàng ở quê ra", JsonDocument.Parse((await db.AuditLogs.SingleAsync(a =>
            a.EntityId == one.Id && a.Action == "ARRIVAL_ADMITTED")).Metadata!).RootElement.GetProperty("reason").GetString());
        Assert.Equal(-1, await Room());

        // Every confirmed guest still gets in; the desk only learns that the hall is one person over.
        var arrived = await Read<CheckInResultDto>(await staff.PostAsJsonAsync(planning + "/check-ins", new CheckInGuests(null, guest.Id, ids)));
        Assert.Equal(1, arrived.OverCapacityBy);
        await Refused(await LetIn(owner, await Waiting("Khách Cuối"), "Cố thêm"), "CAPACITY_EXCEEDED");
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AReceptionWithoutACapacityHasNoWalkInLimit() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "room-open");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "room-open");
        await db.Weddings.Where(w => w.Id == wedding.Id).ExecuteUpdateAsync(s => s.SetProperty(w => w.MaxCapacity, (int?)null));
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai" }));
        var root = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}";
        await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/start-reception", new StartReception(rec.Version, EnableWalkIns: true)));
        var arrivals = root + "/guest-planning/arrivals";
        var row = await Read<ArrivalDto>(await owner.PostAsJsonAsync(arrivals, new RecordArrival(Guid.NewGuid(), "Đoàn khách", 50)));
        Assert.Equal("WALK_IN_ADMITTED", (await Read<ArrivalDto>(await owner.PostAsJsonAsync($"{arrivals}/{row.Id}/admit-walk-in", new AdmitArrival(row.Version)))).Status);
        Assert.Null((await owner.GetFromJsonAsync<ArrivalPage>(arrivals))!.WalkInRoom);
    });

    private static async Task<JsonElement> Refused(HttpResponseMessage response, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"HTTP {(int)response.StatusCode}: {body}");
        var problem = JsonDocument.Parse(body).RootElement;
        Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem;
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

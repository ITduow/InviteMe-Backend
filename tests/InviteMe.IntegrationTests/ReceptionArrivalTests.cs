using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Billing;
using InviteMe.Domain.Billing;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;
public sealed class ReceptionArrivalTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WaitingDoesNotConsumeQuotaAndConversionIsAtomicIdempotentAndCountsRealCheckIns() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "arrival-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "arrival-main");
        var free = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 3, Checkin = true }).ToJson(), free.Status);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow)); await db.SaveChangesAsync();
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 3 }));
        var root = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}"; var path = root + "/guest-planning/arrivals";
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(root + "/rsvp-settings", new SaveRsvpSettings(0, 0, "OPTIONAL", true)));
        var input = new RecordArrival(Guid.NewGuid(), "", 3);
        var row = await Read<ArrivalDto>(await owner.PostAsJsonAsync(path, input));
        Assert.Equal(row.Id, (await Read<ArrivalDto>(await owner.PostAsJsonAsync(path, input))).Id);
        Assert.Equal(0, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id));
        Assert.Equal(0, await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.WeddingId == wedding.Id));
        var early = await owner.PostAsJsonAsync(path + $"/{row.Id}/admit", new AdmitArrival(row.Version));
        Assert.Contains("RECEPTION_NOT_RECEIVING", await early.Content.ReadAsStringAsync());
        await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/start-reception",
            new StartReception(rec.Version, EnableWalkIns: true)));
        // Names may be left blank, but there must be one entry for each person who came.
        var blocked = await owner.PostAsJsonAsync(path + $"/{row.Id}/admit", new AdmitArrival(row.Version, MemberNames: ["Nguyễn Thanh An", ""]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        Assert.Contains("ARRIVAL_NAMES_REQUIRED", await blocked.Content.ReadAsStringAsync());
        var named = new AdmitArrival(row.Version, MemberNames: ["Nguyễn Thanh An", "Trần Thùy Mai", "Lê Minh Quân"]);
        // The plan allows fewer invited places than this group: people arriving while receiving do not use it.
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 2 }).ToJson(), free.Status);
        await db.SaveChangesAsync();
        Assert.Equal("WAITING", Assert.Single((await owner.GetFromJsonAsync<ArrivalPage>(path))!.Items).Status);
        Assert.Equal(0, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id));
        row = await Read<ArrivalDto>(await owner.PostAsJsonAsync(path + $"/{row.Id}/admit-walk-in", new AdmitArrival(row.Version)));
        Assert.Equal("WALK_IN_ADMITTED", row.Status);
        named = named with { ExpectedVersion = row.Version };
        var results = await Task.WhenAll(owner.PostAsJsonAsync(path + $"/{row.Id}/admit", named), owner.PostAsJsonAsync(path + $"/{row.Id}/admit", named));
        var a = await Read<ArrivalDto>(results[0]); var b = await Read<ArrivalDto>(results[1]);
        Assert.Equal(a.LinkedGuestId, b.LinkedGuestId); Assert.Equal("OFFICIAL", a.Status);
        Assert.Equal(0, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        Assert.Equal(1, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id));
        var report = (await owner.GetFromJsonAsync<ArrivalPage>(path))!;
        Assert.Equal((3, 3, 3, 0), (report.Summary.RecordedPeople, report.Summary.OfficialCheckedIn, report.Summary.ActualEntered, report.Summary.WaitingPeople));
        var checkedInPeople = db.Set<GuestCheckIn>().IgnoreQueryFilters().Where(c => c.WeddingId == wedding.Id)
            .Select(c => c.PersonGuestId);
        Assert.Equal(3, await db.Set<Guest>().CountAsync(p => checkedInPeople.Contains(p.Id)));
        var canonicalIds = await db.Set<GuestCheckIn>().IgnoreQueryFilters().Where(c => c.WeddingId == wedding.Id)
            .Select(c => new { c.PlaceId, c.ParticipantId, c.PersonGuestId }).ToListAsync();
        Assert.All(canonicalIds, c => Assert.Equal(((Guid?)c.PlaceId, (Guid?)c.PlaceId), (c.ParticipantId, c.PersonGuestId)));
        var place = await db.Set<GuestCheckIn>().IgnoreQueryFilters().FirstAsync(c => c.WeddingId == wedding.Id);
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(root + $"/guest-planning/check-ins/{place.PersonGuestId}/void", new VoidCheckIn("Ghi nham mot nguoi")));
        report = (await owner.GetFromJsonAsync<ArrivalPage>(path))!;
        Assert.Equal((3, 2, 2), (report.Summary.RecordedPeople, report.Summary.OfficialCheckedIn, Assert.Single(report.Items).OfficialCheckedIn));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ExceptionsAreOwnerOnlyScopedAndNeverCreateOfficialPeople() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync(); await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "arrival-exception");
        using var staff = await CoHostPermissionTests.SignIn(factory, "arrival-staff");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "arrival-exception");
        await CoHostPermissionTests.AddCoHostAsync(owner, staff, wedding.Id, "CHECKIN_MANAGE");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new {name="Tiệc nhà trai",maxCapacity=4}));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new {name="Tiệc nhà gái",maxCapacity=1}));
        var root = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/arrivals";
        var other = $"/api/weddings/{wedding.Id}/receptions/{bride.Id}/guest-planning/arrivals";
        var row = await Read<ArrivalDto>(await staff.PostAsJsonAsync(root, new RecordArrival(Guid.NewGuid(), "Khach ngoai", 4)));
        Assert.Empty((await owner.GetFromJsonAsync<ArrivalPage>(other))!.Items);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(other+$"/{row.Id}/admit",new AdmitArrival(row.Version))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PutAsJsonAsync(root+$"/{row.Id}", new ChangeArrival(row.Version,"EXCEPTION_ENTRY","Da vao thuc te"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(root+$"/{row.Id}", new ChangeArrival(row.Version,"EXCEPTION_ENTRY",""))).StatusCode);
        row = await Read<ArrivalDto>(await owner.PutAsJsonAsync(root+$"/{row.Id}", new ChangeArrival(row.Version,"EXCEPTION_ENTRY","Chu tiec xac nhan da vao ngoai quy trinh")));
        var report = (await owner.GetFromJsonAsync<ArrivalPage>(root))!;
        Assert.Equal((4,0,4), (report.Summary.ExceptionPeople, report.Summary.OfficialCheckedIn, report.Summary.ActualEntered));
        Assert.Equal(wedding.OwnerUserId,row.DecidedBy); Assert.NotNull(row.DecidedAt);
        Assert.False(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AnyAsync(g=>g.WeddingId==wedding.Id));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,(await owner.PostAsJsonAsync(root+$"/{row.Id}/admit",new AdmitArrival(row.Version))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,(await owner.DeleteAsync(root+$"/{row.Id}?expectedVersion={row.Version}&reason=Ghi%20nham")).StatusCode);
        Assert.Equal(0,(await owner.GetFromJsonAsync<ArrivalPage>(root))!.Summary.ActualEntered);
        Assert.True(await db.AuditLogs.AnyAsync(a=>a.WeddingId==wedding.Id&&a.Action=="ARRIVAL_VOIDED"));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ExistingInvitationUsesItsReservedPlacesAndNeverCreatesDuplicateGuests() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();await using var factory=new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner=await CoHostPermissionTests.SignIn(factory,"arrival-existing");
        var wedding=await CoHostPermissionTests.CreateWedding(db,owner,"arrival-existing");
        var rec=await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",new{name="Tiệc nhà trai",maxCapacity=2}));
        var root=$"/api/weddings/{wedding.Id}/receptions/{rec.Id}";
        var request=new HttpRequestMessage(HttpMethod.Post,root+"/guest-planning/guests"){Content=JsonContent.Create(new CreatePlanningGuest("Existing An", ExpectedPeople: 2, Companions: ["Existing Mai"]))};request.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString());
        var guest=await Read<PlanningGuestDto>(await owner.SendAsync(request));using var anon=factory.CreateHttpsClient();
        await Read<ReceptionDto>(await owner.PutAsJsonAsync(root+"/rsvp-window", new { expectedVersion=rec.Version, opensAt=DateTimeOffset.UtcNow.AddMinutes(-1), locked=false }));
        await Read<RsvpDto>(await anon.PostAsJsonAsync("/api/rsvp/"+guest.InvitationPath!.Split('/').Last(),new SubmitRsvp(0,"ATTENDING",2)));
        var path=root+"/guest-planning/arrivals";
        var row=await Read<ArrivalDto>(await owner.PostAsJsonAsync(path,new RecordArrival(Guid.NewGuid(),"Existing An",2)));
        row=await Read<ArrivalDto>(await owner.PostAsJsonAsync(path+$"/{row.Id}/admit",new AdmitArrival(row.Version,guest.Id,true)));
        Assert.Equal(guest.Id,row.LinkedGuestId);Assert.Equal(2,row.OfficialCheckedIn);
        Assert.Equal(1,await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g=>g.WeddingId==wedding.Id));
        var duplicate=await Read<ArrivalDto>(await owner.PostAsJsonAsync(path,new RecordArrival(Guid.NewGuid(),"Existing An",2)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,(await owner.PostAsJsonAsync(path+$"/{duplicate.Id}/admit",new AdmitArrival(duplicate.Version,guest.Id,true))).StatusCode);
        duplicate=await Read<ArrivalDto>(await owner.PutAsJsonAsync(path+$"/{duplicate.Id}",new ChangeArrival(duplicate.Version,"NOT_ADMITTED","Trung luot ghi so")));
        Assert.Equal("NOT_ADMITTED",duplicate.Status);
        var report=(await owner.GetFromJsonAsync<ArrivalPage>(path))!;Assert.Equal((2,2),(report.Summary.OfficialCheckedIn,report.Summary.ActualEntered));
    });
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ReserveReceptionOperationsKeepArrivalsOutOfQuotaAndReportOccupiedSeats() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "reserve-operations");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reserve-operations");
        var free = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 12, SeatingTables = 5, Checkin = true, Receptions = 3 }).ToJson(), free.Status);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var root = $"/api/weddings/{wedding.Id}/receptions";
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root, new { name = "Tiệc nhà trai", maxCapacity = 12 }));
        var other = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root, new { name = "Tiệc nhà gái", maxCapacity = 12 }));
        var planning = $"{root}/{rec.Id}/guest-planning";
        var otherPlanning = $"{root}/{other.Id}/guest-planning";
        var seating = planning + "/seating-plan";
        var reserves = planning + "/reserve-tables";
        var arrivals = planning + "/arrivals";
        var plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seating, new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn chính", Capacity: 10)));
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seating, new ChangePlanningSeating(plan.Version, "SET_RESERVE_TABLES", Capacity: 8, TableCount: 1)));
        var table = Assert.Single(plan.Tables, t => t.IsReserve);
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seating, new ChangePlanningSeating(plan.Version, "SET_RESERVE_TABLES", Capacity: 8, TableCount: 1)));
        Assert.Equal(table.Id, Assert.Single(plan.Tables, t => t.IsReserve).Id);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PostAsync($"{reserves}/{table.Id}/open", null)).StatusCode);

        rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"{root}/{rec.Id}/start-reception", new StartReception(rec.Version, EnableWalkIns: true)));
        Assert.NotNull(rec.ReceptionStartedAt);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await owner.PatchAsJsonAsync(seating, new ChangePlanningSeating(plan.Version, "SET_RESERVE_TABLES", Capacity: 8, TableCount: 2))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PostAsync($"{otherPlanning}/reserve-tables/{table.Id}/open", null)).StatusCode);
        await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(otherPlanning + "/seating-plan", new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn tiệc khác", Capacity: 8)));

        async Task<ArrivalDto> Arrive(string name)
        {
            var names = Enumerable.Range(1, 5).Select(i => $"{name} {i}").ToArray();
            var row = await Read<ArrivalDto>(await owner.PostAsJsonAsync(arrivals, new RecordArrival(Guid.NewGuid(), names[0], names.Length, MemberNames: names)));
            Assert.Equal(names, row.MemberNames);
            Assert.Equal(HttpStatusCode.UnprocessableEntity,
                (await owner.PutAsJsonAsync($"{arrivals}/{row.Id}/table", new AssignArrivalTable(row.Version, table.Id))).StatusCode);
            return await Read<ArrivalDto>(await owner.PostAsJsonAsync($"{arrivals}/{row.Id}/admit-walk-in", new AdmitArrival(row.Version)));
        }
        var first = await Arrive("Nhóm một");
        var second = await Arrive("Nhóm hai");
        Assert.Null(first.LinkedGuestId);
        var afterStart = (await owner.GetFromJsonAsync<ArrivalPage>(arrivals))!;
        Assert.True(Assert.Single(afterStart.ReserveTables!).IsOpen);
        var attempts = await Task.WhenAll(new[] { first, second }.Select(r => owner.PutAsJsonAsync($"{arrivals}/{r.Id}/table", new AssignArrivalTable(r.Version, table.Id))));
        var seated = await Read<ArrivalDto>(Assert.Single(attempts, response => response.IsSuccessStatusCode));
        Assert.Contains("TABLE_FULL", await Assert.Single(attempts, response => !response.IsSuccessStatusCode).Content.ReadAsStringAsync());
        plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(seating))!;
        Assert.Equal(5, plan.ArrivalSeats!.Count);
        Assert.Equal(5, plan.ArrivalSeats!.Select(seat => seat.GuestName).Distinct().Count());
        var overview = await owner.GetFromJsonAsync<CheckInSummaryDto>(planning + "/check-ins/summary");
        Assert.NotNull(overview);
        Assert.Equal(10, overview.CheckedIn);
        Assert.Equal(10, overview.CheckedInWalkIns);
        Assert.Equal(5, overview.CheckedInUnassigned);
        Assert.Equal(0, overview.CheckedInExpected);
        Assert.Empty(plan.Assignments);
        Assert.Empty(await db.Set<Guest>().Where(x => x.WeddingId == wedding.Id).ToListAsync());
        Assert.Empty(await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(x => x.WeddingId == wedding.Id).ToListAsync());

        var converted = await Read<ArrivalDto>(await owner.PostAsJsonAsync($"{arrivals}/{seated.Id}/admit", new AdmitArrival(seated.Version)));
        Assert.Equal(5, converted.OfficialCheckedIn);
        plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(seating))!;
        Assert.Empty(plan.ArrivalSeats!);
        Assert.Equal(5, plan.Assignments.Count(a => a.TableId == table.Id));
        Assert.Equal(5, Assert.Single((await owner.GetFromJsonAsync<ArrivalPage>(arrivals))!.ReserveTables!).Occupied);

        await Read<ReceptionDto>(await owner.PostAsJsonAsync($"{root}/{rec.Id}/finalize", new FinalizeReception(rec.Version)));
        var report = (await owner.GetFromJsonAsync<PostReceptionSummaryDto>($"{root}/{rec.Id}/summary"))!;
        Assert.Equal(5, report.CheckInAndArrival.ArrivalOnlyPeople);
        Assert.Equal(1, report.SeatingAndCapacity.OpenReserveTables);
        Assert.Equal(0, Assert.Single(report.SeatingAndCapacity.Tables, t => t.IsReserve).WalkInSeats);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await owner.PutAsJsonAsync($"{arrivals}/{second.Id}/table", new AssignArrivalTable(second.Version, table.Id))).StatusCode);
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode,$"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");return(await response.Content.ReadFromJsonAsync<T>())!; }
}

using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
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
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 2, Checkin = true }).ToJson(), free.Status);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow)); await db.SaveChangesAsync();
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type = "GROOM", maxCapacity = 2 }));
        var root = $"/api/weddings/{wedding.Id}/receptions/{rec.Id}"; var path = root + "/guest-planning/arrivals";
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(root + "/rsvp-settings", new SaveRsvpSettings(0, 0, "OPTIONAL", true)));
        var input = new RecordArrival(Guid.NewGuid(), "Nguyen An", 3);
        var row = await Read<ArrivalDto>(await owner.PostAsJsonAsync(path, input));
        Assert.Equal(row.Id, (await Read<ArrivalDto>(await owner.PostAsJsonAsync(path, input))).Id);
        Assert.Equal(0, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id));
        Assert.Equal(0, await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(c => c.WeddingId == wedding.Id));
        var blocked = await owner.PostAsJsonAsync(path + $"/{row.Id}/admit", new AdmitArrival(row.Version));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        rec = await Read<ReceptionDto>(await owner.PutAsJsonAsync(root, new UpdateReception(rec.Version, null, null, "Asia/Ho_Chi_Minh", null, null, null, null)));
        var quota = await owner.PostAsJsonAsync(path + $"/{row.Id}/admit", new AdmitArrival(row.Version));
        Assert.Equal(HttpStatusCode.Forbidden, quota.StatusCode);
        Assert.Contains("PLAN_LIMIT_REACHED", await quota.Content.ReadAsStringAsync());
        Assert.Equal("WAITING", Assert.Single((await owner.GetFromJsonAsync<ArrivalPage>(path))!.Items).Status);
        Assert.Equal(0, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id));
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 3 }).ToJson(), free.Status); await db.SaveChangesAsync();
        var results = await Task.WhenAll(owner.PostAsJsonAsync(path + $"/{row.Id}/admit", new AdmitArrival(row.Version)), owner.PostAsJsonAsync(path + $"/{row.Id}/admit", new AdmitArrival(row.Version)));
        var a = await Read<ArrivalDto>(results[0]); var b = await Read<ArrivalDto>(results[1]);
        Assert.Equal(a.LinkedGuestId, b.LinkedGuestId); Assert.Equal("OFFICIAL", a.Status);
        Assert.Equal(1, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id));
        var report = (await owner.GetFromJsonAsync<ArrivalPage>(path))!;
        Assert.Equal((3, 3, 3, 0), (report.Summary.RecordedPeople, report.Summary.OfficialCheckedIn, report.Summary.ActualEntered, report.Summary.WaitingPeople));
        var place = await db.Set<GuestCheckIn>().IgnoreQueryFilters().FirstAsync(c => c.WeddingId == wedding.Id);
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(root + $"/guest-planning/check-ins/{place.PlaceId}/void", new VoidCheckIn("Ghi nham mot nguoi")));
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
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new {type="GROOM",maxCapacity=1}));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new {type="BRIDE",maxCapacity=1}));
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
        var rec=await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",new{type="GROOM",maxCapacity=2}));
        var root=$"/api/weddings/{wedding.Id}/receptions/{rec.Id}";
        var request=new HttpRequestMessage(HttpMethod.Post,root+"/guest-planning/guests"){Content=JsonContent.Create(new CreatePlanningGuest("Existing An",ExpectedPeople:2))};request.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString());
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
    private static async Task<T> Read<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode,$"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");return(await response.Content.ReadFromJsonAsync<T>())!; }
}

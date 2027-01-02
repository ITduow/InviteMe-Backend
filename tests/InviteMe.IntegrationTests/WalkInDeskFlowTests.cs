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
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

// The counter lets an uninvited group in and checks it in with one step.
public sealed class WalkInDeskFlowTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AdmittingWalkInsIsAtomicAndVoidingFreesHallRoom() => Desk("desk-official", 5, 20, async desk =>
    {
        // The hall holds 5 people: 3 confirmed on their way, so 2 walk-in places remain before requiring an override reason.
        await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa", "Nguyễn Văn Bé");
        await desk.Start();
        var pair = await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Đôi Một", "Đôi Hai")));
        Assert.Equal(("OFFICIAL", 2), (pair.Status, pair.OfficialCheckedIn));
        var single = await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Lẻ Một"), "Người quen"));
        Assert.Equal(("OFFICIAL", 1), (single.Status, single.OfficialCheckedIn));
        foreach (var row in new[] { single, pair })
            foreach (var person in row.OfficialIds(desk.Db)) await desk.Void(person);
        Assert.Equal(2, (await desk.Page()).WalkInRoom);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ADeclinedGuestWhoStillComesIsAWalkInUnderTheirOwnName() => Desk("desk-declined", 10, 20, async desk =>
    {
        // Nam said no while Lan from the same invitation said yes; Hùng's whole invitation said no.
        var mixed = await desk.Invite("Phạm Văn Nam", "Lê Thị Lan");
        var ids = await desk.People(mixed);
        await desk.Answer(mixed, "ATTENDING", (ids[0], "Phạm Văn Nam", "DECLINED"), (ids[1], "Lê Thị Lan", "ATTENDING"));
        var whole = await desk.Invite("Đỗ Hùng");
        await desk.Answer(whole, "DECLINED", ((await desk.People(whole))[0], "Đỗ Hùng", "DECLINED"));
        await desk.Start();

        foreach (var name in new[] { "Phạm Văn Nam", "Đỗ Hùng" })
            Assert.Equal("OFFICIAL", (await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting(name)))).Status);
        // A record that points at the refused invitation becomes an independent walk-in as well.
        var linked = await Read<ArrivalDto>(await desk.Staff.PostAsJsonAsync(desk.Arrivals,
            new RecordArrival(Guid.NewGuid(), "Đỗ Hùng Con", 1, LinkedReceptionInvitationId: whole.Id, MemberNames: ["Đỗ Hùng Con"])));
        linked = await Read<ArrivalDto>(await desk.Admit(desk.Staff, linked));
        Assert.NotEqual(whole.Id, linked.LinkedReceptionInvitationId);
        Assert.Equal("DECLINED", (await desk.Db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.ReceptionInvitationId == whole.Id)).Status);
        Assert.Equal(1, await desk.Db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == whole.Id && p.ArchivedAt == null));

        // Lan is expected under the invitation, so the counter has to say it is someone else.
        var lan = await desk.Waiting("le thi lan");
        await Refused(await desk.Admit(desk.Staff, lan), "WALK_IN_DUPLICATE_GUEST");
        var other = await Read<ArrivalDto>(await desk.Staff.PostAsJsonAsync($"{desk.Arrivals}/{lan.Id}/admit",
            new AdmitArrival(lan.Version, ConfirmDifferentPerson: true)));
        Assert.Equal("OFFICIAL", other.Status);
        Assert.Contains("confirmedDifferentPerson\": true", (await desk.Db.AuditLogs.SingleAsync(a =>
            a.EntityId == other.LinkedReceptionInvitationId && a.Action == "GUEST_WALK_IN")).Metadata);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NewPeopleCannotBeLetInBeforeTheReceptionStarts() => Desk("desk-early", 5, 20, async desk =>
    {
        var row = await desk.Waiting("Khách Sớm");
        await Refused(await desk.Admit(desk.Owner, row), "RECEPTION_NOT_RECEIVING");
        Assert.Equal(0, await desk.Db.Set<Guest>().CountAsync(g => g.WeddingId == desk.WeddingId));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheCounterSeatsPeopleItLetInAtTheReserveTable() => Desk("desk-seat", 20, 20, async desk =>
    {
        var plan = await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(desk.Seating, new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn 1", Capacity: 4)));
        plan = await Read<PlanningSeatingDto>(await desk.Owner.PatchAsJsonAsync(desk.Seating, new ChangePlanningSeating(plan.Version, "SET_RESERVE_TABLES", Capacity: 8, TableCount: 2)));
        var reserve = plan.Tables.Where(t => t.IsReserve).ToArray();
        await desk.Start();
        foreach (var table in reserve)
            Assert.Equal(HttpStatusCode.NoContent, (await desk.Owner.PostAsync($"{desk.Planning}/reserve-tables/{table.Id}/open", null)).StatusCode);
        var waiting = await desk.Waiting("Chưa Vào");
        Task<HttpResponseMessage> Seat(HttpClient client, ArrivalDto row, Guid table) =>
            client.PutAsJsonAsync($"{desk.Arrivals}/{row.Id}/table", new AssignArrivalTable(row.Version, table));
        await Refused(await Seat(desk.Staff, waiting, reserve[0].Id), "ARRIVAL_NOT_ADMITTED");
        var first = await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Một A", "Một B", "Một C", "Một D", "Một E")));
        var second = await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Hai A", "Hai B", "Hai C", "Hai D", "Hai E")));

        // Eight chairs: two counters seat two groups of five at the same table at once, only one group fits.
        var both = await Task.WhenAll(Seat(desk.Staff, first, reserve[0].Id), Seat(desk.Owner, second, reserve[0].Id));
        var seated = await Read<ArrivalDto>(Assert.Single(both, r => r.IsSuccessStatusCode));
        await Refused(Assert.Single(both, r => !r.IsSuccessStatusCode), "TABLE_FULL");
        Assert.Equal((reserve[0].Id, 5), (seated.TableId, seated.SeatNumbers!.Distinct().Count()));
        Assert.Equal(HttpStatusCode.Forbidden, (await Seat(desk.Viewer, seated, reserve[1].Id)).StatusCode);
        Assert.False((await Seat(desk.Stranger, seated, reserve[1].Id)).IsSuccessStatusCode);
        await Refused(await Seat(desk.Staff, seated, plan.Tables.Single(t => !t.IsReserve).Id), "TABLE_FULL"); // five people, four chairs at the main table

        // Moving tables frees the old chairs, undoing the check-in frees the new ones.
        seated = await Read<ArrivalDto>(await Seat(desk.Staff, seated, reserve[1].Id));
        async Task<int[]> Occupied() => (await desk.Page()).ReserveTables!.OrderBy(t => t.Name).Select(t => t.Occupied).ToArray();
        Assert.Equal(new[] { 0, 5 }, await Occupied());
        Assert.Equal(reserve[1].Id, (await desk.Page()).Items.Single(i => i.Id == seated.Id).TableId);
        foreach (var person in seated.OfficialIds(desk.Db)) await desk.Void(person);
        Assert.Equal(new[] { 0, 0 }, await Occupied());
        Assert.Null((await desk.Page()).Items.Single(i => i.Id == seated.Id).TableId);
        await Refused(await Seat(desk.Staff, seated, reserve[0].Id), "ARRIVAL_NOT_ADMITTED");
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PeopleAddedAtTheCounterCountTowardPlanQuotaAndStaySeparateFromInvitedReport() => Desk("desk-quota", 5, 5, async desk =>
    {
        // The plan allows 5 total guests; 3 are invited and 2 of them confirmed.
        await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
        await desk.Invite("Lê Chưa Trả Lời");
        await desk.Start();
        async Task<(int Plan, int Invited, int Named, int Parties, int CheckedIn)> Numbers()
        {
            var overview = await desk.Owner.GetFromJsonAsync<WeddingOperationalOverviewDto>($"/api/weddings/{desk.WeddingId}/receptions/overview-metrics");
            var plan = await desk.Owner.GetFromJsonAsync<JsonElement>($"/api/weddings/{desk.WeddingId}/plan");
            return (plan.GetProperty("usage").GetProperty("guests").GetInt32(), overview!.TotalInvitedGuestsAcrossReceptions,
                overview.Receptions[0].NamedGuests!.Value, overview.Receptions[0].InvitedParties!.Value, overview.Receptions[0].CheckedInCount!.Value);
        }
        Assert.Equal((3, 3, 3, 2, 0), await Numbers());
        var official = await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("Khách Lạ Một", "Khách Lạ Hai")));
        Assert.Equal((5, 3, 3, 2, 2), await Numbers());
        await Refused(await desk.Admit(desk.Staff, await desk.Waiting("Khách Vượt Gói")), "PLAN_LIMIT_REACHED", HttpStatusCode.Forbidden);

        // Capacity and deletion include both admitted walk-ins, even though the RSVP report excludes them.
        var rec = await desk.Reception();
        await Refused(await desk.Rename(rec, 3), "CAPACITY_BELOW_ALLOCATED");
        await Refused(await desk.Rename(rec, 4), "CAPACITY_BELOW_ALLOCATED");
        await Read<ReceptionDto>(await desk.Rename(rec, 5));
        var impact = await desk.Owner.GetFromJsonAsync<ReceptionDeletionImpact>($"/api/weddings/{desk.WeddingId}/receptions/{desk.ReceptionId}/deletion-preview");
        Assert.Equal((5, 5, 0), (impact!.InvitedGuests, impact.CurrentGuests, impact.ProjectedGuests));

        await desk.Void(official.OfficialIds(desk.Db)[0]);
        Assert.Equal((4, 3, 3, 2, 1), await Numbers()); // Voiding one walk-in returns one guest to the plan allowance.

        await Read<ReceptionDto>(await desk.Owner.PostAsJsonAsync(desk.Root + "/finalize", new FinalizeReception((await desk.Reception()).Version)));
        var report = (await desk.Owner.GetFromJsonAsync<PostReceptionSummaryDto>(desk.Root + "/summary"))!;
        Assert.Equal((3, 2, 1, 1), (report.Overview.InvitedPlaces, report.RsvpAnalysis.AttendingPlaces, report.RsvpAnalysis.NotRespondedPlaces, report.RsvpAnalysis.NotRespondedParties));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PeopleAddedBeforeTheReceptionStartsStillUseThePlan() => Desk("desk-loophole", 10, 2, async desk =>
    {
        await Read<RsvpSettingsDto>(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-settings", new SaveRsvpSettings(0, "REQUIRED", true)));
        async Task<HttpResponseMessage> Add(string name)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, desk.Planning + "/walk-ins") { Content = JsonContent.Create(new AddWalkIn(null, name, 1)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await desk.Owner.SendAsync(request);
        }
        Assert.True((await Add("Sớm Một")).IsSuccessStatusCode);
        Assert.True((await Add("Sớm Hai")).IsSuccessStatusCode);
        await Refused(await Add("Sớm Ba"), "PLAN_LIMIT_REACHED", HttpStatusCode.Forbidden);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheOldExceptionEntryCannotFillAFullHall() => Desk("desk-exception", 2, 20, async desk =>
    {
        await desk.Start();
        var row = await desk.Waiting("Ngoại lệ Một", "Ngoại lệ Hai");
        row = await Read<ArrivalDto>(await desk.Owner.PutAsJsonAsync($"{desk.Arrivals}/{row.Id}", new ChangeArrival(row.Version, "EXCEPTION_ENTRY", "Đã vào")));
        // Correcting the note of people already counted is fine, one more person is not.
        await Read<ArrivalDto>(await desk.Owner.PutAsJsonAsync($"{desk.Arrivals}/{row.Id}", new ChangeArrival(row.Version, "EXCEPTION_ENTRY", "Sửa ghi chú")));
        var extra = await desk.Waiting("Ngoại lệ Ba");
        await Refused(await desk.Owner.PutAsJsonAsync($"{desk.Arrivals}/{extra.Id}", new ChangeArrival(extra.Version, "EXCEPTION_ENTRY", "Cố thêm")), "CAPACITY_EXCEEDED");
        Assert.Equal(0, (await desk.Page()).WalkInRoom);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NamesAreOptionalWhileEveryPersonIsStillCounted() => Desk("desk-unnamed", 9, 20, async desk =>
    {
        await desk.Start();
        async Task<string[]> LetIn(params string[] names)
        {
            var row = await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting(names)));
            Assert.Equal(("OFFICIAL", names.Length, names.Length), (row.Status, row.PeopleCount, row.OfficialCheckedIn));
            var people = await desk.Db.Set<Guest>().AsNoTracking().Where(p => p.ReceptionInvitationId == row.LinkedReceptionInvitationId)
                .OrderBy(p => p.InvitationOrder).Select(p => p.FullName).ToArrayAsync();
            Assert.Equal(people, row.MemberNames);
            Assert.Equal(people[0], row.GuestName);
            return people;
        }
        // Nobody named: the group gets a number, so two such groups are not mistaken for the same guest.
        Assert.Equal(["Khách vãng lai 1", "Khách vãng lai 1 - người 2"], await LetIn("", " "));
        Assert.Equal(["Khách vãng lai 2"], await LetIn(""));
        // Only some named: they come first and the others are listed under them.
        Assert.Equal(["Nguyễn An", "Trần Bình", "Nguyễn An - người 3"], await LetIn("", "Nguyễn An", "Trần Bình"));
        Assert.Equal(3, (await desk.Page()).WalkInRoom);
        Assert.Equal(6, (await desk.Page()).Summary.ActualEntered);

        // A group the older desk recorded with a number only.
        var numberOnly = await Read<ArrivalDto>(await desk.Staff.PostAsJsonAsync(desk.Arrivals, new RecordArrival(Guid.NewGuid(), "Lê Cường", 2)));
        numberOnly = await Read<ArrivalDto>(await desk.Admit(desk.Staff, numberOnly));
        Assert.Equal(["Lê Cường", "Lê Cường - người 2"], numberOnly.MemberNames!);

        // The count is what the hall is checked with, and it must match the entries.
        await Refused(await desk.Admit(desk.Staff, await desk.Waiting("", "")), "CAPACITY_EXCEEDED");
        Assert.Equal(HttpStatusCode.BadRequest, (await desk.Staff.PostAsJsonAsync(desk.Arrivals, new RecordArrival(Guid.NewGuid(), "", 3, MemberNames: ["", ""]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await desk.Staff.PostAsJsonAsync(desk.Arrivals, new RecordArrival(Guid.NewGuid(), "", 1, MemberNames: [new string('x', 151)]))).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ANumberedNameNeverMatchesSomeoneAlreadyOnTheList() => Desk("desk-numbered", 10, 20, async desk =>
    {
        // Two invited guests happen to have the names the desk would give out next.
        await desk.Confirm("Khách vãng lai 1");
        await desk.Invite("Gia đình cô Ba", "khach vang lai 2");
        await desk.Start();
        async Task<string> LetIn() => (await Read<ArrivalDto>(await desk.Admit(desk.Staff, await desk.Waiting("")))).GuestName;
        Assert.Equal("Khách vãng lai 3", await LetIn());
        Assert.Equal("Khách vãng lai 4", await LetIn());
        // A name somebody typed is still questioned.
        await Refused(await desk.Admit(desk.Staff, await desk.Waiting("Khách vãng lai 1")), "WALK_IN_DUPLICATE_GUEST");
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task TheReportKeepsPeopleTheCounterAddedApartFromInvitedGuests() => Desk("desk-report", 20, 20, async desk =>
    {
        var (confirmed, ids) = await desk.Confirm("Nguyễn Văn An", "Trần Thị Hoa");
        var silent = await desk.Invite("Lê Chưa Trả Lời");
        await Read<RsvpSettingsDto>(await desk.Owner.PutAsJsonAsync(desk.Root + "/rsvp-settings", new SaveRsvpSettings(0, "OPTIONAL", true)));
        var early = new HttpRequestMessage(HttpMethod.Post, desk.Planning + "/walk-ins") { Content = JsonContent.Create(new AddWalkIn(null, "Vãng Lai Đến Sớm", 1)) };
        early.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.True((await desk.Owner.SendAsync(early)).IsSuccessStatusCode);
        await desk.Start("OPTIONAL");

        // An comes with somebody who was not invited, Hoa stays home; a stranger comes on the silent invitation.
        await Read<CheckInResultDto>(await desk.CheckIn(desk.Staff, confirmed, ids[..1]));
        foreach (var (invitation, name) in new[] { (confirmed, "Bạn Của An"), (silent, "Bạn Của Lê") })
        {
            var row = await Read<ArrivalDto>(await desk.Staff.PostAsJsonAsync(desk.Arrivals,
                new RecordArrival(Guid.NewGuid(), name, 1, LinkedReceptionInvitationId: invitation.Id, MemberNames: [name])));
            Assert.Equal(invitation.Id, (await Read<ArrivalDto>(await desk.Admit(desk.Staff, row))).LinkedReceptionInvitationId);
        }

        await Read<ReceptionDto>(await desk.Owner.PostAsJsonAsync(desk.Root + "/finalize", new FinalizeReception((await desk.Reception()).Version)));
        var report = (await desk.Owner.GetFromJsonAsync<PostReceptionSummaryDto>(desk.Root + "/summary"))!;
        var rsvp = report.RsvpAnalysis;
        Assert.Equal((2, 3), (report.Overview.InvitedParties, report.Overview.InvitedPlaces));
        Assert.Equal((2, 0, 1, 1), (rsvp.AttendingPlaces, rsvp.DeclinedPlaces, rsvp.NotRespondedPlaces, rsvp.NotRespondedParties));
        Assert.Equal((1, 1, 0), (rsvp.ConfirmedAndCheckedIn, rsvp.ConfirmedWithoutCheckIn, rsvp.UnplannedArrivalsFromNotResponded));
        // They are still counted as people who came.
        Assert.Equal((4, 1, 2, 1), (report.Overview.CheckedInTotal, report.CheckInAndArrival.InvitedPrimary, report.CheckInAndArrival.InvitedCompanion, report.CheckInAndArrival.WalkIn));
        Assert.Equal((3, 1), (report.GuestGroups.Sum(g => g.InvitedPlaces), report.GuestGroups.Sum(g => g.CheckedInInvited)));
    });

    // ---------------- helpers ----------------

    internal sealed record DeskContext(InviteMe.Infrastructure.Persistence.InviteMeDbContext Db, Guid WeddingId, Guid ReceptionId,
        HttpClient Owner, HttpClient Staff, HttpClient Viewer, HttpClient Stranger, HttpClient Anon, IServiceProvider Services)
    {
        public string Root => $"/api/weddings/{WeddingId}/receptions/{ReceptionId}";
        public string Planning => Root + "/guest-planning";
        public string Arrivals => Planning + "/arrivals";
        public string Seating => Planning + "/seating-plan";
        public async Task<ReceptionDto> Reception() =>
            (await Owner.GetFromJsonAsync<ReceptionDto[]>($"/api/weddings/{WeddingId}/receptions"))!.Single(r => r.Id == ReceptionId);
        public async Task<ArrivalPage> Page() => (await Owner.GetFromJsonAsync<ArrivalPage>(Arrivals))!;
        public async Task<PlanningGuestDto> Invite(params string[] names)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Planning + "/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest(names[0], Companions: names.Skip(1).ToArray())) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await Owner.SendAsync(request));
        }
        public async Task<Guid[]> People(PlanningGuestDto guest) => await Db.Set<Guest>().AsNoTracking()
            .Where(p => p.ReceptionInvitationId == guest.Id && p.ArchivedAt == null).OrderBy(p => p.InvitationOrder).Select(p => p.Id).ToArrayAsync();
        public async Task Open()
        {
            var rec = await Reception();
            if (rec.RsvpOpensAt is null) await Read<ReceptionDto>(await Owner.PutAsJsonAsync(Root + "/rsvp-window",
                new { expectedVersion = rec.Version, opensAt = DateTimeOffset.UtcNow.AddMinutes(-1), locked = false }));
        }
        public async Task Answer(PlanningGuestDto guest, string status, params (Guid Id, string Name, string Decision)[] people)
        {
            await Open();
            await Read<RsvpDto>(await Anon.PostAsJsonAsync("/api/rsvp/" + guest.InvitationPath!.Split('/').Last(), new SubmitRsvp(0, status,
                people.Count(p => p.Decision == "ATTENDING"),
                Attendees: people.Select(p => new RsvpAttendee(p.Id, p.Name, p.Decision, GuestId: p.Id)).ToArray())));
        }
        public async Task<(PlanningGuestDto Guest, Guid[] Ids)> Confirm(params string[] names)
        {
            var guest = await Invite(names);
            var ids = await People(guest);
            await Answer(guest, "ATTENDING", ids.Select((id, i) => (id, names[i], "ATTENDING")).ToArray());
            return (guest, ids);
        }
        public async Task<ReceptionDto> Start(string? policy = null) => await Read<ReceptionDto>(await Owner.PostAsJsonAsync(Root + "/start-reception",
            new StartReception((await Reception()).Version, EnableWalkIns: true, RsvpCheckInPolicy: policy)));
        public async Task<ArrivalDto> Waiting(params string[] names) => await Read<ArrivalDto>(await Staff.PostAsJsonAsync(Arrivals,
            new RecordArrival(Guid.NewGuid(), names[0], names.Length, MemberNames: names)));
        public Task<HttpResponseMessage> Admit(HttpClient client, ArrivalDto row, string? reason = null) =>
            client.PostAsJsonAsync($"{Arrivals}/{row.Id}/admit", new AdmitArrival(row.Version, CapacityOverrideReason: reason));
        public async Task<ArrivalDto> AdmitWalkIn(string? reason, params string[] names)
        {
            var row = await Waiting(names);
            return await Read<ArrivalDto>(await Admit(Staff, row, reason));
        }
        public Task<HttpResponseMessage> CheckIn(HttpClient client, PlanningGuestDto guest, Guid[] ids, string? reason = null) =>
            client.PostAsJsonAsync(Planning + "/check-ins", new CheckInGuests(null, guest.Id, ids, reason));
        public async Task Void(Guid person) => await Read<VoidCheckInResultDto>(
            await Staff.PostAsJsonAsync($"{Planning}/check-ins/{person}/void", new VoidCheckIn("Bấm nhầm")));
        public Task<HttpResponseMessage> Rename(ReceptionDto rec, int capacity) =>
            Owner.PutAsJsonAsync(Root, new { expectedVersion = rec.Version, name = rec.Name, timezone = rec.Timezone, maxCapacity = capacity });
    }

    internal static Task Desk(string slug, int capacity, int planPlaces, Func<DeskContext, Task> run) => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, slug + "-owner");
        using var staff = await CoHostPermissionTests.SignIn(factory, slug + "-staff");
        using var viewer = await CoHostPermissionTests.SignIn(factory, slug + "-viewer");
        using var stranger = await CoHostPermissionTests.SignIn(factory, slug + "-stranger");
        using var anon = factory.CreateHttpsClient();
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, slug);
        // Room for the hall is what these tests are about, so the wedding itself sets no limit.
        await db.Weddings.Where(w => w.Id == wedding.Id).ExecuteUpdateAsync(s => s.SetProperty(w => w.MaxCapacity, (int?)null));
        var free = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Free);
        PlanLimits Limits(int places) => PlanLimits.Parse(free.LimitsJson) with { Guests = places, SeatingTables = 5, Checkin = true, Receptions = 3, CoHosts = 5 };
        free.Update(free.Name, free.Price, Limits(Math.Max(planPlaces, capacity)).ToJson(), free.Status);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        await CoHostPermissionTests.AddCoHostAsync(owner, staff, wedding.Id, "CHECKIN_MANAGE", "WALK_IN_MANAGE");
        await CoHostPermissionTests.AddCoHostAsync(owner, viewer, wedding.Id, "GUEST_VIEW");
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = capacity }));
        free.Update(free.Name, free.Price, Limits(planPlaces).ToJson(), free.Status);
        await db.SaveChangesAsync();
        await run(new(db, wedding.Id, rec.Id, owner, staff, viewer, stranger, anon, factory.Services));
    });

    internal static async Task<JsonElement> Refused(HttpResponseMessage response, string? code, HttpStatusCode status = HttpStatusCode.UnprocessableEntity)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"HTTP {(int)response.StatusCode}: {body}");
        var problem = JsonDocument.Parse(body).RootElement;
        if (code is not null) Assert.Equal(code, problem.GetProperty("code").GetString());
        return problem;
    }

    internal static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

internal static class ArrivalTestExtensions
{
    // The people created for an official arrival, in the order they were entered.
    public static Guid[] OfficialIds(this ArrivalDto row, InviteMe.Infrastructure.Persistence.InviteMeDbContext db) =>
        db.Set<ReceptionArrivalRecord>().IgnoreQueryFilters().AsNoTracking().Single(a => a.Id == row.Id).OfficialGuestIds;
}

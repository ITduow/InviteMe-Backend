using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

// Cohost04 walk-ins (capacity, idempotency, audit) and undoing a check-in, through real HTTP.
public sealed class ReceptionWalkInApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WalkInsUseCapacityAndReplayAndCheckInsCanBeVoided() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await CoHostPermissionTests.SignIn(factory, "walkin-owner");
        var account = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var wedding = Wedding.Create(account.Id, "Walk-in Wedding", "walk-in", 4);
        db.Weddings.Add(wedding);
        var policy = await ReceptionFixture.Add(db, wedding, ReceptionRsvpPolicy.CheckInRequired, true);
        await using var scoped = ReceptionFixture.Scoped(db, policy);
        var path = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";
        var import = new HttpRequestMessage(HttpMethod.Post, path + "/imports")
        { Content = JsonContent.Create(new PlanningImport([new PlanningRow(1, "Lê Văn Cường", "Anh", "GROOM").Named(2)])) };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await owner.SendCheckedImportAsync(import)).StatusCode);
        var cuong = await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync();
        var main = await scoped.Set<Guest>().AsNoTracking().Where(x => x.ReceptionInvitationId == cuong.Id).OrderBy(x => x.InvitationOrder).FirstAsync();
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Created,
            (await anonymous.PostAsJsonAsync($"/api/rsvp/{cuong.InvitationToken}", new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);
        // Four reserved places: two invited and two walk-in; only three are ATTENDING.

        var stranger = new AddWalkIn(null, "Phạm Thị Dung", 2, "Chị", "BRIDE", ["Bé Na"]);
        await Problem(HttpStatusCode.BadRequest, "VALIDATION_FAILED", await owner.PostAsJsonAsync(path + "/walk-ins", stranger));
        var key = Guid.NewGuid().ToString();
        var dung = await Read<WalkInResultDto>(await Send(owner, path, key, stranger));
        Assert.Equal((true, false, "Phạm Thị Dung & Bé Na"), (dung.NewGuest, dung.OverCapacity, dung.RecipientName));
        Assert.Equal(new[] { "Phạm Thị Dung", "Bé Na" }, dung.Guests.Select(x => x.PersonName));
        Assert.All(dung.Guests, x => Assert.Equal((CheckInOutcome.CheckedIn, CheckInKind.WalkIn), (x.Result, x.Kind)));

        // A retry with the same key replays; the same key with another body is refused.
        var replay = await Read<WalkInResultDto>(await Send(owner, path, key, stranger));
        Assert.Equal(dung.ReceptionInvitationId, replay.ReceptionInvitationId);
        Assert.Equal(dung.Guests.Select(x => x.GuestId), replay.Guests.Select(x => x.GuestId));
        Assert.Equal(1, await scoped.Set<ReceptionInvitation>().CountAsync(x => x.Members.Any(m => m.FullName.Contains("Phạm Thị Dung"))));
        await Problem(HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED", await Send(owner, path, key, stranger with { People = 1, Names = null }));

        // Physical capacity is hard: increase the venue capacity legitimately before adding the companion.
        var extra = new AddWalkIn(cuong.Id, null, 1, Names: ["Bé Bi"]);
        await Problem(HttpStatusCode.UnprocessableEntity, "RECEPTION_CAPACITY_EXCEEDED", await Send(owner, path, Guid.NewGuid().ToString(), extra));
        await db.Weddings.Where(x => x.Id == wedding.Id).ExecuteUpdateAsync(x => x.SetProperty(w => w.MaxCapacity, 5));
        await db.Set<WeddingReception>().Where(x => x.Id == policy.ReceptionId).ExecuteUpdateAsync(x => x.SetProperty(w => w.MaxCapacity, 5));
        var added = await Read<WalkInResultDto>(await Send(owner, path, Guid.NewGuid().ToString(), extra));
        var cuongExtra = Assert.Single(added.Guests);
        Assert.Equal((false, false, 3, "Bé Bi"), (added.NewGuest, added.OverCapacity, cuongExtra.Position, cuongExtra.PersonName));
        Assert.Null((await scoped.Set<GuestCheckIn>().SingleAsync(x => x.GuestId == cuongExtra.GuestId)).ExceptionReason);
        var lookup = await Read<SeatLookupDto>(await owner.GetAsync(path + $"/seat-lookup?code={cuong.InvitationToken}"));
        Assert.Equal(new[] { null, null, CheckInKind.InvitedCompanion }, lookup.Seats.Select(x => x.CheckInKind));
        await Problem(HttpStatusCode.NotFound, "GUEST_NOT_FOUND", await Send(owner, path, Guid.NewGuid().ToString(), extra with { ReceptionInvitationId = Guid.NewGuid() }));

        var summary = await Read<CheckInSummaryDto>(await owner.GetAsync(path + "/check-ins/summary"));
        Assert.Equal((1, 3, 2, 0, 1), (summary.ConfirmedGuestCount, summary.CheckedIn, summary.CheckedInWalkIns, summary.CheckedInConfirmed, summary.CheckedInInvitedCompanions));

        // Undo: a reason is required; a walk-in person stops attending and frees the capacity; voiding twice is 404.
        var na = dung.Guests[1].GuestId;
        await Problem(HttpStatusCode.BadRequest, "VALIDATION_FAILED", await owner.PostAsJsonAsync(path + $"/check-ins/{na}/void", new VoidCheckIn(" ")));
        var voided = await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(path + $"/check-ins/{na}/void", new VoidCheckIn("Bấm nhầm")));
        Assert.Equal((dung.ReceptionInvitationId, na), (voided.ReceptionInvitationId, voided.GuestId));
        Assert.DoesNotContain(voided.Seats, x => x.GuestId == na);
        Assert.Equal("DECLINED", (await scoped.Set<Guest>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.FullName == "Bé Na")).AttendanceStatus);
        await Problem(HttpStatusCode.NotFound, "CHECK_IN_NOT_FOUND", await owner.PostAsJsonAsync(path + $"/check-ins/{na}/void", new VoidCheckIn("Lần hai")));

        // Voiding an invited check-in keeps the RSVP answer, so the guest can be checked in again.
        var first = cuong.Id;
        var cuongMain = lookup.Seats[0].GuestId;
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, first, [cuongMain])));
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(path + $"/check-ins/{cuongMain}/void", new VoidCheckIn("Nhầm người")));
        Assert.Equal("ATTENDING", (await scoped.Set<Guest>().AsNoTracking().SingleAsync(x => x.Id == main.Id)).AttendanceStatus);
        Assert.Equal(CheckInOutcome.CheckedIn, Assert.Single((await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(null, first, [cuongMain])))).Guests).Result);

        var audits = await scoped.AuditLogs.AsNoTracking().Where(x => x.WeddingId == wedding.Id).ToListAsync();
        Assert.Equal(1, audits.Count(x => x.Action == "GUEST_WALK_IN"));
        Assert.Equal(1, audits.Count(x => x.Action == "INVITED_COMPANIONS_ADDED"));
        Assert.Equal(2, audits.Count(x => x.Action == "GUEST_CHECK_IN_VOIDED"));
        Assert.All(audits, x => Assert.DoesNotContain(cuong.InvitationToken!, x.Metadata ?? ""));

        using var outsider = await CoHostPermissionTests.SignIn(factory, "walkin-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(outsider, path, Guid.NewGuid().ToString(), stranger)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(path + $"/check-ins/{cuongMain}/void", new VoidCheckIn("x"))).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ArchivedInvitationsTakeNoWalkInsAndFreeCapacity() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await CoHostPermissionTests.SignIn(factory, "walkin-archive-owner");
        var account = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var wedding = Wedding.Create(account.Id, "Archived Walk-in Wedding", "walk-in-archived", 2);
        db.Weddings.Add(wedding);
        var policy = await ReceptionFixture.Add(db, wedding, ReceptionRsvpPolicy.CheckInRequired, true);
        await using var scoped = ReceptionFixture.Scoped(db, policy);
        var path = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";
        var import = new HttpRequestMessage(HttpMethod.Post, path + "/imports")
        { Content = JsonContent.Create(new PlanningImport([new(1, "Hồ Văn Tâm", "Anh", "GROOM")])) };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await owner.SendCheckedImportAsync(import)).StatusCode);
        var tam = await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync();
        var main = await scoped.Set<Guest>().AsNoTracking().SingleAsync(x => x.ReceptionInvitationId == tam.Id);
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Created,
            (await anonymous.PostAsJsonAsync($"/api/rsvp/{tam.InvitationToken}", new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);
        var version = (await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.Id == tam.Id)).Version;
        // Public responses protect identity: the host cannot archive this invitation through the UI.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.DeleteAsync(path + $"/guests/{tam.Id}?expectedVersion={version}")).StatusCode);
        // Historical archived invitations remain readable for regression coverage of capacity reclamation.
        await scoped.Set<ReceptionInvitation>().Where(x => x.Id == tam.Id).ExecuteUpdateAsync(x => x.SetProperty(g => g.ArchivedAt, DateTimeOffset.UtcNow));

        // The archived invitation takes no extra people, like check-in by guest id, and its attending person no longer
        // uses the capacity (same rule as RSVP): two walk-ins fit in a capacity of 2 without a reason.
        await Problem(HttpStatusCode.NotFound, "GUEST_NOT_FOUND", await Send(owner, path, Guid.NewGuid().ToString(), new AddWalkIn(tam.Id, null, 1, Names: ["Khách đi cùng"])));
        Assert.Equal(1, await scoped.Set<Guest>().IgnoreQueryFilters().CountAsync(x => x.ReceptionInvitationId == tam.Id));
        var walkIn = await Read<WalkInResultDto>(await Send(owner, path, Guid.NewGuid().ToString(), new AddWalkIn(null, "Ngô Thị Hoa", 2, Names: ["Ngô Văn Hải"])));
        Assert.Equal((true, false, 2), (walkIn.NewGuest, walkIn.OverCapacity, walkIn.Guests.Count));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OptionalCapacityVoidedCompanionAndSingleReceptionPolicyLockHold() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await CoHostPermissionTests.SignIn(factory, "checkin-hardening");
        var account = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;

        // Wedding A: OPTIONAL check-in capacity enforcement + voided companion cannot be re-checked in.
        var wedding = Wedding.Create(account.Id, "Optional Cap Wedding", "optional-cap", 4);
        db.Weddings.Add(wedding);
        var policy = await ReceptionFixture.Add(db, wedding, ReceptionRsvpPolicy.CheckInOptional, true);
        await using var scoped = ReceptionFixture.Scoped(db, policy);
        var path = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";
        var import = new HttpRequestMessage(HttpMethod.Post, path + "/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new(1, "Khách Một", Side: "GROOM"),
                new PlanningRow(2, "Khách Hai", Side: "BRIDE").Named(2),
                new(3, "Khách Ba", Side: "BRIDE")
            ]))
        };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await owner.SendCheckedImportAsync(import)).StatusCode);
        // Simulate historical over-allocation imported before the hard allocation limit existed.
        await db.Set<WeddingReception>().Where(x => x.Id == policy.ReceptionId).ExecuteUpdateAsync(x => x.SetProperty(w => w.MaxCapacity, 2));
        var guests = await scoped.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.WeddingId == wedding.Id).ToListAsync();
        var g1 = guests.Single(x => x.RecipientName == "Khách Một");
        var g2 = guests.Single(x => x.RecipientName.StartsWith("Khách Hai"));
        var g3 = guests.Single(x => x.RecipientName == "Khách Ba");
        var g1Places = await scoped.Set<Guest>().AsNoTracking().Where(x => x.ReceptionInvitationId == g1.Id).OrderBy(x => x.InvitationOrder).Select(x => x.Id).ToListAsync();
        var g2Places = await scoped.Set<Guest>().AsNoTracking().Where(x => x.ReceptionInvitationId == g2.Id).OrderBy(x => x.InvitationOrder).Select(x => x.Id).ToListAsync();
        var g3Places = await scoped.Set<Guest>().AsNoTracking().Where(x => x.ReceptionInvitationId == g3.Id).OrderBy(x => x.InvitationOrder).Select(x => x.Id).ToListAsync();

        // Guest 1 RSVPs ATTENDING (1/2 committed, 0 arrived); Guest 2 & 3 have NOT RSVPed.
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Created, (await anonymous.PostAsJsonAsync($"/api/rsvp/{g1.InvitationToken}", new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);

        // Guest 2 checks in 1st un-RSVPed place under OPTIONAL -> committed 2/2, arrived 1/2.
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, g2.Id, [g2Places[0]])));
        var dashboard = await Read<RsvpDashboardDto>(await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/dashboard"));
        Assert.Equal((2, 2L, 0L), (dashboard.Capacity.Max, dashboard.Capacity.Expected, dashboard.Capacity.Remaining));

        // Walk-ins remain hard-blocked by committed capacity.
        await Problem(HttpStatusCode.UnprocessableEntity, "CAPACITY_EXCEEDED",
            await Send(owner, path, Guid.NewGuid().ToString(), new AddWalkIn(null, "Khách Vãng Lai", 1)));

        // Soft-cap zone (committed 2/2, arrived 1/2): 2nd un-RSVPed place requires CapacityOverrideReason, then succeeds!
        var softCapResp = await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, g2.Id, [g2Places[1]]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, softCapResp.StatusCode);
        var softCapBody = await softCapResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CAPACITY_COMMITTED_EXCEEDED", softCapBody.GetProperty("code").GetString());
        Assert.True(softCapBody.GetProperty("canOverride").GetBoolean());
        Assert.Equal((2, 1, 2), (softCapBody.GetProperty("maxCapacity").GetInt32(), softCapBody.GetProperty("arrived").GetInt32(), softCapBody.GetProperty("committed").GetInt32()));

        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(null, g2.Id, [g2Places[1]], CapacityOverrideReason: "Khách RSVP chưa tới, còn bàn trống")));
        var overrideAudit = await scoped.AuditLogs.AsNoTracking().SingleAsync(x => x.EntityType == "guest_check_ins" && x.EntityId == g2Places[1] && x.Action == "GUEST_CHECKED_IN");
        Assert.Contains("còn bàn trống", overrideAudit.Metadata ?? "");
        Assert.Null((await scoped.Set<GuestCheckIn>().AsNoTracking().SingleAsync(x => x.GuestId == g2Places[1])).ExceptionReason);

        // Hard-cap zone (arrived 2/2 == MaxCapacity): Guest 3 (un-RSVPed) is blocked even WITH CapacityOverrideReason,
        // while Guest 1 (already ATTENDING) can still check in!
        var hardCapResp = await owner.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(null, g3.Id, [g3Places[0]], CapacityOverrideReason: "Cố vượt sức chứa vật lý"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, hardCapResp.StatusCode);
        var hardCapBody = await hardCapResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CAPACITY_EXCEEDED", hardCapBody.GetProperty("code").GetString());
        Assert.False(hardCapBody.GetProperty("canOverride").GetBoolean());
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, g1.Id, [g1Places[0]])));

        // Voiding both of Guest 2's OPTIONAL check-ins frees committed capacity back to 1/2 -> adding an InvitedCompanion succeeds.
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(path + $"/check-ins/{g2Places[0]}/void", new VoidCheckIn("Nhầm người 1")));
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(path + $"/check-ins/{g2Places[1]}/void", new VoidCheckIn("Nhầm người 2")));
        // Voiding frees actual attendance, not reserved invitations. Allocate room before adding a new official companion.
        await db.Weddings.Where(x => x.Id == wedding.Id).ExecuteUpdateAsync(x => x.SetProperty(w => w.MaxCapacity, 5));
        await db.Set<WeddingReception>().Where(x => x.Id == policy.ReceptionId).ExecuteUpdateAsync(x => x.SetProperty(w => w.MaxCapacity, 5));
        var comp = await Read<WalkInResultDto>(await Send(owner, path, Guid.NewGuid().ToString(), new AddWalkIn(g2.Id, null, 1, Names: ["Khách Đi Thêm"])));
        var compPlaceId = Assert.Single(comp.Guests).GuestId;
        // Explicitly voiding a counter-added companion archives its slot and blocks re-checking it in.
        var voidedComp = await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(path + $"/check-ins/{compPlaceId}/void", new VoidCheckIn("Thêm nhầm")));
        Assert.DoesNotContain(voidedComp.Seats, x => x.GuestId == compPlaceId);
        var rsvpState = await Read<RsvpDto>(await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/{g2.Id}"));
        Assert.DoesNotContain(rsvpState.Places, x => x.Id == compPlaceId);
        await Problem(HttpStatusCode.UnprocessableEntity, "PLACE_NOT_IN_INVITATION",
            await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, g2.Id, [compPlaceId])));

        // Wedding B: single-reception wedding where first arrival is a WalkIn that gets voided STILL locks check-in policy.
        var wPolicy = Wedding.Create(account.Id, "Single Policy Wedding", "single-policy-lock", 10);
        db.Weddings.Add(wPolicy);
        var pPolicy = await ReceptionFixture.Add(db, wPolicy, ReceptionRsvpPolicy.CheckInOptional, true);
        var root = $"/api/weddings/{wPolicy.Id}/receptions/{pPolicy.ReceptionId}";
        var reception = await db.Set<WeddingReception>().SingleAsync(r => r.Id == pPolicy.ReceptionId);
        await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/start-reception",
            new StartReception(reception.Version, EnableWalkIns: true, RsvpCheckInPolicy: ReceptionRsvpPolicy.CheckInOptional)));
        var wPath = root + "/guest-planning";
        var waiting = await Read<ArrivalDto>(await owner.PostAsJsonAsync(wPath + "/arrivals",
            new RecordArrival(Guid.NewGuid(), "Khách Mở Màn", 1, MemberNames: ["Khách Mở Màn"])));
        var walkIn = await Read<ArrivalDto>(await owner.PostAsJsonAsync($"{wPath}/arrivals/{waiting.Id}/admit",
            new AdmitArrival(waiting.Version)));
        var personId = Assert.Single(walkIn.OfficialIds(db));
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(wPath + $"/check-ins/{personId}/void", new VoidCheckIn("Hủy mở màn")));
        await Problem(HttpStatusCode.UnprocessableEntity, "CHECKIN_POLICY_LOCKED",
            await owner.PutAsJsonAsync(root + "/rsvp-settings", new SaveRsvpSettings(pPolicy.Version, ReceptionRsvpPolicy.CheckInRequired, false)));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CheckedInGuestsAreProtectedFromTableDeletionUnassignAndRsvpReduction() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await CoHostPermissionTests.SignIn(factory, "checkin-protect");
        var account = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var wedding = Wedding.Create(account.Id, "Protect CheckedIn", "protect-checkedin", 20);
        db.Weddings.Add(wedding);
        var policy = await ReceptionFixture.Add(db, wedding, ReceptionRsvpPolicy.CheckInRequired, false);
        await using var scoped = ReceptionFixture.Scoped(db, policy);
        var path = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";

        var import = new HttpRequestMessage(HttpMethod.Post, path + "/imports")
        { Content = JsonContent.Create(new PlanningImport([new PlanningRow(1, "Gia đình Lan", Side: "BRIDE").Named(3)])) };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await owner.SendCheckedImportAsync(import)).StatusCode);
        var guest = await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.WeddingId == wedding.Id);

        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/locks", new LockRsvps(true, [guest.Id]))).IsSuccessStatusCode);
        // RSVP ATTENDING 3 people, seat places 1 & 2 on Table 1, create Table 2, check in places 1 & 2.
        var rsvp = await Read<RsvpDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/{guest.Id}", new SubmitRsvp(0, "ATTENDING", 3, Source: "PHONE")));
        var plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(path + "/seating-plan", new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn 1", Capacity: 6)));
        var t1 = plan.Tables.Single().Id;
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(path + "/seating-plan", new ChangePlanningSeating(plan.Version, "CREATE_TABLE", Name: "Bàn 2", Capacity: 6)));
        var t2 = plan.Tables.Single(t => t.Id != t1).Id;
        var places = plan.Places.Where(p => p.ReceptionInvitationId == guest.Id).OrderBy(p => p.Position).Select(p => p.Id).ToList();
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(path + "/seating-plan", new ChangePlanningSeating(plan.Version, "MOVE_PLACES", t1, GuestIds: [places[0], places[1]])));
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, guest.Id, [places[0], places[1]])));

        // Seating: deleting Table 1 or unassigning a checked-in place is blocked, while moving to Table 2 is allowed.
        await Problem(HttpStatusCode.UnprocessableEntity, "TABLE_HAS_CHECKED_IN_GUESTS",
            await owner.PatchAsJsonAsync(path + "/seating-plan", new ChangePlanningSeating(plan.Version, "DELETE_TABLE", t1)));
        await Problem(HttpStatusCode.UnprocessableEntity, "SEAT_CHECKED_IN_UNASSIGN_DENIED",
            await owner.PatchAsJsonAsync(path + "/seating-plan", new ChangePlanningSeating(plan.Version, "MOVE_PLACES", null, GuestIds: [places[0]])));
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(path + "/seating-plan", new ChangePlanningSeating(plan.Version, "MOVE_PLACES", t2, GuestIds: [places[0], places[1]])));
        // Once moved off Table 1, deleting the now-empty Table 1 succeeds.
        await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(path + "/seating-plan", new ChangePlanningSeating(plan.Version, "DELETE_TABLE", t1)));

        // RSVP: DECLINED, MAYBE, or reducing below 2 checked-in places is blocked for the host and the guest;
        // reducing 3 -> 2 (un-checked-in place 3) succeeds.
        var hostDeclineResp = await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/{guest.Id}", new SubmitRsvp(rsvp.Version, "DECLINED", Source: "PHONE"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, hostDeclineResp.StatusCode);
        var hostDeclineBody = await hostDeclineResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("RSVP_ALREADY_CHECKED_IN", hostDeclineBody.GetProperty("code").GetString());
        Assert.Contains("đã check-in", hostDeclineBody.GetProperty("detail").GetString());

        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/locks", new LockRsvps(false, [guest.Id]))).IsSuccessStatusCode);
        using var anonymous = factory.CreateHttpsClient();
        var guestDeclineResp = await anonymous.PutAsJsonAsync($"/api/rsvp/{guest.InvitationToken}", new SubmitRsvp(rsvp.Version, "DECLINED"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, guestDeclineResp.StatusCode);
        var guestDeclineBody = await guestDeclineResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("RSVP_ALREADY_CHECKED_IN", guestDeclineBody.GetProperty("code").GetString());
        Assert.Contains("đã check-in", guestDeclineBody.GetProperty("detail").GetString());

        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/locks", new LockRsvps(true, [guest.Id]))).IsSuccessStatusCode);
        await Problem(HttpStatusCode.UnprocessableEntity, "RSVP_ALREADY_CHECKED_IN",
            await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/{guest.Id}", new SubmitRsvp(rsvp.Version, "MAYBE", 2, Source: "PHONE")));
        await Problem(HttpStatusCode.UnprocessableEntity, "RSVP_ALREADY_CHECKED_IN",
            await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/{guest.Id}", new SubmitRsvp(rsvp.Version, "ATTENDING", 1, Source: "PHONE")));
        rsvp = await Read<RsvpDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/{guest.Id}", new SubmitRsvp(rsvp.Version, "ATTENDING", 2, Source: "PHONE")));
        Assert.Equal(2, rsvp.PartySize);

        // After voiding place 2, reducing 2 -> 1 now succeeds.
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync(path + $"/check-ins/{places[1]}/void", new VoidCheckIn("Không đi")));
        rsvp = await Read<RsvpDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvps/{guest.Id}", new SubmitRsvp(rsvp.Version, "ATTENDING", 1, Source: "PHONE")));
        Assert.Equal(1, rsvp.PartySize);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WalkInsRespectPolicyToggleDuplicateGuardAndWalkInManagePermission() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await CoHostPermissionTests.SignIn(factory, "walkin-rules-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "walkin-rules-cohost");
        var account = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var wedding = Wedding.Create(account.Id, "Walk-in Rules", "walk-in-rules", 10);
        db.Weddings.Add(wedding);
        var policy = await ReceptionFixture.Add(db, wedding, ReceptionRsvpPolicy.CheckInRequired, false);
        await using var scoped = ReceptionFixture.Scoped(db, policy);
        var path = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";
        await PlanApiTests.UseBasicPlan(db, wedding.Id);

        await Problem(HttpStatusCode.UnprocessableEntity, "WALK_INS_DISABLED",
            await Send(owner, path, Guid.NewGuid().ToString(), new AddWalkIn(null, "Nguyễn Minh Khôi", 1)));

        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/rsvp-settings",
            new SaveRsvpSettings(policy.Version, ReceptionRsvpPolicy.CheckInRequired, AllowWalkIns: true)));

        // CHECKIN_MANAGE alone cannot create walk-ins; WALK_IN_MANAGE opens the endpoint.
        var cohostAccount = (await cohost.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        await CoHostPermissionTests.AddCoHostAsync(owner, cohost, wedding.Id, "CHECKIN_MANAGE");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(cohost, path, Guid.NewGuid().ToString(), new AddWalkIn(null, "Nguyễn Minh Khôi", 1))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/co-hosts/{cohostAccount.Id}/scopes",
            new InviteMe.Application.Features.Weddings.CoHosts.UpdateCoHostScopesInput([
                new("CHECKIN_MANAGE", [], WeddingWide: true),
                new("WALK_IN_MANAGE", [], WeddingWide: true)
            ]))).StatusCode);

        var added = await Read<WalkInResultDto>(await Send(cohost, path, Guid.NewGuid().ToString(), new AddWalkIn(null, "Nguyễn Minh Khôi", 1)));
        Assert.True(added.NewGuest);

        // Creating a second walk-in with the same normalized name is refused instead of duplicating the guest.
        await Problem(HttpStatusCode.UnprocessableEntity, "WALK_IN_DUPLICATE_GUEST",
            await Send(cohost, path, Guid.NewGuid().ToString(), new AddWalkIn(null, "  nguyễn   minh khôi ", 1)));
    });

    private static Task<HttpResponseMessage> Send(HttpClient client, string path, string key, AddWalkIn input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path + "/walk-ins") { Content = JsonContent.Create(input) };
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task Problem(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }
}

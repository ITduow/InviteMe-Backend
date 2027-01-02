using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace InviteMe.IntegrationTests;

/// <summary>
/// RSVP module (Guest03 + Couple06 rules) through the real HTTP pipeline against real PostgreSQL, on Guest
/// Planning v2 data. Guests are created with the Guest Planning import API and answer with their planning invitation token
/// (the same token as /invite/{token}). Weddings are seeded directly to keep each test focused.
/// </summary>
public sealed class RsvpApiTests
{
    private const string Password = "Test-only-Pass123!";

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WeddingWithThirtyImportedInvitationsFlowsThroughRsvpAndSeating() => WithApi(async (setup, factory, owner, _) =>
    {
        var eventAt = DateTimeOffset.UtcNow.AddMonths(6);
        var wedding = await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings",
            new CreateWeddingInput("Thirty guest RSVP flow", "rsvp-flow-thirty", eventAt,
                "Test hall", "Test address", 80, eventAt.AddDays(-10))));
        var w = wedding.Id;
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        await PlanApiTests.UseBasicPlan(db, w); // 70 expected people: more than the free plan allows
        var emptyDraft = await owner.GetAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/invitation-messages/draft");
        Assert.Equal(HttpStatusCode.OK, emptyDraft.StatusCode);
        Assert.Equal("null", await emptyDraft.Content.ReadAsStringAsync());
        var rows = Enumerable.Range(0, 30).Select(i => new PlanningRow(i + 2, $"QA guest {i + 1:00}",
            Honorific: i % 3 == 0 ? "Bác" : i % 3 == 1 ? "Anh" : "Bạn",
            Side: i % 2 == 0 ? "BRIDE" : "GROOM",
            Group: i % 2 == 0 ? GuestGroupKind.RELATIVES : GuestGroupKind.COLLEAGUES,
            Note: i == 0 ? "Gần lối đi" : null).Named(i % 3 == 0 ? 4 : i % 3 == 1 ? 2 : 1)).ToArray();
        using var import = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/imports")
        { Content = JsonContent.Create(new PlanningImport(rows)) };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await Read<PlanningImportResult>(await owner.SendCheckedImportAsync(import));
        Assert.Equal((30, 70), (imported.CreatedGroupCount, imported.CreatedGuestCount));
        Assert.Equal(30, (await owner.GetFromJsonAsync<PlanningGuestPage>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/guests?pageSize=50"))!.TotalItems);

        var family = await Seed(db, imported.Items[0].GuestId);
        var group = await Seed(db, imported.Items[1].GuestId);
        var individual = await Seed(db, imported.Items[2].GuestId);
        var lockedGuest = await Seed(db, imported.Items[3].GuestId);
        var undecided = await Seed(db, imported.Items[4].GuestId);
        var seatingUrl = $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/seating-plan";
        var plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(seatingUrl))!;
        Assert.Equal(70, plan.Places.Count);
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seatingUrl,
            new ChangePlanningSeating(plan.Version, "CREATE_TABLE", Name: "Bàn gia đình", Capacity: 10)));
        var table = Assert.Single(plan.Tables);
        var familyPlaces = plan.Places.Where(p => p.ReceptionInvitationId == family.GuestId).OrderBy(p => p.Position).Select(p => p.Id).ToArray();
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seatingUrl,
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", table.Id, GuestIds: familyPlaces)));
        Assert.Equal(4, plan.Assignments.Count);

        var events = new RecordingPublisher();
        await using var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        { s.RemoveAll<IPlanningChangePublisher>(); s.AddSingleton<IPlanningChangePublisher>(events); }));
        using var guest = app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var initial = (await guest.GetFromJsonAsync<RsvpDto>(family.Url))!;
        Assert.Equal((4, "PENDING", 4), (initial.Places.Count, initial.Status, initial.MaxAllowedGuests));
        var answered = await Created(await guest.PostAsJsonAsync(family.Url, await guest.AnswerFor(family.Url, 0, "ATTENDING", 3, note: "Gần lối đi")));
        Assert.Equal((3, "UNUSED", false), (answered.PartySize, answered.Places[3].Status, answered.OverLimit));
        Assert.Equal(["ATTENDING", "ATTENDING", "ATTENDING", "DECLINED"], answered.Participants.Select(p => p.AttendanceStatus));
        Assert.Equal("QA guest 01", answered.Participants[0].FullName);
        Assert.Contains(events.Changes, e => e.WeddingId == w && e.Change.Type == RsvpHandler.RsvpChanged);
        Assert.Contains(events.Changes, e => e.WeddingId == w && e.Change.Type == RsvpHandler.SeatingNeedsAttention);
        plan = (await owner.GetFromJsonAsync<PlanningSeatingDto>(seatingUrl))!;
        Assert.Equal(4, plan.Assignments.Count);
        Assert.Equal("DECLINED", plan.Places.Single(p => p.Id == familyPlaces[3]).Person!.AttendanceStatus);

        await Created(await guest.PostAsJsonAsync(individual.Url, new SubmitRsvp(0, "DECLINED")));
        await Created(await guest.PostAsJsonAsync(undecided.Url, new SubmitRsvp(0, "MAYBE", 2)));
        var over = await Read<RsvpDto>(await guest.PostAsJsonAsync(group.Url, await guest.AnswerFor(group.Url, 0, "ATTENDING", 3)));
        Assert.Equal(2, over.PartySize);
        Assert.Equal("EXTRA_PEOPLE", over.PendingRequest!.Reason);
        var row = Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=NEEDS_ACTION"))!.Items);
        Assert.True(row.PendingRequest);
        var seen = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{group.GuestId}/acknowledge", null));
        Assert.NotNull(seen.PendingRequest); // seeing an answer is not approval
        await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{over.PendingRequest.Id}/approve", null));
        Assert.Empty((await owner.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=NEEDS_ACTION"))!.Items);

        await Read<LockRsvpsResult>(await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [lockedGuest.GuestId])));
        var queued = await guest.PostAsJsonAsync(lockedGuest.Url, new SubmitRsvp(0, "ATTENDING", 1));
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        Assert.Equal(1, (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard"))!.NeedsAction.ChangeRequests);
        var request = Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests"))!.Items);
        await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{request.Id}/approve", null));

        var dashboard = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard"))!;
        Assert.Equal((30, 3, 1, 1, 25), (dashboard.Invitations.Invited, dashboard.Invitations.Attending, dashboard.Invitations.Maybe,
            dashboard.Invitations.Declined, dashboard.Invitations.NotResponded));
        Assert.Equal((7, 2, 73L), (dashboard.People.Expected, dashboard.People.Maybe, dashboard.Capacity.Remaining!.Value));
        Assert.Equal(0, dashboard.NeedsAction.Invitations);
        Assert.Equal(15, dashboard.BySide.Single(x => x.Side == "BRIDE").Invited);
        Assert.Equal(15, dashboard.BySide.Single(x => x.Side == "GROOM").Invited);
        Assert.Equal(25, (await owner.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>(
            $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=NOT_RESPONDED&pageSize=50"))!.TotalCount);
        Assert.Equal(4, await db.Set<SeatAssignment>().CountAsync(x => x.TableId == table.Id));
    });

    // ---------------- Guest03: submit / update / history ----------------

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task FirstAnswerThenChangesAppendOneImmutableHistoryRowPerConfirmedChange() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-happy", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "Anh Nam", people: 2);
        using var c = factory.CreateHttpsClient();

        var initial = (await c.GetFromJsonAsync<RsvpDto>(a.Url))!;
        Assert.Equal(("PENDING", (Guid?)null, 0, 0, 2, false, (string?)null),
            (initial.Status, initial.RsvpId, initial.Version, initial.PartySize, initial.MaxAllowedGuests, initial.Locked, initial.ThankYouMessage));
        Assert.Equal(new[] { RsvpPlaceStatus.Pending, RsvpPlaceStatus.Pending }, initial.Places.Select(p => p.Status).ToArray());
        Assert.Equal(("Anh Nam & Anh Nam – người 2", a.Main), (initial.RecipientName, initial.Participants[0].Id));

        var created = await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 2));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode); Assert.Null(created.Headers.Location);
        var first = (await created.Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.Equal(("ATTENDING", 2, 1, false, (string?)null),
            (first.Status, first.PartySize, first.Version, first.OverLimit, first.Message));
        Assert.StartsWith("Cảm ơn bạn đã xác nhận", first.ThankYouMessage);
        Assert.All(first.Places, p => Assert.Equal(RsvpPlaceStatus.Used, p.Status));
        var companion = first.Participants[1];
        Assert.Equal(("Anh Nam – người 2", "ATTENDING"), (companion.FullName, companion.AttendanceStatus));
        var h1 = Assert.Single(await History(db));
        Assert.Null(h1.OldStatus); Assert.Equal(("RSVP_SUBMITTED", "WEDDING_GUEST", a.GuestId), (h1.Reason, h1.ActorType, h1.ActorReceptionInvitationId!.Value));
        Assert.DoesNotContain(a.Token, h1.NewSnapshot); Assert.DoesNotContain(companion.FullName, h1.NewSnapshot);

        // One source of truth: the Guest Planning guest detail shows the RSVP answer of each person.
        var detail = await owner.GetFromJsonAsync<JsonElement>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/guests/{a.GuestId}");
        Assert.All(detail.GetProperty("places").EnumerateArray(), p =>
            Assert.Equal("ATTENDING", p.GetProperty("person").GetProperty("attendanceStatus").GetString()));
        var frozen = await HistoryFingerprint(db);

        await AssertProblem(HttpStatusCode.Conflict, "RSVP_ALREADY_EXISTS", await c.PostAsJsonAsync(a.Url, new SubmitRsvp(first.Version, "DECLINED")));
        var reduced = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, new SubmitRsvp(first.Version, "ATTENDING", 1)));
        Assert.Equal((1, "DECLINED"), (reduced.PartySize, reduced.Participants.Single(p => p.Id == companion.Id).AttendanceStatus));
        Assert.Equal(new[] { RsvpPlaceStatus.Used, RsvpPlaceStatus.Unused }, reduced.Places.Select(p => p.Status).ToArray());
        Assert.Equal(first.SubmittedAt, reduced.SubmittedAt);
        var same = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, new SubmitRsvp(reduced.Version, "ATTENDING", 1)));
        Assert.Equal(reduced.Version, same.Version); // no-op
        await AssertProblem(HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT", await c.PutAsJsonAsync(a.Url, new SubmitRsvp(first.Version, "DECLINED")));
        var declined = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, new SubmitRsvp(same.Version, "DECLINED")));
        Assert.Equal(("DECLINED", 0), (declined.Status, declined.PartySize));
        Assert.Contains("Rất tiếc", declined.ThankYouMessage);
        Assert.All(declined.Places, p => Assert.Equal(RsvpPlaceStatus.Unused, p.Status));
        var all = await History(db);
        Assert.Equal(3, all.Count); Assert.Equal(("ATTENDING", 1, "DECLINED", 0), (all[2].OldStatus, all[2].OldConfirmedPartySize!.Value, all[2].NewStatus, all[2].NewConfirmedPartySize));
        Assert.StartsWith(frozen, await HistoryFingerprint(db)); // earlier rows unchanged

        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [a.GuestId]))).IsSuccessStatusCode);
        // Couple route: answer on the guest's behalf by invitation id, recorded with a USER actor. The companion is reused.
        await Read<RsvpDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{a.GuestId}", new SubmitRsvp(declined.Version, "ATTENDING", 2)));
        var host = (await History(db)).Last();
        Assert.Equal(("USER", ownerId), (host.ActorType, host.ChangedBy!.Value));
        var byHost = (await owner.GetFromJsonAsync<RsvpDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{a.GuestId}"))!;
        Assert.Equal((2, 2), (byHost.PartySize, byHost.Participants.Count));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PeopleWhoStayHomeKeepAnUnusedPlaceAndCanComeLater() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        // RSVP DOC: family of 4, three come → 3 people attending, 4 places, place 4 UNUSED and its person DECLINED.
        var w = await Wedding(setup, ownerId, "rsvp-places", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var an = await Party(db, owner, w, "Nguyễn Văn An", people: 4);
        using var c = factory.CreateHttpsClient();
        var first = await Created(await c.PostAsJsonAsync(an.Url, await c.AnswerFor(an.Url, 0, "ATTENDING", 3)));
        Assert.Equal((3, 4, 4), (first.PartySize, first.Participants.Count, first.Places.Count));
        Assert.Equal(new[] { "USED", "USED", "USED", "UNUSED" }, first.Places.Select(p => p.Status).ToArray());
        Assert.Equal("DECLINED", first.Participants.Single(x => x.Id == first.Places[3].Id).AttendanceStatus);
        Assert.Equal(4, await db.Set<Guest>().CountAsync(x => x.ReceptionInvitationId == an.GuestId)); // nobody is invented or removed
        var detail = await owner.GetFromJsonAsync<JsonElement>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/guests/{an.GuestId}");
        Assert.Equal("DECLINED", detail.GetProperty("places")[3].GetProperty("person").GetProperty("attendanceStatus").GetString());

        // Later the fourth person comes after all: the same place is used again, no new place is created.
        var later = await Read<RsvpDto>(await c.PutAsJsonAsync(an.Url, new SubmitRsvp(first.Version, "ATTENDING", 4)));
        Assert.Equal((4, 4), (later.PartySize, later.Places.Count));
        Assert.All(later.Places, p => Assert.Equal(RsvpPlaceStatus.Used, p.Status));
        Assert.Equal(first.Participants.Select(x => x.Id), later.Participants.Select(x => x.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MaybeTakesNoPlaceIsCountedApartAndALaterYesIsCountedEvenOverCapacity() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        // Meeting 26/10: "Phân vân" is not counted in the capacity, only shown as "Phân vân: n người".
        var w = await Wedding(setup, ownerId, "rsvp-maybe", 4);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "Mai", people: 2); var b = await Party(db, owner, w, "Bảo", people: 2);
        using var c = factory.CreateHttpsClient();
        var maybe = await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "MAYBE", 2)));
        Assert.Equal(("MAYBE", 2, false), (maybe.Status, maybe.PartySize, maybe.OverLimit));
        Assert.Contains("đổi câu trả lời", maybe.ThankYouMessage);
        Assert.All(maybe.Places, p => Assert.Equal(RsvpPlaceStatus.Pending, p.Status));
        Assert.Equal(2, maybe.Participants.Count);
        Assert.All(maybe.Participants, p => Assert.Equal("MAYBE", p.AttendanceStatus));
        Assert.Equal(0, await Confirmed(db, w));

        await Created(await c.PostAsJsonAsync(b.Url, new SubmitRsvp(0, "ATTENDING", 2)));
        var dashboard = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard"))!;
        Assert.Equal((1, 1, 2, 2), (dashboard.Invitations.Maybe, dashboard.Invitations.Attending, dashboard.People.Maybe, dashboard.People.Expected));
        Assert.False(dashboard.Capacity.MaybeMayExceed); // both invitations already have reserved places

        // Mai now says yes for 2 although only 1 place is left: both are counted, the couple only sees a capacity warning.
        var yes = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, new SubmitRsvp(maybe.Version, "ATTENDING", 2)));
        Assert.Equal(("ATTENDING", 2, false, (string?)null), (yes.Status, yes.PartySize, yes.OverLimit, yes.Message));
        Assert.Equal(4, await Confirmed(db, w));
        var capacity = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard"))!.Capacity;
        Assert.Equal((4, 4L, 0L, false, 0L), (capacity.Max, capacity.Expected, capacity.Remaining, capacity.OverCapacity, capacity.OverBy));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AdditionalPeopleWaitForApprovalEvenWithinTheLegacyPlusOneThreshold() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-plus-one", 100);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvp-settings", new SaveRsvpSettings(0)));
        var party = await Party(db, owner, w, "Lan");
        using var c = factory.CreateHttpsClient();
        var pending = await Read<RsvpDto>(await c.PostAsJsonAsync(party.Url, await c.AnswerFor(party.Url, 0, "ATTENDING", 2)));
        Assert.Equal((1, 1), (pending.PartySize, pending.Places.Count));
        Assert.Equal("EXTRA_PEOPLE", pending.PendingRequest!.Reason);
        var seen = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{party.GuestId}/acknowledge", null));
        Assert.Equal(1, seen.PartySize);
        Assert.NotNull(seen.PendingRequest);
        var approved = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{pending.PendingRequest.Id}/approve", null));
        Assert.Equal((2, 2), (approved.PartySize, approved.MaxAllowedGuests));
        Assert.Null(approved.PendingRequest);
        var more = await Read<RsvpDto>(await c.PutAsJsonAsync(party.Url, await c.AnswerFor(party.Url, approved.Version, "ATTENDING", 4)));
        Assert.Equal(2, more.PartySize);
        var rejected = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{more.PendingRequest!.Id}/reject", null));
        Assert.Equal(2, rejected.PartySize);
        Assert.Null(rejected.PendingRequest);
        Assert.True((await c.GetFromJsonAsync<RsvpDto>(party.Url))!.ChangeRejected);
        Assert.Equal(2, await Confirmed(db, w));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WalkInsAddedAtReceptionAreCountedInTheExpectedPeople() => WithApi(async (db, factory, owner, ownerId) =>
    {
        // Cohost04 walk-ins are planning people with ATTENDING, so RSVP counts them (the old walk_ins table is not used).
        var w = await Wedding(db, ownerId, "rsvp-walkin-capacity", 5);
        var policy = await ReceptionFixture.Add(db, await db.Weddings.SingleAsync(x => x.Id == w),
            ReceptionRsvpPolicy.CheckInOptional, true);
        await using var scoped = ReceptionFixture.Scoped(db, policy);
        var a = await Party(scoped, owner, w, "A", people: 2);
        using var walkIn = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{w}/receptions/{policy.ReceptionId}/guest-planning/walk-ins")
        { Content = JsonContent.Create(new InviteMe.Application.Features.Guests.Reception.AddWalkIn(null, "Khách vãng lai", 2, Names: ["Bạn khách vãng lai"])) };
        walkIn.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var walkInResponse = await owner.SendAsync(walkIn);
        Assert.True(walkInResponse.IsSuccessStatusCode, await walkInResponse.Content.ReadAsStringAsync());
        using var c = factory.CreateHttpsClient();
        var answer = await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 2)));
        Assert.Equal(2, answer.PartySize);
        var dashboard = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{policy.ReceptionId}/rsvps/dashboard"))!;
        Assert.Equal((5, 4L, 1L, false, 0L), (dashboard.Capacity.Max, dashboard.Capacity.Expected, dashboard.Capacity.Remaining,
            dashboard.Capacity.OverCapacity, dashboard.Capacity.OverBy));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AFullWeddingAcceptsReservedPeopleButRejectsHostAllocationOfExtras() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-slots", 5);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A", people: 2); var b = await Party(db, owner, w, "B", people: 2); var z = await Party(db, owner, w, "Z");
        using var c = factory.CreateHttpsClient();
        await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 2)));
        await Created(await c.PostAsJsonAsync(b.Url, new SubmitRsvp(0, "ATTENDING", 2)));
        var rz = await Created(await c.PostAsJsonAsync(z.Url, new SubmitRsvp(0, "ATTENDING", 1)));
        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [z.GuestId]))).IsSuccessStatusCode);
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "RECEPTION_CAPACITY_EXCEEDED", await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{z.GuestId}",
            await owner.AnswerFor($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{z.GuestId}", rz.Version, "ATTENDING", 2, source: RsvpSource.Phone)));
        Assert.Equal(5, await Confirmed(db, w));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AfterTheDeadlineOrALockGuestChangesWaitForTheHosts() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        // Couple06 + committee Q4: after the deadline (or when the couple locks a guest / a group) the guest can only send a
        // change request; numbers change only when the couple approves it.
        var w = await Wedding(setup, ownerId, "rsvp-lock", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A", people: 2);
        using var c = factory.CreateHttpsClient();
        var first = await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 2)));
        var reception = await db.Set<Domain.Weddings.WeddingReception>().SingleAsync(x => x.Id == db.CurrentReceptionId);
        reception.ConfigureRsvp(reception.RsvpOpensAt, DateTimeOffset.UtcNow.AddSeconds(-10), false, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();

        var late = await c.PutAsJsonAsync(a.Url, new SubmitRsvp(first.Version, "ATTENDING", 1));
        Assert.Equal(HttpStatusCode.Accepted, late.StatusCode);
        var queued = (await late.Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.Equal((first.Version, 2, true), (queued.Version, queued.PartySize, queued.Locked));
        Assert.Contains("sau hạn xác nhận", queued.Message);
        Assert.Equal(("DEADLINE_PASSED", "PENDING"), (queued.PendingRequest!.Reason, queued.PendingRequest.Status));
        var newer = (await (await c.PutAsJsonAsync(a.Url, new SubmitRsvp(first.Version, "DECLINED"))).Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.Equal("DECLINED", newer.PendingRequest!.Change.Decision); // the latest change replaces the older request
        Assert.Equal(1, await db.Set<RsvpResponseHistory>().CountAsync());

        var requests = (await owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests"))!;
        var request = Assert.Single(requests.Items);
        Assert.Equal(("A & A – người 2", "DECLINED"), (request.RecipientName, request.Change.Decision));
        Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests?status=SUPERSEDED"))!.Items);
        var applied = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{request.Id}/approve", null));
        Assert.Equal(("DECLINED", 0, (RsvpRequestDto?)null), (applied.Status, applied.PartySize, applied.PendingRequest));
        Assert.Equal(("RSVP_CHANGE_APPROVED", "USER"), ((await History(db)).Last().Reason, (await History(db)).Last().ActorType));
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "REQUEST_NOT_PENDING", await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{request.Id}/approve", null));

        // Rejecting keeps the RSVP as it is.
        var again = (await (await c.PutAsJsonAsync(a.Url, new SubmitRsvp(applied.Version, "ATTENDING", 1))).Content.ReadFromJsonAsync<RsvpDto>())!;
        var rejected = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{again.PendingRequest!.Id}/reject", null));
        Assert.Equal(("DECLINED", (RsvpRequestDto?)null), (rejected.Status, rejected.PendingRequest));
        var told = (await c.GetFromJsonAsync<RsvpDto>(a.Url))!;
        Assert.True(told.ChangeRejected);
        Assert.Contains("chưa thể áp dụng thay đổi", told.Message);
        Assert.Contains("vẫn được giữ nguyên", told.Message);

        // Sending the rejected change again is a new request, not "nothing changed".
        var retried = await c.PutAsJsonAsync(a.Url, new SubmitRsvp(told.Version, "ATTENDING", 1));
        Assert.Equal(HttpStatusCode.Accepted, retried.StatusCode);
        var waiting = (await retried.Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.False(waiting.ChangeRejected); // the new request replaces the old notice
        Assert.NotNull(waiting.PendingRequest);

        // The couple locks a whole group before the deadline: the group's guests can only send requests; the couple still edits directly.
        var open = await Wedding(setup, ownerId, "rsvp-lock-group", 10);
        await using var openDb = await ReceptionFixture.ForWedding(setup, open);
        var request2 = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/guest-planning/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new PlanningRow(2, "Nhà gái 1", Group: GuestGroupKind.RELATIVES),
                new PlanningRow(3, "Nhà gái 2", Group: GuestGroupKind.RELATIVES)]))
        };
        request2.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await Read<PlanningImportResult>(await owner.SendCheckedImportAsync(request2));
        var group = GuestGroupKind.RELATIVES;
        var locked = await Read<LockRsvpsResult>(await owner.PutAsJsonAsync($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, Group: group)));
        Assert.Equal(2, locked.Affected);
        var g1 = await Seed(openDb, imported.Items[0].GuestId);
        Assert.Equal(HttpStatusCode.Accepted, (await c.PostAsJsonAsync(g1.Url, new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);
        var firstAnswer = (await c.GetFromJsonAsync<RsvpDto>(g1.Url))!;
        Assert.True(firstAnswer.Locked);
        // Rejecting the very first answer: there is no earlier answer to keep, so the text must not claim one.
        await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/requests/{firstAnswer.PendingRequest!.Id}/reject", null));
        var neverSaved = (await c.GetFromJsonAsync<RsvpDto>(g1.Url))!;
        Assert.Equal((true, (Guid?)null), (neverSaved.ChangeRejected, neverSaved.RsvpId));
        Assert.DoesNotContain("giữ nguyên", neverSaved.Message);
        Assert.Equal(HttpStatusCode.Accepted, (await c.PostAsJsonAsync(g1.Url, new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);
        // The couple entering the answer directly closes the guest's waiting request: it no longer counts as pending.
        var direct = await Read<RsvpDto>(await owner.PutAsJsonAsync($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/{g1.GuestId}", new SubmitRsvp(0, "ATTENDING", 1, Source: RsvpSource.Phone)));
        Assert.Null(direct.PendingRequest);
        Assert.Empty((await owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/requests"))!.Items);
        var closed = Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/requests?status=SUPERSEDED"))!.Items);
        Assert.Equal(g1.GuestId, closed.GuestId);
        Assert.Equal(2, (await Read<LockRsvpsResult>(await owner.PutAsJsonAsync($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/locks", new LockRsvps(false, Group: group)))).Affected);
        var g2 = await Seed(openDb, imported.Items[1].GuestId);
        Assert.Equal(HttpStatusCode.Created, (await c.PostAsJsonAsync(g2.Url, new SubmitRsvp(0, "ATTENDING", 1))).StatusCode);

        // A request saved before the switch to "number of people" (participantIds / plusOnes) is still listed, but its extra person needs a name.
        var legacy = await Party(openDb, owner, open, "Khách cũ");
        openDb.Add(RsvpChangeRequest.Create(open, legacy.GuestId,
            $$"""{"expectedVersion":0,"decision":"ATTENDING","participantIds":["{{legacy.Main}}"],"plusOnes":["Bạn"]}""", "LOCKED", DateTimeOffset.UtcNow));
        await openDb.SaveChangesAsync();
        var old = Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpRequestDto>>($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/requests"))!.Items);
        Assert.Equal(("ATTENDING", (int?)2), (old.Change.Decision, old.Change.PartySize));
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "RSVP_COMPANION_NAME_REQUIRED", await owner.PostAsync($"/api/weddings/{open}/receptions/{openDb.CurrentReceptionId}/rsvps/requests/{old.Id}/approve", null));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task InvalidRequestsWriteNothing() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-invalid", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A", people: 2);
        using var c = factory.CreateHttpsClient();
        foreach (var body in new object[]
                 {
                     new SubmitRsvp(0, "DECLINED", 2), new SubmitRsvp(0, "ATTENDING"), new SubmitRsvp(0, "ATTENDING", 0), new SubmitRsvp(0, "MAYBE"),
                     new SubmitRsvp(0, "PENDING", 1), new SubmitRsvp(-1, "ATTENDING", 1), new SubmitRsvp(0, "ATTENDING", 51),
                     new SubmitRsvp(0, "ATTENDING", 1, Note: new string('x', 501)), new SubmitRsvp(0, "ATTENDING", 1, DietaryNote: new string('x', 201)),
                     new { expectedVersion = 0, decision = "ATTENDING", participantIds = new[] { a.Main } } // the old form fields are refused
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync(a.Url, body)).StatusCode);
        await AssertProblem(HttpStatusCode.NotFound, "INVITATION_UNAVAILABLE", await c.GetAsync("/api/rsvp/" + new string('a', 64)));
        await AssertProblem(HttpStatusCode.NotFound, "INVITATION_UNAVAILABLE", await c.GetAsync("/api/rsvp/not-a-token"));
        await AssertProblem(HttpStatusCode.NotFound, "RSVP_NOT_FOUND", await c.PutAsJsonAsync(a.Url, new SubmitRsvp(0, "DECLINED")));
        await AssertProblem(HttpStatusCode.Conflict, "CONCURRENCY_CONFLICT", await c.PostAsJsonAsync(a.Url, new SubmitRsvp(1, "ATTENDING", 1)));
        Assert.Equal(0, await db.Set<RsvpResponse>().CountAsync()); Assert.Equal(0, await db.Set<RsvpResponseHistory>().CountAsync());
        Assert.Equal(2, await db.Set<Guest>().CountAsync(x => x.ReceptionInvitationId == a.GuestId));

        // A closed wedding gives the same 404 as an unknown token (same rule as GET /api/guest-invitations/{token}).
        var closed = await Wedding(setup, ownerId, "rsvp-closed", 10);
        await using var closedDb = await ReceptionFixture.ForWedding(setup, closed);
        var z = await Party(closedDb, owner, closed, "Z");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync(z.Url)).StatusCode);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.weddings SET status='CANCELLED' WHERE id={closed}");
        await AssertProblem(HttpStatusCode.NotFound, "INVITATION_UNAVAILABLE", await c.GetAsync(z.Url));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NotesAndDietaryNotesAreSavedWithoutRsvpHistory() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-notes", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A", people: 2);
        using var c = factory.CreateHttpsClient();
        var first = await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 2, Note: "  Xin bàn gần sân khấu  ", DietaryNote: "Ăn chay")));
        Assert.Equal(("Xin bàn gần sân khấu", "Ăn chay"), (first.Note, first.DietaryNote));
        Assert.Equal(1, await db.Set<RsvpResponseHistory>().CountAsync());
        Assert.DoesNotContain("chay", (await History(db)).Single().NewSnapshot, StringComparison.OrdinalIgnoreCase);

        // Only notes change → saved, version advances, no RSVP history row.
        var changed = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, new SubmitRsvp(first.Version, "ATTENDING", 2, Note: "Đi xe riêng")));
        Assert.Equal(("Đi xe riêng", first.Version + 1, "Ăn chay"), (changed.Note, changed.Version, changed.DietaryNote)); // omitted = unchanged
        Assert.Equal(1, await db.Set<RsvpResponseHistory>().CountAsync());
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Action == "RSVP_UPDATED");
        Assert.Equal(a.GuestId, JsonDocument.Parse(audit.Metadata!).RootElement.GetProperty("guestId").GetGuid());

        // Empty note / blank dietary note clear them.
        var cleared = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, new SubmitRsvp(changed.Version, "ATTENDING", 2, Note: "", DietaryNote: " ")));
        Assert.Equal(((string?)null, (string?)null), (cleared.Note, cleared.DietaryNote));
        Assert.Equal(0, await db.Set<Guest>().CountAsync(x => x.DietaryNote != null));
        var again = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, new SubmitRsvp(cleared.Version, "ATTENDING", 2, Note: "")));
        Assert.Equal(cleared.Version, again.Version); // nothing to change → no-op
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task HistoryIsAppendOnlyAndFailedWritesRollBack() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-guards", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A"); var d = await Party(db, owner, w, "D");
        using var c = factory.CreateHttpsClient();
        var first = await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 1)));
        var frozen = await HistoryFingerprint(db); var audits = await db.AuditLogs.CountAsync();
        foreach (var sql in new[] { "UPDATE inviteme.rsvp_response_history SET reason = 'x'", "DELETE FROM inviteme.rsvp_response_history", "TRUNCATE inviteme.rsvp_response_history" })
            Assert.Equal(PostgresErrorCodes.RestrictViolation, (await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql))).SqlState);

        // Failing history / person inserts: RSVP, people, places, notes, history and audit all roll back.
        foreach (var (table, call) in new (string, Func<Task<HttpResponseMessage>>)[]
                 {
                     ("rsvp_response_history", () => c.PutAsJsonAsync(a.Url, new SubmitRsvp(first.Version, "DECLINED", Note: "x"))),
                     ("guests", async () => await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{a.GuestId}", await owner.AnswerFor($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{a.GuestId}", first.Version, "ATTENDING", 2, source: RsvpSource.Phone))),
                     ("guests", async () => await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{d.GuestId}", await owner.AnswerFor($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{d.GuestId}", 0, "ATTENDING", 2, source: RsvpSource.Phone)))
                 })
        {
            // Table names are fixed test constants (not user input).
            var install = "CREATE FUNCTION inviteme.test_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'simulated failure'; END; $$; " +
                "CREATE TRIGGER trg_test_fail BEFORE INSERT ON inviteme." + table + " FOR EACH ROW EXECUTE FUNCTION inviteme.test_fail();";
            var remove = "DROP TRIGGER trg_test_fail ON inviteme." + table + "; DROP FUNCTION inviteme.test_fail();";
            await db.Database.ExecuteSqlRawAsync(install);
            if (table == "guests")
            {
                foreach (var id in new[] { a.GuestId, d.GuestId })
                    if (!await db.Set<InvitationRsvpLock>().AnyAsync(x => x.ReceptionInvitationId == id))
                        db.Add(InvitationRsvpLock.Create(w, id, ownerId, DateTimeOffset.UtcNow));
                await db.SaveChangesAsync();
            }
            var failed = await call();
            await db.Database.ExecuteSqlRawAsync(remove);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.DoesNotContain("simulated", await failed.Content.ReadAsStringAsync());
        }
        var state = (await c.GetFromJsonAsync<RsvpDto>(a.Url))!;
        Assert.Equal((first.Version, "ATTENDING", 1, (string?)null, 1, 1), (state.Version, state.Status, state.PartySize, state.Note, state.Participants.Count, state.Places.Count));
        Assert.Equal(0, await db.Set<RsvpResponse>().CountAsync(x => x.ReceptionInvitationId == d.GuestId));
        Assert.Equal(("PENDING", 1), ((await db.Set<Guest>().AsNoTracking().SingleAsync(x => x.ReceptionInvitationId == d.GuestId)).AttendanceStatus,
            await db.Set<Guest>().CountAsync(x => x.ReceptionInvitationId == d.GuestId)));
        Assert.Equal(frozen, await HistoryFingerprint(db)); Assert.Equal(audits, await db.AuditLogs.CountAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SeatedPlacesThatStopBeingUsedKeepTheSeatAndAreFlaggedForTheHost() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        // Couple06 / committee Q8: family of 4 seated at table T1, only 3 come → seat 4 stays (red for the couple), never removed.
        var w = await Wedding(setup, ownerId, "rsvp-seat-flag", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var an = await Party(db, owner, w, "Bác An", people: 4);
        var events = new RecordingPublisher();
        await using var app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IPlanningChangePublisher>(); s.AddSingleton<IPlanningChangePublisher>(events);
        }));
        using var c = app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = w, Name = "Bàn 1", Capacity = 10 }; db.Add(table);
        var places = await db.Set<Guest>().AsNoTracking().Where(x => x.ReceptionInvitationId == an.GuestId).OrderBy(x => x.InvitationOrder).ToListAsync();
        db.AddRange(places.Select((p, i) => new SeatAssignment { GuestId = p.Id, TableId = table.Id, SeatNumber = i + 1 }));
        await db.SaveChangesAsync();

        var first = await Created(await c.PostAsJsonAsync(an.Url, await c.AnswerFor(an.Url, 0, "ATTENDING", 3)));
        Assert.Contains(events.Changes, x => (x.WeddingId, x.Change.Type, x.Change.EntityId, x.Change.Version) == (w, RsvpHandler.RsvpChanged, an.GuestId, (int?)1));
        Assert.Contains(events.Changes, x => x.Change.Type == RsvpHandler.SeatingNeedsAttention && x.WeddingId == w);
        Assert.Equal(4, await db.Set<SeatAssignment>().CountAsync(x => x.TableId == table.Id)); // seat 4 kept
        var flag = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Action == "SEAT_NEEDS_ATTENTION");
        Assert.Equal(("seat_assignments", places[3].Id), (flag.EntityType, flag.EntityId));

        // One fewer later: the companion with the highest number stops attending, his seat is flagged too, still not removed.
        var second = first.Participants[2].Id;
        var two = await Read<RsvpDto>(await c.PutAsJsonAsync(an.Url, await c.AnswerFor(an.Url, first.Version, "ATTENDING", 2)));
        Assert.Equal("DECLINED", two.Participants.Single(p => p.Id == second).AttendanceStatus);
        var flags = await db.AuditLogs.AsNoTracking().Where(x => x.Action == "SEAT_NEEDS_ATTENTION").OrderBy(x => x.CreatedAt).ToListAsync();
        Assert.Equal(2, flags.Count);
        Assert.Equal(new Guid?[] { places[3].Id, second }.Order(), flags.Select(f => (Guid?)f.EntityId).Order());
        // Switching to MAYBE: the two seats in use are flagged (now PENDING); seats already unused are not flagged again.
        await Read<RsvpDto>(await c.PutAsJsonAsync(an.Url, await c.AnswerFor(an.Url, two.Version, "MAYBE", 2)));
        Assert.Equal(4, await db.AuditLogs.CountAsync(x => x.Action == "SEAT_NEEDS_ATTENTION"));
        Assert.Equal(4, await db.Set<SeatAssignment>().CountAsync(x => x.TableId == table.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AnswerSourceIsRecordedForHostEntriesAndRejectedOnTheGuestLink() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        // Committee Q6: the couple enters answers received by phone/chat/in person; the source is kept in the audit log.
        var w = await Wedding(setup, ownerId, "rsvp-source", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A"); var b = await Party(db, owner, w, "B");
        using var c = factory.CreateHttpsClient();
        await AssertProblem(HttpStatusCode.BadRequest, "VALIDATION_FAILED", await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 1, Source: RsvpSource.Phone)));
        await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 1)));
        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [b.GuestId]))).IsSuccessStatusCode);
        var host = $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{b.GuestId}";
        await AssertProblem(HttpStatusCode.BadRequest, "VALIDATION_FAILED", await owner.PutAsJsonAsync(host, new SubmitRsvp(0, "ATTENDING", 1, Source: "FAX")));
        await Read<RsvpDto>(await owner.PutAsJsonAsync(host, new SubmitRsvp(0, "ATTENDING", 1, Source: RsvpSource.Phone)));
        var sources = await db.AuditLogs.AsNoTracking().Where(x => x.EntityType == "rsvp_responses").OrderBy(x => x.CreatedAt)
            .Select(x => new { x.ActorType, x.Metadata }).ToListAsync();
        Assert.Equal(2, sources.Count);
        var guestLink = JsonDocument.Parse(sources[0].Metadata!).RootElement;
        Assert.Equal(("SYSTEM", RsvpSource.GuestLink, a.GuestId), (sources[0].ActorType, guestLink.GetProperty("source").GetString(), guestLink.GetProperty("guestId").GetGuid()));
        Assert.Equal(("USER", RsvpSource.Phone), (sources[1].ActorType, JsonDocument.Parse(sources[1].Metadata!).RootElement.GetProperty("source").GetString()));
    });

    // ---------------- concurrency ----------------

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ConcurrentApprovalsCannotAllocateTheSameRemainingPlaceTwice() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-race", 153);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var filler = await Party(db, owner, w, "FILL");
        var a = await Party(db, owner, w, "A"); var b = await Party(db, owner, w, "B");
        var c2 = await Party(db, owner, w, "C", people: 2);
        var fillerInvitation = await db.Set<ReceptionInvitation>().SingleAsync(x => x.Id == filler.GuestId);
        foreach (var member in fillerInvitation.Members) member.AttendanceStatus = "ATTENDING";
        db.AddRange(Enumerable.Range(2, 147).Select(position => new Guest { Id = Guid.NewGuid(), WeddingId = w,
            ReceptionInvitationId = fillerInvitation.Id, InvitationOrder = position,
            FullName = $"Filler {position}", AttendanceStatus = "ATTENDING" }));
        await db.SaveChangesAsync();
        using var ca = factory.CreateHttpsClient(); using var cb = factory.CreateHttpsClient();
        var ra = await Read<RsvpDto>(await ca.PostAsJsonAsync(a.Url, await ca.AnswerFor(a.Url, 0, "ATTENDING", 2)));
        var rb = await Read<RsvpDto>(await cb.PostAsJsonAsync(b.Url, await cb.AnswerFor(b.Url, 0, "ATTENDING", 2)));
        var approvals = await Task.WhenAll(
            owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{ra.PendingRequest!.Id}/approve", null),
            owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{rb.PendingRequest!.Id}/approve", null));
        Assert.Single(approvals, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(approvals, r => r.StatusCode == HttpStatusCode.UnprocessableEntity);
        Assert.Equal(151, await Confirmed(db, w));
        var twice = await Task.WhenAll(ca.PostAsJsonAsync(c2.Url, new SubmitRsvp(0, "ATTENDING", 2)), cb.PostAsJsonAsync(c2.Url, new SubmitRsvp(0, "ATTENDING", 1)));
        Assert.Single(twice, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Single(twice, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(1, await db.Set<RsvpResponseHistory>().CountAsync(x => db.Set<RsvpResponse>().Any(r => r.Id == x.RsvpId && r.ReceptionInvitationId == c2.GuestId)));
    });

    // ---------------- Couple06: dashboard ----------------

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DashboardCountsFiltersListsNonRespondersAndExports() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-dashboard", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new PlanningRow(2, "Anh Nam", Side: "GROOM").Named(2),
                new PlanningRow(3, "Chị Lan", Side: "BRIDE"),
                new PlanningRow(4, "Cô Hoa", Side: "BRIDE", Phone: "0901234567"),
                new PlanningRow(5, "Bạn Hùng", Side: "GROOM"),
                new PlanningRow(6, "Cô Mai", Side: "BRIDE").Named(3)]))
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var items = (await Read<PlanningImportResult>(await owner.SendCheckedImportAsync(request))).Items;
        var (nam, lan, hoa, hung, mai) = (await Seed(db, items[0].GuestId), await Seed(db, items[1].GuestId), await Seed(db, items[2].GuestId),
            await Seed(db, items[3].GuestId), await Seed(db, items[4].GuestId));
        using var c = factory.CreateHttpsClient();
        await Created(await c.PostAsJsonAsync(nam.Url, new SubmitRsvp(0, "ATTENDING", 2, Note: "Gần sân khấu", DietaryNote: "Ăn chay")));
        await Created(await c.PostAsJsonAsync(lan.Url, new SubmitRsvp(0, "DECLINED")));
        await Read<RsvpDto>(await c.PostAsJsonAsync(hung.Url, await c.AnswerFor(hung.Url, 0, "ATTENDING", 2, note: "=1+1"))); // plus-one limit 0 → over the threshold
        await Created(await c.PostAsJsonAsync(mai.Url, new SubmitRsvp(0, "MAYBE", 3)));
        // Cô Hoa has not answered.

        var all = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard"))!;
        Assert.Equal((5, 2, 1, 1, 1, 60.0m), (all.Invitations.Invited, all.Invitations.Attending, all.Invitations.Maybe,
            all.Invitations.Declined, all.Invitations.NotResponded, all.Invitations.ResponseRate));
        Assert.Equal((1, 0, 1), (all.NeedsAction.Invitations, all.NeedsAction.OverLimit, all.NeedsAction.ChangeRequests));
        Assert.Equal((3, 1, 3), (all.People.Expected, all.People.Companions, all.People.Maybe));
        Assert.Equal((10, 3L, 7L, false, 0L, false), (all.Capacity.Max!.Value, all.Capacity.Expected, all.Capacity.Remaining!.Value,
            all.Capacity.OverCapacity, all.Capacity.OverBy, all.Capacity.MaybeMayExceed));
        Assert.Equal((1, 2), (all.Notes.InvitationsWithDietaryNote, all.Notes.InvitationsWithNote));
        Assert.Equal(new RsvpNoteCount("Ăn chay", 1), Assert.Single(all.Notes.TopDietaryNotes));
        Assert.Equal(new[] { new RsvpSideStats("BRIDE", 3, 2, 0), new RsvpSideStats("GROOM", 2, 2, 3) }, all.BySide.ToArray());
        var bride = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard?side=BRIDE"))!;
        Assert.Equal((3, 1), (bride.Invitations.Invited, bride.Invitations.NotResponded));
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard?side=LEFT")).StatusCode);

        // Who still has to answer (Guest05 / committee Q6): the couple reminds them.
        var notAnswered = (await owner.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=NOT_RESPONDED"))!;
        var row = Assert.Single(notAnswered.Items);
        Assert.Equal((hoa.GuestId, "NOT_RESPONDED", "0901234567"), (row.GuestId, row.RsvpStatus, row.Phone));
        var namRow = Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?search=nam"))!.Items);
        Assert.Equal((nam.GuestId, 2, 2, "Ăn chay"), (namRow.GuestId, namRow.People, namRow.MaxAllowedGuests, namRow.DietaryNote));
        var maiRow = Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=MAYBE"))!.Items);
        Assert.Equal((mai.GuestId, 3), (maiRow.GuestId, maiRow.MaybePeople));
        var hungRow = Assert.Single((await owner.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=NEEDS_ACTION"))!.Items);
        Assert.Equal((hung.GuestId, 1, 1, false, true), (hungRow.GuestId, hungRow.People, hungRow.MaxAllowedGuests, hungRow.OverLimit, hungRow.NeedsAction));
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=WAITING")).StatusCode);

        // A co-host with RSVP_VIEW but no GUEST_VIEW sees the numbers but not phone/email.
        using var viewer = await SignIn(factory, "dash-viewer");
        await CoHostPermissionTests.AddCoHostAsync(owner, viewer, w, "RSVP_VIEW");
        Assert.Null(Assert.Single((await viewer.GetFromJsonAsync<PagedResult<RsvpGuestRowDto>>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/guests?status=NOT_RESPONDED"))!.Items).Phone);

        // Export for Excel: UTF-8 BOM, one line per invitation, formula injection neutralised, contacts only with GUEST_VIEW.
        var export = await owner.GetAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/export");
        Assert.Equal("application/octet-stream", export.Content.Headers.ContentType!.MediaType); // not text/*: Swagger UI keeps the BOM
        var bytes = await export.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var lines = System.Text.Encoding.UTF8.GetString(bytes[3..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(6, lines.Length); // header + 5 invitations
        Assert.Contains(lines, l => l.Contains(",'=1+1,"));
        Assert.Contains("Số điện thoại", lines[0]);
        Assert.DoesNotContain("Số điện thoại", System.Text.Encoding.UTF8.GetString(await viewer.GetByteArrayAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard/export")));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SeatedPartyThatGrowsIsFlaggedForSeating() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        // Main-sheet edge case: a seated guest later brings more people → the new place has no seat and the couple is warned.
        var w = await Wedding(setup, ownerId, "rsvp-grow", 10);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A");
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvp-settings", new SaveRsvpSettings(0)));
        using var c = factory.CreateHttpsClient();
        var first = await Created(await c.PostAsJsonAsync(a.Url, new SubmitRsvp(0, "ATTENDING", 1)));
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = w, Name = "Bàn 1", Capacity = 10 }; db.Add(table);
        var place = await db.Set<Guest>().AsNoTracking().SingleAsync(x => x.ReceptionInvitationId == a.GuestId);
        db.Add(new SeatAssignment { GuestId = place.Id, TableId = table.Id, SeatNumber = 1 }); await db.SaveChangesAsync();

        var grown = await Read<RsvpDto>(await c.PutAsJsonAsync(a.Url, await c.AnswerFor(a.Url, first.Version, "ATTENDING", 2)));
        Assert.Equal((1, 1), (grown.PartySize, grown.Places.Count));
        Assert.False(await db.AuditLogs.AnyAsync(x => x.Action == "SEAT_NEEDS_ATTENTION"));
        grown = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{grown.PendingRequest!.Id}/approve", null));
        Assert.Equal((2, 2), (grown.PartySize, grown.Places.Count));
        var grew = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.Action == "RSVP_EXTRA_GUESTS_ADDED");
        Assert.Equal(("reception_invitations", a.GuestId), (grew.EntityType, grew.EntityId));
        Assert.Equal(1, JsonDocument.Parse(grew.Metadata!).RootElement.GetProperty("addedGuests").GetInt32());
        Assert.Equal(0, await db.Set<SeatAssignment>().CountAsync(x => x.GuestId == grown.Places[1].Id)); // RSVP never seats people
    });

    // ---------------- Security / API surface ----------------

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task HostRoutesRequireTheRightWeddingPermission() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rsvp-perm", 5);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var a = await Party(db, owner, w, "A");
        var other = await Wedding(setup, ownerId, "rsvp-perm-other", 5);
        await using var otherDb = await ReceptionFixture.ForWedding(setup, other);
        using var viewer = await SignIn(factory, "viewer"); using var outsider = await SignIn(factory, "outsider");
        using var anonymous = factory.CreateHttpsClient();
        await CoHostPermissionTests.AddCoHostAsync(owner, viewer, w, "RSVP_VIEW");
        var url = $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{a.GuestId}"; var body = new SubmitRsvp(0, "ATTENDING", 1);

        foreach (var read in new[] { url, $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests", $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvp-settings" })
            Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(read)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync(url, body)).StatusCode); // needs GUEST_EDIT
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync(url + "/acknowledge", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvp-settings", new SaveRsvpSettings(0))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [a.GuestId]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);
        await AssertProblem(HttpStatusCode.NotFound, "GUEST_NOT_FOUND", await owner.GetAsync($"/api/weddings/{other}/receptions/{otherDb.CurrentReceptionId}/rsvps/{a.GuestId}")); // other wedding
        await AssertProblem(HttpStatusCode.NotFound, "GUEST_NOT_FOUND", await owner.PostAsync($"/api/weddings/{other}/receptions/{otherDb.CurrentReceptionId}/rsvps/{a.GuestId}/acknowledge", null));
        await AssertProblem(HttpStatusCode.NotFound, "GUEST_NOT_FOUND", await owner.PutAsJsonAsync($"/api/weddings/{other}/receptions/{otherDb.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [a.GuestId])));
        Assert.Equal(0, await db.Set<RsvpResponse>().CountAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OpenApiDocumentsTheRsvpModule() => WithApi(async (_, factory, _, _) =>
    {
        using var c = factory.CreateHttpsClient();
        var paths = (await c.GetFromJsonAsync<JsonElement>("/openapi/v1.json")).GetProperty("paths");
        var guest = paths.GetProperty("/api/rsvp/{token}");
        foreach (var verb in new[] { "get", "post", "put" })
            Assert.Equal("RSVP (Guest)", guest.GetProperty(verb).GetProperty("tags")[0].GetString());
        Assert.True(guest.GetProperty("post").GetProperty("responses").TryGetProperty("201", out _));
        Assert.True(guest.GetProperty("put").GetProperty("responses").TryGetProperty("202", out _));
        foreach (var path in new[]
                 {
                     "/api/weddings/{weddingId}/rsvps/{guestId}", "/api/weddings/{weddingId}/rsvps/{guestId}/acknowledge",
                     "/api/weddings/{weddingId}/rsvps/requests", "/api/weddings/{weddingId}/rsvps/requests/{requestId}/approve",
                     "/api/weddings/{weddingId}/rsvps/requests/{requestId}/reject", "/api/weddings/{weddingId}/rsvps/locks", "/api/weddings/{weddingId}/receptions/{receptionId}/rsvp-settings"
                 })
            Assert.True(paths.TryGetProperty(path, out _), path);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SavedNamesStayReadOnlyForGuestsAcrossEditsAndExtraPeopleApproval() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "named-attendees", 20);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var party = await Party(db, owner, w, "Gia đình Anh An", 2);
        using var guest = factory.CreateHttpsClient();
        var initial = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!;
        const string companion = "Gia đình Anh An – người 2";
        var names = new RsvpAttendee[] { new(initial.Participants[0].Id, "Nguyễn Văn An", "ATTENDING"),
            new(initial.Participants[1].Id, "Trần Thị Bình", "ATTENDING"), new(null, "Nguyễn Minh Chi", "ATTENDING") };
        var queuedResponse = await guest.PostAsJsonAsync(party.Url, new SubmitRsvp(0, "ATTENDING", 3, Attendees: names));
        Assert.Equal(HttpStatusCode.Accepted, queuedResponse.StatusCode);
        var queued = (await queuedResponse.Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.Equal(2, queued.PartySize);
        Assert.Equal(new[] { "Gia đình Anh An", companion }, queued.Participants.Select(p => p.FullName));
        Assert.Equal("Nguyễn Minh Chi", Assert.Single(queued.PendingRequest!.ExtraAttendees!).FullName);
        // A response queued before the identity rename must keep both existing guests on approval.
        var pending = await db.Set<RsvpChangeRequest>().SingleAsync(r => r.Id == queued.PendingRequest.Id);
        Assert.Contains("\"namedGuestId\"", pending.Payload);
        db.Entry(pending).Property(r => r.Payload).CurrentValue = pending.Payload.Replace("\"namedGuestId\"", "\"participantId\"");
        await db.SaveChangesAsync();
        var restored = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!;
        Assert.Equal(initial.Participants.Select(p => p.Id),
            restored.PendingRequest!.Change.Attendees!.Take(2).Select(a => a.NamedGuestId!.Value));
        var accepted = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{queued.PendingRequest.Id}/approve", null));
        Assert.Equal(3, accepted.PartySize);
        Assert.Equal(new[] { "Gia đình Anh An", companion, "Nguyễn Minh Chi" }, accepted.Participants.Select(p => p.FullName));
        var ids = accepted.Participants.Select(p => p.Id).ToArray();
        var renamed = accepted.Participants.Select(p => new RsvpPersonName(p.Id, p.FullName)).ToArray();
        renamed[1] = renamed[1] with { FullName = "Trần Bình" };
        var edited = await Read<RsvpDto>(await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(accepted.Version, "ATTENDING", 3, People: renamed)));
        Assert.Equal(ids, edited.Participants.Select(p => p.Id));
        Assert.Equal(accepted.Places.Select(p => p.Id), edited.Places.Select(p => p.Id));
        Assert.Equal(companion, edited.Participants[1].FullName);
        Assert.Equal(accepted.RecipientName, edited.RecipientName);
        Assert.Equal(companion, (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!.Participants[1].FullName);
        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [party.GuestId]))).IsSuccessStatusCode);
        edited = await Read<RsvpDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{party.GuestId}",
            new SubmitRsvp(edited.Version, "ATTENDING", 3, Source: RsvpSource.Phone, People: renamed)));
        Assert.Equal("Trần Bình", edited.Participants[1].FullName);
        Assert.True((await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(false, [party.GuestId]))).IsSuccessStatusCode);
        var foreign = renamed.ToArray(); foreign[0] = foreign[0] with { NamedGuestId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(edited.Version, "ATTENDING", 3, People: foreign))).StatusCode);
        renamed[1] = renamed[1] with { FullName = "   " };
        Assert.Equal(HttpStatusCode.BadRequest, (await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(edited.Version, "ATTENDING", 3, People: renamed))).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DetailedRsvpCountsMixedAnswersAndPreservesIdentitiesAndSeats() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "mixed-rsvp", 5);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var party = await Party(db, owner, w, "Gia đình An", 5);
        using var guest = factory.CreateHttpsClient();
        var first = await Created(await guest.PostAsJsonAsync(party.Url, new SubmitRsvp(0, "ATTENDING", 5)));
        var ids = first.Participants.Select(p => p.Id).ToArray();
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = w, Name = "Bàn gia đình", Capacity = 5 };
        db.Add(table);
        db.Add(new SeatAssignment { GuestId = ids[0], TableId = table.Id, SeatNumber = 1 });
        await db.SaveChangesAsync();
        var decisions = new[] { "ATTENDING", "ATTENDING", "ATTENDING", "MAYBE", "DECLINED" };
        var detail = ids.Select((id, i) => new RsvpAttendee(id, i == 0 ? "Nguyễn Văn An" : null, decisions[i])).ToArray();
        // Detailed list is authoritative, even if the legacy summary supplied by a client disagrees.
        var mixed = await Read<RsvpDto>(await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(first.Version, "DECLINED", Attendees: detail)));
        Assert.Equal(("ATTENDING", 3, 1), (mixed.Status, mixed.PartySize, mixed.MaybePartySize));
        Assert.Equal(3, mixed.Participants.Count(p => p.AttendanceStatus == "ATTENDING"));
        Assert.Equal(1, mixed.Participants.Count(p => p.AttendanceStatus == "MAYBE"));
        Assert.Equal(1, mixed.Participants.Count(p => p.AttendanceStatus == "DECLINED"));
        Assert.Equal("PENDING", mixed.Places.Single(p => p.Id == ids[3]).Status);
        Assert.Equal("UNUSED", mixed.Places.Single(p => p.Id == ids[4]).Status);
        Assert.Equal(ids, mixed.Participants.Select(p => p.Id));
        Assert.Equal(first.Places.Select(p => p.Id), mixed.Places.Select(p => p.Id));
        Assert.Equal(1, await db.Set<SeatAssignment>().CountAsync());
        var dashboard = (await owner.GetFromJsonAsync<RsvpDashboardDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/dashboard"))!;
        Assert.Equal((3, 1), (dashboard.People.Expected, dashboard.People.Maybe));
        Assert.Equal(5L, dashboard.Capacity.Allocated);
        Assert.Equal(0L, dashboard.Capacity.AllocationRemaining);
        var seating = (await owner.GetFromJsonAsync<PlanningSeatingDto>($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/seating-plan"))!;
        Assert.Equal("MAYBE", seating.Places.Single(p => p.Person?.Id == ids[3]).Person!.AttendanceStatus);
        Assert.Equal("DECLINED", seating.Places.Single(p => p.Person?.Id == ids[4]).Person!.AttendanceStatus);
        var reread = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!;
        Assert.Equal(detail.Select(p => p.Decision), reread.Response!.Attendees!.Select(p => p.Decision));
        Assert.Equal(first.RecipientName, reread.RecipientName);
        var repeated = await Read<RsvpDto>(await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(mixed.Version, "ATTENDING", Attendees: mixed.Response!.Attendees)));
        Assert.Equal(mixed.Version, repeated.Version);
        var foreign = detail.ToArray(); foreign[1] = foreign[1] with { NamedGuestId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(mixed.Version, "ATTENDING", Attendees: foreign))).StatusCode);
        Assert.Equal(5, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == party.GuestId));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DetailedExtrasAndLateChangesKeepGuestReceiptSeparateFromOfficialAttendance() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "mixed-extra-rsvp", 2);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var party = await Party(db, owner, w, "Anh An", 2);
        using var guest = factory.CreateHttpsClient();
        var companion = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!.Participants[1].Id;
        var detail = new RsvpAttendee[] { new(party.Main, "An", "ATTENDING"), new(companion, null, "MAYBE"), new(null, "Bình", "ATTENDING") };
        var response = await guest.PostAsJsonAsync(party.Url, new SubmitRsvp(0, "ATTENDING", Attendees: detail));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var extra = (await response.Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.Equal((1, 1, 2), (extra.PartySize, extra.MaybePartySize, extra.Participants.Count));
        Assert.Equal(3, extra.Response!.Attendees!.Count);
        Assert.NotNull(extra.Response.Attendees[1].NamedGuestId);
        Assert.Null(extra.Response.Attendees[2].NamedGuestId);
        Assert.Equal("Bình", Assert.Single(extra.PendingRequest!.ExtraAttendees!).FullName);
        Assert.DoesNotContain("duyệt", extra.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Gia đình sẽ liên hệ", extra.ReceiptNotice);
        var requestId = extra.PendingRequest!.Id;
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{requestId}/approve", null)).StatusCode);
        await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{requestId}/reject", null));
        var rejectedReceipt = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!;
        Assert.Equal(2, rejectedReceipt.Response!.Attendees!.Count); // the saved answer, without the person who was not accepted
        Assert.Equal(2, rejectedReceipt.Participants.Count);
        Assert.Null(rejectedReceipt.PendingRequest);
        Assert.DoesNotContain("từ chối", rejectedReceipt.Message!, StringComparison.OrdinalIgnoreCase);
        // The guest is told, politely, that the extra people could not be added and the saved answer stands.
        Assert.False(extra.ChangeRejected);
        Assert.True(rejectedReceipt.ChangeRejected);
        Assert.Contains("chưa sắp xếp được chỗ", rejectedReceipt.ReceiptNotice);
        Assert.Contains("vẫn được giữ nguyên", rejectedReceipt.ReceiptNotice);
        var valid = rejectedReceipt.Response.Attendees.ToArray();
        var corrected = await Read<RsvpDto>(await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(rejectedReceipt.Version, "ATTENDING", Attendees: valid)));
        Assert.False(corrected.ChangeRejected); // sending the saved answer again settles the notice
        Assert.Null(corrected.ReceiptNotice);
        await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [party.GuestId]));
        valid[0] = valid[0] with { Decision = "DECLINED" };
        var lateResponse = await guest.PutAsJsonAsync(party.Url, new SubmitRsvp(corrected.Version, "MAYBE", Attendees: valid));
        Assert.Equal(HttpStatusCode.Accepted, lateResponse.StatusCode);
        var late = (await lateResponse.Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.Equal(1, late.PartySize); // actual accepted attendance unchanged
        Assert.Equal("DECLINED", late.Response!.Attendees![0].Decision); // public receipt shows what they sent
        Assert.DoesNotContain("duyệt", late.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == party.GuestId));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ARejectedSwapShowsTheSavedAnswerAndCanBeRequestedAgain() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "rejected-swap-rsvp", 4);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var party = await Party(db, owner, w, "An", 2);
        using var guest = factory.CreateHttpsClient();
        var other = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!.Participants[1].Id;
        RsvpAttendee[] Coming(string main, string second) => [new(party.Main, null, main), new(other, null, second)];
        var saved = await Read<RsvpDto>(await guest.PostAsJsonAsync(party.Url, new SubmitRsvp(0, "ATTENDING", Attendees: Coming("ATTENDING", "DECLINED"))));
        await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/locks", new LockRsvps(true, [party.GuestId]));

        // Same number of people, but the other person comes.
        var swap = new SubmitRsvp(saved.Version, "ATTENDING", Attendees: Coming("DECLINED", "ATTENDING"));
        var first = (await (await guest.PutAsJsonAsync(party.Url, swap)).Content.ReadFromJsonAsync<RsvpDto>())!;
        // "Đã xem" on the saved answer while the request waits must not hide the later decision from the guest.
        await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/{party.GuestId}/acknowledge", null));
        await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{first.PendingRequest!.Id}/reject", null));

        var seen = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!;
        Assert.True(seen.ChangeRejected);
        Assert.Equal(["ATTENDING", "DECLINED"], seen.Response!.Attendees!.Select(p => p.Decision));

        // Asking again reaches the couple as a new request.
        var again = await guest.PutAsJsonAsync(party.Url, swap);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        var second = (await again.Content.ReadFromJsonAsync<RsvpDto>())!;
        Assert.NotEqual(first.PendingRequest.Id, second.PendingRequest!.Id);
        await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{second.PendingRequest.Id}/reject", null));

        // Keeping the saved answer is not a change, so it does not bother the couple with a request.
        var kept = await guest.PutAsJsonAsync(party.Url, new SubmitRsvp(saved.Version, "ATTENDING", Attendees: seen.Response.Attendees));
        Assert.Null((await kept.Content.ReadFromJsonAsync<RsvpDto>())!.PendingRequest);
        Assert.Equal(0, await db.Set<RsvpChangeRequest>().CountAsync(x => x.Status == RsvpChangeRequest.Pending));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ApprovedDetailedExtraGetsOneIdentityAndCheckedInPeopleCannotBeRemoved() => WithApi(async (setup, factory, owner, ownerId) =>
    {
        var w = await Wedding(setup, ownerId, "mixed-approve-rsvp", 3);
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var party = await Party(db, owner, w, "An", 2);
        using var guest = factory.CreateHttpsClient();
        var companion = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!.Participants[1].Id;
        var input = new RsvpAttendee[] { new(party.Main, "An", "ATTENDING"), new(companion, null, "MAYBE"), new(null, "Chi", "ATTENDING") };
        var extra = await Read<RsvpDto>(await guest.PostAsJsonAsync(party.Url, new SubmitRsvp(0, "ATTENDING", Attendees: input)));
        var approved = await Read<RsvpDto>(await owner.PostAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{extra.PendingRequest!.Id}/approve", null));
        Assert.Equal((2, 1, 3), (approved.PartySize, approved.MaybePartySize, approved.MaxAllowedGuests));
        Assert.Equal(3, approved.Participants.Count);
        Assert.Equal(extra.Response!.Attendees![1].NamedGuestId, approved.Response!.Attendees![1].NamedGuestId);
        Assert.Equal(3, approved.Response.Attendees.Select(p => p.NamedGuestId).Distinct().Count());
        var repeat = await Read<RsvpDto>(await guest.PutAsJsonAsync(party.Url,
            new SubmitRsvp(approved.Version, "ATTENDING", Attendees: approved.Response.Attendees)));
        Assert.Equal(approved.Version, repeat.Version);
        var maybeId = approved.Response.Attendees.Single(p => p.Decision == "MAYBE").NamedGuestId;
        var maybePlace = approved.Places.Single(p => p.Id == maybeId);
        Assert.Equal("PENDING", maybePlace.Status);
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "RSVP_CONFIRMATION_REQUIRED",
            await owner.PostAsJsonAsync($"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/check-ins",
                new InviteMe.Application.Features.Guests.Reception.CheckInGuests(null, party.GuestId, [maybePlace.Id])));
        var primaryPlace = approved.Places.Single(p => p.Id == party.Main).Id;
        await Read<InviteMe.Application.Features.Guests.Reception.CheckInResultDto>(await owner.PostAsJsonAsync(
            $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/guest-planning/check-ins",
            new InviteMe.Application.Features.Guests.Reception.CheckInGuests(null, party.GuestId, [primaryPlace])));
        var change = approved.Response.Attendees.ToArray(); change[0] = change[0] with { Decision = "DECLINED" };
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "RSVP_ALREADY_CHECKED_IN",
            await guest.PutAsJsonAsync(party.Url, new SubmitRsvp(approved.Version, "ATTENDING", Attendees: change)));
        var latest = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!;
        Assert.Equal(2, latest.PartySize);
        Assert.Equal(3, await db.Set<Guest>().CountAsync(p => p.ReceptionInvitationId == party.GuestId));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DetailedExtraCannotBypassFullWeddingQuotaAndCanBeApprovedAfterReleasingPlaces() => WithApi(async (setup, factory, owner, _) =>
    {
        var at = DateTimeOffset.UtcNow.AddMonths(4);
        var wedding = await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings", new CreateWeddingInput(
            "Quota RSVP", "quota-rsvp-detail", at, "Hall", "Address", 80, at.AddDays(-5))));
        var w = wedding.Id;
        await using var db = await ReceptionFixture.ForWedding(setup, w);
        var party = await Party(db, owner, w, "An", 2);
        // RSVP has opened on the first reception. Only an unpublished party may be archived.
        await PlanApiTests.UseBasicPlan(setup, w);
        var basic = await setup.Set<Domain.Billing.Plan>().SingleAsync(x => x.Code == Domain.Billing.Plan.Basic);
        basic.Update(basic.Name, basic.Price,
            (Application.Features.Billing.PlanLimits.Parse(basic.LimitsJson) with { GuestPlaces = 50 }).ToJson(), basic.Status);
        await setup.SaveChangesAsync();
        await using var unpublished = await ReceptionFixture.ForWedding(setup, w, openRsvp: false);
        var filler = await Party(unpublished, owner, w, "Nhóm còn lại 1", 10);
        for (var i = 2; i <= 5; i++) await Party(db, owner, w, $"Nhóm còn lại {i}", i == 5 ? 8 : 10);
        using var guest = factory.CreateHttpsClient();
        var companion = (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!.Participants[1].Id;
        var detail = new RsvpAttendee[] { new(party.Main, "An", "ATTENDING"), new(companion, "Bình", "ATTENDING"), new(null, "Chi", "ATTENDING") };
        var extra = await Read<RsvpDto>(await guest.PostAsJsonAsync(party.Url, new SubmitRsvp(0, "ATTENDING", Attendees: detail)));
        var approve = $"/api/weddings/{w}/receptions/{db.CurrentReceptionId}/rsvps/requests/{extra.PendingRequest!.Id}/approve";
        await AssertProblem(HttpStatusCode.Forbidden, "PLAN_LIMIT_REACHED", await owner.PostAsync(approve, null));
        Assert.Equal(2, (await guest.GetFromJsonAsync<RsvpDto>(party.Url))!.PartySize);
        Assert.Equal(50, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.WeddingId == w && g.ArchivedAt == null).SumAsync(g => g.Members.Count(s => s.ArchivedAt == null)));
        var version = await unpublished.Set<ReceptionInvitation>().Where(g => g.Id == filler.GuestId).Select(g => g.Version).SingleAsync();
        Assert.True((await owner.DeleteAsync($"/api/weddings/{w}/receptions/{unpublished.CurrentReceptionId}/guest-planning/guests/{filler.GuestId}?expectedVersion={version}")).IsSuccessStatusCode);
        var approved = await Read<RsvpDto>(await owner.PostAsync(approve, null));
        Assert.Equal((3, 3, 3), (approved.PartySize, approved.MaxAllowedGuests, approved.Participants.Count));
        Assert.Equal(41, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.WeddingId == w && g.ArchivedAt == null).SumAsync(g => g.Members.Count(s => s.ArchivedAt == null)));
    });

    // ---------------- seeding & helpers ----------------

    private sealed record Seeded(Guid GuestId, string Token, Guid Main)
    {
        public string Url => "/api/rsvp/" + Token;
    }

    private static async Task<Guid> Wedding(InviteMeDbContext db, Guid ownerId, string slug, int capacity)
    {
        var wedding = Domain.Weddings.Wedding.Create(ownerId, "RSVP wedding", slug, capacity);
        db.Weddings.Add(wedding); await db.SaveChangesAsync(); return wedding.Id;
    }

    // Uses the Guest Planning v2 import API, exactly like the hosts do; the token is the one behind /invite/{token}.
    private static async Task<Seeded> Party(InviteMeDbContext db, HttpClient owner, Guid weddingId, string name, int people = 1)
    {
        var scope = db.CurrentReceptionId is { } id ? $"/receptions/{id}" : "";
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}{scope}/guest-planning/imports")
        { Content = JsonContent.Create(new PlanningImport([new PlanningRow(2, name).Named(people)])) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Seed(db, Assert.Single((await Read<PlanningImportResult>(await owner.SendCheckedImportAsync(request))).Items).GuestId);
    }

    private static async Task<Seeded> Seed(InviteMeDbContext db, Guid guestId)
    {
        var token = await db.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.Id == guestId).Select(x => x.InvitationToken!).SingleAsync();
        var main = await db.Set<Guest>().AsNoTracking().Where(x => x.ReceptionInvitationId == guestId).OrderBy(x => x.InvitationOrder).Select(x => x.Id).FirstAsync();
        return new(guestId, token, main);
    }

    private static Task<int> Confirmed(InviteMeDbContext db, Guid weddingId) =>
        (from p in db.Set<Guest>() join g in db.Set<ReceptionInvitation>() on p.ReceptionInvitationId equals g.Id
         where g.WeddingId == weddingId && p.AttendanceStatus == "ATTENDING" select p).CountAsync();
    private static Task<List<RsvpResponseHistory>> History(InviteMeDbContext db) =>
        db.Set<RsvpResponseHistory>().AsNoTracking().OrderBy(x => x.ChangedAt).ThenBy(x => x.Id).ToListAsync();
    private static async Task<string> HistoryFingerprint(InviteMeDbContext db) => string.Join("\n",
        await db.Database.SqlQueryRaw<string>("SELECT row_to_json(h)::text AS \"Value\" FROM inviteme.rsvp_response_history h ORDER BY changed_at, id").ToListAsync());

    private static Task WithApi(Func<InviteMeDbContext, DatabaseApiFactory, HttpClient, Guid, Task> test) => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await SignIn(factory, "owner");
        var ownerId = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        await test(db, factory, owner, ownerId);
    });
    private static async Task<HttpClient> SignIn(DatabaseApiFactory factory, string name)
    {
        var c = factory.CreateHttpsClient();
        await Read<AccountDto>(await c.PostAsJsonAsync("/api/auth/register", new RegisterAccount(name + "@example.test", Password, name)));
        var token = await Read<TokenDto>(await c.PostAsJsonAsync("/api/auth/login", new LoginAccount(name + "@example.test", Password)));
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken); return c;
    }
    private static async Task<RsvpDto> Created(HttpResponseMessage response)
    { Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}"); return (await response.Content.ReadFromJsonAsync<RsvpDto>())!; }
    private static async Task<T> Read<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}"); return (await response.Content.ReadFromJsonAsync<T>())!; }
    private static async Task AssertProblem(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode}: {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }

    private sealed class RecordingPublisher : IPlanningChangePublisher
    {
        public ConcurrentQueue<(Guid WeddingId, PlanningChange Change)> Changes { get; } = new();
        public Task PublishAsync(Guid weddingId, PlanningChange change, CancellationToken cancellationToken)
        { Changes.Enqueue((weddingId, change)); return Task.CompletedTask; }
    }
}

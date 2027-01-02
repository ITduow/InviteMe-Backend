using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

// Cohost04 (reception check-in) and the reception part of Cohost05 on planning-v2 invitations, through real HTTP.
public sealed class ReceptionCheckInApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CheckInCountsEachPlaceOnceAndFollowsRsvpStatusAndPermissions() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reception");
        var policy = await ReceptionFixture.Add(db, wedding, ReceptionRsvpPolicy.CheckInOptional, false);
        await using var scoped = ReceptionFixture.Scoped(db, policy);
        var path = $"/api/weddings/{wedding.Id}/receptions/{policy.ReceptionId}/guest-planning";
        var import = new HttpRequestMessage(HttpMethod.Post, path + "/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new PlanningRow(2, "Nguyễn Văn Đức", "Bác", "BRIDE", Phone: "0901 234 567").Named(3),
                new(3, "Trần Thị Bình", "Chị", "GROOM")]))
        };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await owner.SendCheckedImportAsync(import)).StatusCode);
        var guests = await scoped.Set<ReceptionInvitation>().Include(x => x.Members).AsNoTracking().ToListAsync();
        var duc = guests.Single(x => x.RecipientName != "Trần Thị Bình");
        var binh = guests.Single(x => x.RecipientName == "Trần Thị Bình");
        using var anonymous = factory.CreateHttpsClient();

        // Đức answers for himself only: places 2-3 become UNUSED. Bình never answers (PENDING). Đức sits at "Bàn 1".
        Assert.Equal(HttpStatusCode.Created,
            (await anonymous.PostAsJsonAsync($"/api/rsvp/{duc.InvitationToken}", await anonymous.AnswerFor($"/api/rsvp/{duc.InvitationToken}", 0, "ATTENDING", 1))).StatusCode);
        var plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(path + "/seating-plan",
            new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Bàn 1", Capacity: 10)));
        var ducPlaces = plan.Places.Where(x => x.ReceptionInvitationId == duc.Id).OrderBy(x => x.Position).Select(x => x.Id).ToList();
        await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(path + "/seating-plan",
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", plan.Tables.Single().Id, GuestIds: [ducPlaces[0]])));

        // Lookup is read only and shows the place ids to confirm.
        var link = $"http://localhost:3000/invite/{duc.InvitationToken}";
        var lookup = await Read<SeatLookupDto>(await owner.GetAsync(path + $"/seat-lookup?code={Uri.EscapeDataString(link)}"));
        Assert.Equal(ducPlaces, lookup.Seats.Select(x => x.GuestId));
        Assert.Equal(new[] { RsvpPlaceStatus.Used, RsvpPlaceStatus.Unused, RsvpPlaceStatus.Unused }, lookup.Seats.Select(x => x.Status));
        Assert.All(lookup.Seats, x => Assert.Null(x.CheckedInAt));
        Assert.Equal(0, await scoped.Set<GuestCheckIn>().CountAsync());

        // Scan and confirm the representative; a repeated scan counts nothing twice.
        var first = await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(link, null, [ducPlaces[0]])));
        var seat = Assert.Single(first.Guests);
        Assert.Equal(("Nguyễn Văn Đức", "Bàn 1", CheckInOutcome.CheckedIn), (seat.PersonName, seat.Table, seat.Result));
        var again = Assert.Single((await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(duc.InvitationToken, null, [ducPlaces[0]])))).Guests);
        Assert.Equal((CheckInOutcome.AlreadyCheckedIn, seat.CheckedInAt), (again.Result, again.CheckedInAt));
        Assert.Equal(1, await scoped.Set<GuestCheckIn>().CountAsync());

        // Unused places are refused; a legacy reason cannot bypass the current RSVP policy.
        await Problem(HttpStatusCode.UnprocessableEntity, "RSVP_PLACE_NOT_ATTENDING",
            await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(link, null, [ducPlaces[1]])));
        var binhPlace = plan.Places.Single(x => x.ReceptionInvitationId == binh.Id).Id;
        await Problem(HttpStatusCode.UnprocessableEntity, "PLACE_NOT_IN_INVITATION",
            await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(link, null, [binhPlace])));
        await Problem(HttpStatusCode.BadRequest, "VALIDATION_FAILED",
            await owner.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(link, binh.Id, [binhPlace])));
        await Problem(HttpStatusCode.UnprocessableEntity, "RSVP_PLACE_NOT_ATTENDING",
            await owner.PostAsJsonAsync(path + "/check-ins", new
            { code = link, guestIds = new[] { ducPlaces[1] }, exceptionReason = "Đổi ý, đến cùng gia đình" }));
        Assert.False(await scoped.Set<GuestCheckIn>().AnyAsync(x => x.GuestId == ducPlaces[1]));
        // A host must update the RSVP first; no check-in reason can substitute for attendance.
        await Read<RsvpDto>(await anonymous.PutAsJsonAsync($"/api/rsvp/{duc.InvitationToken}",
            await anonymous.AnswerFor($"/api/rsvp/{duc.InvitationToken}", 1, "ATTENDING", 3)));
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(link, null, [ducPlaces[1]])));

        // Two counters confirm the same place at once: one row, one audit entry.
        var racing = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => owner.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(duc.InvitationToken, null, [ducPlaces[2]]))));
        var outcomes = await Task.WhenAll(racing.Select(async r => Assert.Single((await Read<CheckInResultDto>(r)).Guests).Result));
        Assert.Equal(new[] { CheckInOutcome.AlreadyCheckedIn, CheckInOutcome.CheckedIn }, outcomes.Order());
        Assert.Equal(1, await scoped.Set<GuestCheckIn>().CountAsync(x => x.GuestId == ducPlaces[2]));
        var audits = await scoped.AuditLogs.AsNoTracking().Where(x => x.EntityType == "guest_check_ins").ToListAsync();
        Assert.Equal(3, audits.Count);
        Assert.All(audits, x => Assert.DoesNotContain(duc.InvitationToken!, x.Metadata ?? ""));

        // Guest without QR: search by name without accents or by phone, then check in by guest id (no RSVP yet).
        var byName = await Read<List<ReceptionGuestDto>>(await owner.GetAsync(path + "/reception/search?q=nguyen van duc"));
        Assert.Equal((duc.Id, 3, 3, "Bàn 1"), (Assert.Single(byName).ReceptionInvitationId, byName[0].GuestCount, byName[0].CheckedIn, Assert.Single(byName[0].Tables)));
        Assert.Equal(ducPlaces, byName[0].Seats.Select(x => x.GuestId));
        Assert.All(byName[0].Seats, x => Assert.NotNull(x.CheckedInAt));
        var byPhone = await owner.GetAsync(path + "/reception/search?q=234567");
        Assert.Equal(duc.Id, Assert.Single((await Read<List<ReceptionGuestDto>>(byPhone))).ReceptionInvitationId);
        Assert.DoesNotContain("0901", await byPhone.Content.ReadAsStringAsync());
        Assert.Equal(binh.Id, Assert.Single(await Read<List<ReceptionGuestDto>>(await owner.GetAsync(path + "/reception/search?q=BÌNH"))).ReceptionInvitationId);
        await Problem(HttpStatusCode.BadRequest, "VALIDATION_FAILED", await owner.GetAsync(path + "/reception/search?q=a"));
        var walkUp = Assert.Single((await Read<CheckInResultDto>(await owner.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(null, binh.Id, [binhPlace])))).Guests);
        Assert.Equal((RsvpPlaceStatus.Pending, CheckInOutcome.CheckedIn, (string?)null), (walkUp.Status, walkUp.Result, walkUp.Table));

        var after = await Read<SeatLookupDto>(await owner.GetAsync(path + $"/seat-lookup?code={duc.InvitationToken}"));
        Assert.All(after.Seats, x => Assert.NotNull(x.CheckedInAt));

        // An archived invitation is no longer expected, even with an ATTENDING answer.
        var archived = (await PlanningTestData.Guests(db, wedding.Id, "ATTENDING", "Archived Guest"))[0];
        var answer = RsvpResponse.Create(wedding.Id, archived.Id, DateTimeOffset.UtcNow);
        answer.Submit("ATTENDING", 1, DateTimeOffset.UtcNow);
        scoped.Add(answer); archived.ArchivedAt = DateTimeOffset.UtcNow; await scoped.SaveChangesAsync();

        // Summary: 3 confirmed places expected; 4 arrived = 3 confirmed + 1 without RSVP, no exceptions.
        var summary = await Read<CheckInSummaryDto>(await owner.GetAsync(path + "/check-ins/summary"));
        Assert.Equal((3, 4, 3, 1, 0), (summary.ConfirmedGuestCount, summary.CheckedIn, summary.CheckedInConfirmed, summary.CheckedInWithoutRsvp,
            summary.CheckedInExceptions));
        Assert.Equal(new[] { ("BRIDE", 3, 3), ("GROOM", 0, 1) }, summary.BySide.Select(x => (x.Side, x.ConfirmedGuestCount, x.CheckedIn)));

        // Permissions: CHECKIN_MANAGE works wedding-wide; guest management alone, strangers and anonymous callers do not.
        using var staff = await CoHostPermissionTests.SignIn(factory, "reception-staff");
        using var planner = await CoHostPermissionTests.SignIn(factory, "reception-planner");
        using var outsider = await CoHostPermissionTests.SignIn(factory, "reception-outsider");

        await CoHostPermissionTests.AddCoHostAsync(owner, staff, wedding.Id, "CHECKIN_MANAGE");
        await CoHostPermissionTests.AddCoHostAsync(owner, planner, wedding.Id, "GUEST_VIEW", "GUEST_EDIT");

        var staffSearch = await Read<List<ReceptionGuestDto>>(await staff.GetAsync(path + "/reception/search?q=binh"));
        Assert.Equal(binhPlace, Assert.Single(staffSearch).Seats.Single().GuestId);

        Assert.Equal(CheckInOutcome.AlreadyCheckedIn, Assert.Single((await Read<CheckInResultDto>(await staff.PostAsJsonAsync(path + "/check-ins",
            new CheckInGuests(null, binh.Id, [binhPlace])))).Guests).Result);
        Assert.Equal(4, (await Read<CheckInSummaryDto>(await staff.GetAsync(path + "/check-ins/summary"))).CheckedIn);
        foreach (var client in new[] { planner, outsider })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, binh.Id, [binhPlace]))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "/reception/search?q=binh")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "/check-ins/summary")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(path + "/check-ins", new CheckInGuests(null, binh.Id, [binhPlace]))).StatusCode);

        // A token or guest of another wedding is unknown here.
        var other = await CoHostPermissionTests.CreateWedding(db, owner, "reception-other");
        var otherPolicy = await ReceptionFixture.Add(db, other);
        var otherPath = $"/api/weddings/{other.Id}/receptions/{otherPolicy.ReceptionId}/guest-planning";
        await Problem(HttpStatusCode.NotFound, "INVITATION_UNAVAILABLE",
            await owner.PostAsJsonAsync(otherPath + "/check-ins", new CheckInGuests(duc.InvitationToken, null, [ducPlaces[0]])));
        await Problem(HttpStatusCode.NotFound, "GUEST_NOT_FOUND",
            await owner.PostAsJsonAsync(otherPath + "/check-ins", new CheckInGuests(null, binh.Id, [binhPlace])));
    });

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

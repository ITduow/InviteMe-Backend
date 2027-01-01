using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace InviteMe.IntegrationTests;

// Audit regressions exercise real HTTP and disposable PostgreSQL. No production changes.
public sealed class WeddingLifecycleAuditTests(ITestOutputHelper output)
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MultiReceptionLifecyclePreservesIndependentCountsAndActualAttendance() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = Factory(db.Database.GetConnectionString()!);
        using var owner = await CoHostPermissionTests.SignIn(factory, "audit-lifecycle");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "audit-lifecycle");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 100 }));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 100 }));
        await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc chung", maxCapacity = 100 }));
        string Root(Guid r) => $"/api/weddings/{wedding.Id}/receptions/{r}";
        var g = await Read<PlanningGuestDto>(await Post(owner, Root(groom.Id) + "/guest-planning/guests",
            new CreatePlanningGuest("Same invited family", ExpectedPeople: 4, Phone: "0901234567", Email: "family@example.test").Named()));
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(x => x.Id == g.Id);
        // Under InviteMe A+, cross-reception sharing of a single Party is rejected; each reception manages its own independent Party.
        var crossAttempt = await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{invitation.Id}/additional-guest-allowance",
            new SetAdditionalGuestAllowance(0, invitation.Version, bride.Id));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, crossAttempt.StatusCode);
        var b = await Read<PlanningGuestDto>(await Post(owner, Root(bride.Id) + "/guest-planning/guests",
            new CreatePlanningGuest("Same invited family", ExpectedPeople: 4, Phone: "0901234567", Email: "family@example.test").Named()));
        Assert.NotEqual(g.Id, b.Id);
        Assert.Equal(2, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding.Id));
        Assert.Equal(8, await Usage());
        output.WriteLine("01: Wedding + GROOM/BRIDE/JOINT; same family independently reserves 4+4=8 commercial places.");

        // Preview, explicit decisions and receipt replay through the actual import API.
        var input = new PlanningImport([new(2, "No contact guest", ExpectedPeople: 1), new PlanningRow(3, "Declining family", ExpectedPeople: 2).Named()],
            Decisions: [new(2, "CREATE_SEPARATE"), new(3, "CREATE_SEPARATE")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(Root(groom.Id) + "/guest-planning/imports/check", input));
        var importKey = Guid.NewGuid();
        var body = input with { PreviewToken = preview.PreviewToken };
        await Read<PlanningImportResult>(await Post(owner, Root(groom.Id) + "/guest-planning/imports", body, importKey));
        await Read<PlanningImportResult>(await Post(owner, Root(groom.Id) + "/guest-planning/imports", body, importKey));
        Assert.Equal(11, await Usage());
        Assert.Equal(4, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding.Id));
        output.WriteLine("02: Import two contactless parties; replay leaves 4 guests and quota usage 11.");

        var designPath = Root(groom.Id) + "/invitation-design";
        var draft = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(designPath, new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Audit family"))));
        await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(designPath + "/publish", new PublishInvitationDesign(draft.Version, 0)));
        await ReceptionRsvpFixture.Open(owner, wedding.Id, groom.Id);
        await ReceptionRsvpFixture.Open(owner, wedding.Id, bride.Id);
        using var guest = factory.CreateHttpsClient();
        var token = g.InvitationPath!.Split('/').Last();
        Assert.Equal(HttpStatusCode.OK, (await guest.GetAsync($"/api/guest-invitations/{token}")).StatusCode);
        var answer = await Read<RsvpDto>(await guest.PostAsJsonAsync($"/api/rsvp/{token}", new SubmitRsvp(0, "ATTENDING", 4)));
        var brideToken = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(x => x.Id == b.Id).Select(x => x.InvitationToken).SingleAsync();
        await Read<RsvpDto>(await guest.PostAsJsonAsync($"/api/rsvp/{brideToken}", new SubmitRsvp(0, "DECLINED")));
        Assert.Equal(11, await Usage());
        output.WriteLine("03: Published GROOM link opens; family YES4 to GROOM / NO to BRIDE; reserved usage remains 11.");

        var seatingPath = Root(groom.Id) + "/guest-planning/seating-plan";
        var plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seatingPath, new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Family", Capacity: 4)));
        var places = plan.Places.Where(x => x.GuestId == g.Id).OrderBy(x => x.Position).Select(x => x.Id).ToArray();
        plan = await Read<PlanningSeatingDto>(await owner.PatchAsJsonAsync(seatingPath, new ChangePlanningSeating(plan.Version, "MOVE_PLACES", plan.Tables.Single().Id, PlaceIds: places)));
        Assert.Equal(4, plan.Assignments.Count);
        var checkPath = Root(groom.Id) + "/guest-planning/check-ins";
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(checkPath, new CheckInGuests(null, g.Id, places.Take(2).ToArray())));
        Assert.Equal(2, await Arrivals());
        await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            await Read<CheckInResultDto>(await owner.PostAsJsonAsync(checkPath, new CheckInGuests(null, g.Id, places.Skip(2).ToArray())))));
        Assert.Equal(4, await Arrivals());
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(Root(bride.Id) + "/guest-planning/check-ins", new CheckInGuests(null, g.Id, places))).StatusCode);
        output.WriteLine("04: Seat4; partial arrival2; two counters submit remaining2; actual arrivals4, no cross-reception check-in.");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await guest.PutAsJsonAsync($"/api/rsvp/{token}", new SubmitRsvp(answer.Version, "DECLINED"))).StatusCode);
        Assert.Equal(4, await Arrivals());
        Assert.Equal(4, await db.Set<SeatAssignment>().CountAsync(x => places.Contains(x.GuestId)));
        Assert.Equal(11, await Usage());
        Assert.Equal(1, await db.Set<RsvpResponseHistory>().CountAsync(x => x.RsvpId == answer.RsvpId));
        output.WriteLine("05: Post-arrival cancellation is rejected (422) and retains actual4, seats4, reserved11, and the original RSVP history row.");
        output.WriteLine("06: Delivery/reminders are covered by separate stubbed worker tests. Completion cannot be simulated: no completion API/state.");
        async Task<int> Usage() => (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces;
        Task<int> Arrivals() => db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(x => x.Guest.ReceptionInvitationId == g.Id);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ImportShrinkMustNotEraseCounterVerifiedActualAttendance() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = Factory(db.Database.GetConnectionString()!);
        using var owner = await CoHostPermissionTests.SignIn(factory, "audit-import-arrival");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "audit-import-arrival");
        var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 100 }));
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(root + "/rsvp-settings", new SaveRsvpSettings(0, "OPTIONAL", false)));
        var g = await Read<PlanningGuestDto>(await Post(owner, root + "/guest-planning/guests", new CreatePlanningGuest("Counter verified family", ExpectedPeople: 4).Named()));
        var places = await db.Set<Guest>().Where(x => x.ReceptionInvitationId == g.Id).OrderBy(x => x.InvitationOrder).Select(x => x.Id).ToArrayAsync();
        await Read<CheckInResultDto>(await owner.PostAsJsonAsync(root + "/guest-planning/check-ins", new CheckInGuests(null, g.Id, [places[3]])));
        Assert.Equal(1, await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(x => x.Guest.ReceptionInvitationId == g.Id));
        var input = new PlanningImport([new(2, g.RecipientName, ExpectedPeople: 2)],
            Decisions: [new(2, "UPDATE", g.Id, g.Version, ["expectedPeople"])]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(root + "/guest-planning/imports/check", input));
        var response = await Post(owner, root + "/guest-planning/imports", input with { PreviewToken = preview.PreviewToken });
        output.WriteLine($"Shrink import HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.UnprocessableEntity });
        var actual = await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(x => x.Guest.ReceptionInvitationId == g.Id);
        output.WriteLine($"Actual attendance before=1; after={actual}; remaining places={await db.Set<Guest>().CountAsync(x => x.ReceptionInvitationId == g.Id)}");
        // Either reject the shrink or preserve checked-in places; never silently erase a real arrival.
        Assert.Equal(1, actual);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ConcurrentReceptionTablesMustRespectSharedTableQuota() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        var connection = db.Database.GetConnectionString()!;
        await using var factory = Factory(connection);
        using var owner = await CoHostPermissionTests.SignIn(factory, "audit-table-race");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "audit-table-race");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 100 }));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 100 }));
        var free = await db.Plans.SingleAsync(x => x.Code == Plan.Free);
        free.Update(free.Name, 0, (PlanLimits.Unlimited with { SeatingTables = 1 }).ToJson(), Plan.Active);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        // Hold the real serialization lock until BOTH HTTP writers reach it. Their real
        // entitlement reads have already completed, making the interleaving deterministic.
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM inviteme.weddings WHERE id={wedding.Id} FOR UPDATE");
        Task<HttpResponseMessage> Create(Guid reception) => owner.PatchAsJsonAsync(
            $"/api/weddings/{wedding.Id}/receptions/{reception}/guest-planning/seating-plan",
            new ChangePlanningSeating(0, "CREATE_TABLE", Name: "Last allowed table", Capacity: 10));
        var first = Create(groom.Id); var second = Create(bride.Id);
        await using var observer = new InviteMe.Infrastructure.Persistence.InviteMeDbContext(
            new DbContextOptionsBuilder<InviteMe.Infrastructure.Persistence.InviteMeDbContext>().UseNpgsql(connection).Options);
        var waiting = 0;
        var until = DateTimeOffset.UtcNow.AddSeconds(20);
        while (waiting < 2 && DateTimeOffset.UtcNow < until)
        {
            waiting = await observer.Database.SqlQueryRaw<int>("""
                SELECT count(*)::int AS "Value" FROM pg_stat_activity
                WHERE datname=current_database() AND wait_event_type='Lock' AND query ILIKE '%inviteme.weddings%'
                """).SingleAsync();
            if (waiting < 2) await Task.Delay(50);
        }
        await tx.CommitAsync();
        var responses = await Task.WhenAll(first, second);
        Assert.Equal(2, waiting);
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Forbidden }, responses.Select(r => r.StatusCode).OrderBy(s => (int)s).ToArray());
        var tables = await db.Set<SeatingTable>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wedding.Id);
        output.WriteLine($"Limit=1; both requests reached DB wedding lock; HTTP={(int)responses[0].StatusCode},{(int)responses[1].StatusCode}; persisted tables={tables}");
        Assert.Equal(1, tables);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RsvpGrowthAtFullCommercialQuotaDoesNotIncreaseReservedUsage() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = Factory(db.Database.GetConnectionString()!);
        using var owner = await CoHostPermissionTests.SignIn(factory, "audit-rsvp-quota");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "audit-rsvp-quota");
        var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 100 }));
        var free = await db.Plans.SingleAsync(x => x.Code == Plan.Free);
        free.Update(free.Name, 0, (PlanLimits.Unlimited with { GuestPlaces = 2 }).ToJson(), Plan.Active);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        var g = await Read<PlanningGuestDto>(await Post(owner, root + "/guest-planning/guests", new CreatePlanningGuest("Full-quota family", ExpectedPeople: 2).Named()));
        await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
        var token = g.InvitationPath!.Split('/').Last();
        using var guest = factory.CreateHttpsClient();
        var rsvpResponse = await guest.PostAsJsonAsync($"/api/rsvp/{token}", await guest.AnswerFor($"/api/rsvp/{token}", 0, "ATTENDING", 6));
        Assert.Equal(HttpStatusCode.Accepted, rsvpResponse.StatusCode);
        var answer = await Read<RsvpDto>(rsvpResponse);
        Assert.Equal(2, answer.PartySize);
        Assert.False(answer.OverLimit);
        Assert.Equal("EXTRA_PEOPLE", answer.PendingRequest?.Reason);
        Assert.Equal(2, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        Assert.Equal(2, await db.Set<Guest>().CountAsync(x => x.ReceptionInvitationId == g.Id));
        var addition = await Post(owner, root + "/guest-planning/walk-ins", new AddWalkIn(g.Id, null, 1, Names: ["Khách đi cùng thêm"]));
        Assert.Equal(HttpStatusCode.Forbidden, addition.StatusCode);
        Assert.Equal(0, await db.Set<GuestCheckIn>().IgnoreQueryFilters().CountAsync(x => x.Guest.ReceptionInvitationId == g.Id));
        output.WriteLine("Quota limit2/usage2; RSVP ATTENDING6 capped at 2 with EXTRA_PEOPLE request, reserved usage2 and places2; explicit extra arrival rejected403 with actual0.");
    });

    private static DatabaseApiFactory Factory(string connection) => new(connection, additionalConfiguration: new Dictionary<string, string?>
    {
        ["MultiReception:Enabled"] = "true", ["InvitationMessaging:WorkerEnabled"] = "false",
        ["RsvpReminders:WorkerEnabled"] = "false", ["ThankYouMessages:WorkerEnabled"] = "false",
        ["WeddingDeletion:WorkerEnabled"] = "false", ["MultiReception:DeletionWorkerEnabled"] = "false"
    });
    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, object body, Guid? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", (key ?? Guid.NewGuid()).ToString());
        return await client.SendAsync(request);
    }
    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

/// <summary>
/// Meeting 15/12/2026: a household that grows to at most 6 people is added to the plan without the couple approving it;
/// a larger party, a full reception or plan, and any change after the RSVP deadline still wait
/// for the couple. A rejected request keeps the official attendance and the guest is never told "rejected".
/// </summary>
public sealed class RsvpAutoApproveTests
{
    private sealed record Setup(DatabaseApiFactory Factory, HttpClient Owner, HttpClient Guest, Guid WeddingId, Guid ReceptionId,
        string Root, PlanningGuestDto Invitation, string Token) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { Guest.Dispose(); Owner.Dispose(); await Factory.DisposeAsync(); }
    }

    private static async Task<Setup> Start(InviteMeDbContext db, string name, int invited, int? maxCapacity = null)
    {
        await db.Database.MigrateAsync();
        var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        var owner = await CoHostPermissionTests.SignIn(factory, name);
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, name);
        var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
            new { type = "GROOM", maxCapacity }), HttpStatusCode.Created);
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        var invitation = await Create(owner, root, "Gia đình anh Minh", invited);
        await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
        return new(factory, owner, factory.CreateHttpsClient(), wedding.Id, reception.Id, root, invitation,
            invitation.InvitationPath!.Split('/').Last());
    }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SmallHouseholdGrowingToSixIsAddedWithoutApproval() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await using var s = await Start(db, "auto-six", invited: 4);
        var saved = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(0, "ATTENDING", 6)), HttpStatusCode.Created);
        Assert.Equal(6, saved.PartySize);
        Assert.Null(saved.PendingRequest);
        Assert.False(saved.OverLimit);
        Assert.Equal(6, saved.Participants.Count(p => p.AttendanceStatus == "ATTENDING"));
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == s.Invitation.Id);
        Assert.Equal(6, invitation.ExpectedPeople);
        Assert.Equal(0, await db.Set<RsvpChangeRequest>().CountAsync(r => r.GuestId == s.Invitation.Id));
        Assert.True(await db.AuditLogs.AnyAsync(a => a.EntityId == s.Invitation.Id && a.Action == "RSVP_EXTRA_PLACES_ALLOCATED"));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NamedCompanionsWithinSixAreAddedWithoutApproval() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await using var s = await Start(db, "auto-named", invited: 2);
        var form = (await s.Guest.GetFromJsonAsync<RsvpDto>($"/api/rsvp/{s.Token}"))!;
        // The invitation has 2 places; the guest names 2 more people (4 in all).
        var listed = form.Participants.Select(p => new RsvpAttendee(p.Id, p.FullName, "ATTENDING")).ToList();
        while (listed.Count < 2) listed.Add(new RsvpAttendee(null, $"Người đi cùng {listed.Count}", "ATTENDING"));
        var attendees = listed.Concat([new RsvpAttendee(null, "Bé Na", "ATTENDING"), new RsvpAttendee(null, "Bà nội", "ATTENDING")]).ToArray();
        var saved = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}",
            new SubmitRsvp(0, "ATTENDING", Attendees: attendees)), HttpStatusCode.Created);
        Assert.Equal(4, saved.PartySize);
        Assert.Null(saved.PendingRequest);
        Assert.Contains(saved.Participants, p => p.FullName == "Bé Na" && p.AttendanceStatus == "ATTENDING");
        Assert.Contains(saved.Participants, p => p.FullName == "Bà nội" && p.AttendanceStatus == "ATTENDING");
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PartyOverSixWaitsForTheCouple() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await using var s = await Start(db, "auto-seven", invited: 4);
        var saved = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(0, "ATTENDING", 7)), HttpStatusCode.Accepted);
        Assert.Equal(4, saved.PartySize);
        Assert.Equal("EXTRA_PEOPLE", saved.PendingRequest!.Reason);
        Assert.Equal(7, saved.PendingRequest.Change.PartySize);
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == s.Invitation.Id);
        Assert.Equal(4, invitation.ExpectedPeople);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task InvitedLargeFamilyCanStillConfirmItsOwnPlaces() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        // The rule is about growth: places the couple gave on the invitation are always usable.
        await using var s = await Start(db, "auto-large-invited", invited: 8);
        var saved = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(0, "ATTENDING", 8)), HttpStatusCode.Created);
        Assert.Equal(8, saved.PartySize);
        Assert.Null(saved.PendingRequest);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task FullReceptionSendsSmallGrowthToTheCouple() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await using var s = await Start(db, "auto-full", invited: 2, maxCapacity: 3);
        var saved = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(0, "ATTENDING", 4)), HttpStatusCode.Accepted);
        Assert.Equal(2, saved.PartySize);
        Assert.Equal("EXTRA_PEOPLE", saved.PendingRequest!.Reason);
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == s.Invitation.Id);
        Assert.Equal(2, invitation.ExpectedPeople);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AfterTheDeadlineSmallGrowthWaitsForTheCouple() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await using var s = await Start(db, "auto-late", invited: 2);
        var first = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(0, "ATTENDING", 2)), HttpStatusCode.Created);
        await PassDeadline(db, s.ReceptionId);
        var late = await Read<RsvpDto>(await s.Guest.PutAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(first.Version, "ATTENDING", 3)), HttpStatusCode.Accepted);
        Assert.Equal(2, late.PartySize);
        Assert.Equal("DEADLINE_PASSED", late.PendingRequest!.Reason);
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == s.Invitation.Id);
        Assert.Equal(2, invitation.ExpectedPeople);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RejectedExtraPeopleKeepOfficialAttendanceAndNeverTellTheGuestRejected() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await using var s = await Start(db, "reject-view", invited: 4);
        var form = (await s.Guest.GetFromJsonAsync<RsvpDto>($"/api/rsvp/{s.Token}"))!;
        // 4 places; the guest asks for 9 people in all, so 5 of them wait for the couple.
        var listed = form.Participants.Select(p => new RsvpAttendee(p.Id, p.FullName, "ATTENDING")).ToList();
        var attendees = listed.Concat(Enumerable.Range(1, 9 - listed.Count).Select(i => new RsvpAttendee(null, $"Khách thêm {i}", "ATTENDING"))).ToArray();
        var queued = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}",
            new SubmitRsvp(0, "ATTENDING", Attendees: attendees)), HttpStatusCode.Accepted);
        Assert.Equal(4, queued.PartySize);
        Assert.Equal(HttpStatusCode.OK, (await s.Owner.PostAsync(s.Root + $"/rsvps/requests/{queued.PendingRequest!.Id}/reject", null)).StatusCode);

        var view = (await s.Guest.GetFromJsonAsync<RsvpDto>($"/api/rsvp/{s.Token}"))!;
        // Official attendance stays at the 4 places the couple gave; the guest's own receipt (Response) is a separate record.
        Assert.Equal(4, view.PartySize);
        Assert.Equal(4, view.Participants.Count(p => p.AttendanceStatus == "ATTENDING"));
        Assert.Null(view.PendingRequest);
        // The guest is never told "rejected": the family contacts them personally.
        Assert.DoesNotContain("từ chối", view.ReceiptNotice ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("từ chối", view.Message ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, await db.Set<InvitationSlot>().CountAsync(x => x.InvitationId == s.Invitation.Id && x.ArchivedAt == null));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RejectedLateAnswerKeepsTheEarlierOfficialAnswer() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await using var s = await Start(db, "reject-late", invited: 2);
        var first = await Read<RsvpDto>(await s.Guest.PostAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(0, "ATTENDING", 2)), HttpStatusCode.Created);
        await PassDeadline(db, s.ReceptionId);
        var late = await Read<RsvpDto>(await s.Guest.PutAsJsonAsync($"/api/rsvp/{s.Token}", new SubmitRsvp(first.Version, "DECLINED")), HttpStatusCode.Accepted);
        Assert.Equal(HttpStatusCode.OK, (await s.Owner.PostAsync(s.Root + $"/rsvps/requests/{late.PendingRequest!.Id}/reject", null)).StatusCode);
        var view = (await s.Guest.GetFromJsonAsync<RsvpDto>($"/api/rsvp/{s.Token}"))!;
        Assert.Equal(("ATTENDING", 2), (view.Status, view.PartySize));
        Assert.DoesNotContain("từ chối", view.ReceiptNotice ?? "", StringComparison.OrdinalIgnoreCase);
    });

    private static async Task PassDeadline(InviteMeDbContext db, Guid receptionId) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE inviteme.wedding_receptions SET \"RsvpOpensAt\" = now() - interval '2 days', \"RsvpDeadline\" = now() - interval '1 day' WHERE \"Id\" = {receptionId}");

    private static async Task<PlanningGuestDto> Create(HttpClient client, string root, string name, int people)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, root + "/guest-planning/guests") { Content = JsonContent.Create(new CreatePlanningGuest(name, ExpectedPeople: people)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<PlanningGuestDto>(await client.SendAsync(request), HttpStatusCode.Created);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

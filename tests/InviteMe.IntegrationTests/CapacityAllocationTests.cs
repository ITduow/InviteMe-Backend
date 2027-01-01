using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Billing;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class CapacityAllocationTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ExtraPeopleArePendingUntilBothLimitsAllowApproval() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "capacity");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "capacity-partial");
        var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 2 }), HttpStatusCode.Created);
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        var guest = await Create(owner, root, "Anh An", 2);
        reception = await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
        using var anon = factory.CreateHttpsClient();
        var token = guest.InvitationPath!.Split('/').Last();
        var saved = await Read<RsvpDto>(await anon.PostAsJsonAsync($"/api/rsvp/{token}", await anon.AnswerFor($"/api/rsvp/{token}", 0, "ATTENDING", 5)), HttpStatusCode.Accepted);
        Assert.Equal(2, saved.PartySize);
        Assert.Equal(2, saved.Participants.Count(p => p.AttendanceStatus == "ATTENDING"));
        Assert.Equal("EXTRA_PEOPLE", saved.PendingRequest!.Reason);
        Assert.Equal(5, saved.PendingRequest.Change.PartySize);
        var approve = root + $"/rsvps/requests/{saved.PendingRequest.Id}/approve";
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PostAsync(approve, null)).StatusCode);
        Assert.Equal(2, (await anon.GetFromJsonAsync<RsvpDto>($"/api/rsvp/{token}"))!.PartySize);
        var import = new PlanningImport([new(2, "Another", ExpectedPeople: 1)], Decisions: [new(2, "CREATE_SEPARATE")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(root + "/guest-planning/imports/check", import), HttpStatusCode.OK);
        Assert.Equal(0, preview.CapacityRemaining);
        var commit = new HttpRequestMessage(HttpMethod.Post, root + "/guest-planning/imports") { Content = JsonContent.Create(import with { PreviewToken = preview.PreviewToken }) };
        commit.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.SendAsync(commit)).StatusCode);
        reception = await Read<ReceptionDto>(await owner.PutAsJsonAsync(root, new UpdateReception(reception.Version, reception.Name, null, null, "Asia/Ho_Chi_Minh", null, null, null, 5)), HttpStatusCode.OK);
        var accepted = await Read<RsvpDto>(await owner.PostAsync(approve, null), HttpStatusCode.OK);
        Assert.Equal(5, accepted.PartySize);
        Assert.Null(accepted.PendingRequest);
        Assert.Equal(5, accepted.Participants.Count(p => p.AttendanceStatus == "ATTENDING"));
        Assert.Equal(5, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PutAsJsonAsync(root, new UpdateReception(reception.Version, reception.Name, null, null, "Asia/Ho_Chi_Minh", null, null, null, 4))).StatusCode);
        var current = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(g => g.Members).AsNoTracking().SingleAsync(g => g.Id == guest.Id);
        Assert.Equal(5, current.NamedGuestCount);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task FullWeddingQuotaBlocksApprovalButNotOriginalInvitedRsvp() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "quota-extra");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "quota-extra");
        var free = await db.Set<InviteMe.Domain.Billing.Plan>().SingleAsync(p => p.Code == "FREE");
        db.Add(InviteMe.Domain.Billing.Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai" }), HttpStatusCode.Created);
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        var guest = await Create(owner, root, "Anh An", 2);
        foreach (var n in new[] { 10, 10, 10, 10, 8 }) await Create(owner, root, "Filler " + Guid.NewGuid().ToString("N"), n);
        reception = await ReceptionRsvpFixture.Open(owner, wedding.Id, reception.Id);
        using var anon = factory.CreateHttpsClient();
        var token = guest.InvitationPath!.Split('/').Last();
        var saved = await Read<RsvpDto>(await anon.PostAsJsonAsync($"/api/rsvp/{token}", new SubmitRsvp(0, "ATTENDING", 2)), HttpStatusCode.Created);
        var extra = await Read<RsvpDto>(await anon.PutAsJsonAsync($"/api/rsvp/{token}", await anon.AnswerFor($"/api/rsvp/{token}", saved.Version, "ATTENDING", 5)), HttpStatusCode.Accepted);
        Assert.Equal(2, extra.PartySize);
        var denied = await owner.PostAsync(root + $"/rsvps/requests/{extra.PendingRequest!.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("PLAN_LIMIT_REACHED", await denied.Content.ReadAsStringAsync());
        var reverted = await Read<RsvpDto>(await anon.PutAsJsonAsync($"/api/rsvp/{token}", new SubmitRsvp(extra.Version, "ATTENDING", 2)), HttpStatusCode.OK);
        Assert.Null(reverted.PendingRequest);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AddArchiveRestoreAndMixedImportUseTheSameAllocatedCapacity() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "mixed-capacity");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "mixed-capacity");
        var reception = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 3 }), HttpStatusCode.Created);
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        var guest = await Create(owner, root, "Original", 2);
        var archived = await Read<ArchivePlanningGuestResult>(await owner.DeleteAsync(root + $"/guest-planning/guests/{guest.Id}?expectedVersion={guest.Version}"), HttpStatusCode.OK);
        var filler = await Create(owner, root, "Filler", 2);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PostAsync(root + $"/guest-planning/guests/{guest.Id}/restore?expectedVersion={archived.Version}", null)).StatusCode);
        await Read<ArchivePlanningGuestResult>(await owner.DeleteAsync(root + $"/guest-planning/guests/{filler.Id}?expectedVersion={filler.Version}"), HttpStatusCode.OK);
        guest = await Read<PlanningGuestDto>(await owner.PostAsync(root + $"/guest-planning/guests/{guest.Id}/restore?expectedVersion={archived.Version}", null), HttpStatusCode.OK);
        // A+ Sprint 5 retired UPDATE in reception-scoped import (only CREATE_SEPARATE and SKIP are supported).
        var unsupportedUpdate = new PlanningImport(
            [new(2, "Original", ExpectedPeople: 1)],
            Decisions: [new(2, "UPDATE", guest.Id, guest.Version, ["expectedPeople"])]);
        var unsupportedPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(root + "/guest-planning/imports/check", unsupportedUpdate), HttpStatusCode.OK);
        Assert.Contains(unsupportedPreview.Errors, e => e.Code == "IMPORT_ACTION_NOT_SUPPORTED");

        var import = new PlanningImport([new(2, "Created", ExpectedPeople: 1), new PlanningRow(3, "Skipped", ExpectedPeople: 10).Named()],
            Decisions: [new(2, "CREATE_SEPARATE"), new(3, "SKIP")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(root + "/guest-planning/imports/check", import), HttpStatusCode.OK);
        Assert.Equal(1, preview.CapacityRemaining);
        var request = new HttpRequestMessage(HttpMethod.Post, root + "/guest-planning/imports") { Content = JsonContent.Create(import with { PreviewToken = preview.PreviewToken }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var result = await Read<PlanningImportResult>(await owner.SendAsync(request), HttpStatusCode.Created);
        Assert.Equal((1, 0, 1), (result.CreatedGuestCount, result.UpdatedGuestCount, result.SkippedCount));
        var capacity = await owner.GetFromJsonAsync<PlanningCapacityDto>(root + "/guest-planning/capacity");
        Assert.Equal(3, capacity!.Allocated);
        Assert.Equal(0, capacity.Remaining);
    });

    private static async Task<PlanningGuestDto> Create(HttpClient client, string root, string name, int people)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, root + "/guest-planning/guests") { Content = JsonContent.Create(new CreatePlanningGuest(name, ExpectedPeople: people).Named()) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<PlanningGuestDto>(await client.SendAsync(request), HttpStatusCode.Created);
    }
    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

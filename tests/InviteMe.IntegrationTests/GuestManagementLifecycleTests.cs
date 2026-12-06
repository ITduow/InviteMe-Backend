using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class GuestManagementLifecycleTests
{
    [PostgreSqlFact]
    public Task GroupMatrixAndEditsFollowPublicationAndEachReceptionLock() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "guest-lifecycle-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "guest-lifecycle");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception(InviteMe.Domain.Weddings.WeddingReceptionType.GROOM, MaxCapacity: 20, DefaultPartySlots: 2, AllowExtraSlotRequests: false)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception(InviteMe.Domain.Weddings.WeddingReceptionType.BRIDE, MaxCapacity: 20, DefaultPartySlots: 3)));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning/guests") { Content = JsonContent.Create(new CreatePlanningGuest("An")) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(request));
        Assert.Equal(2, created.ExpectedPeople);
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == created.Id);
        var root = $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{invitation.WeddingGuestId}";
        async Task<WeddingGuestRowDto> Get() => await Read<WeddingGuestRowDto>(await owner.GetAsync(root));
        var row = await Get();
        Assert.False(row.Published);
        Assert.Equal("UNPUBLISHED", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);
        Assert.Single(row.Members);
        Assert.Equal(1, row.Receptions.Single(r => r.ReceptionId == groom.Id).UnnamedSlots);
        var nhi = await Read<PartyMemberDto>(await owner.PostAsJsonAsync(root + "/members", new CreatePartyMember(Guid.NewGuid(), "Nhi")));
        row = await Get();
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 2), new(bride.Id, 3)], row.Version)));
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, true, "PENDING")));
        Assert.Equal("PENDING", row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception[groom.Id]);
        Assert.False(row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception.ContainsKey(bride.Id));
        var slot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.ReceptionId == groom.Id && s.PersonGuestId == nhi.Id);
        var table = new PlanningTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Family table", Capacity = 5 };
        db.Add(table); db.Entry(table).Property("ReceptionId").CurrentValue = groom.Id;
        var seat = new PlanningSeatAssignment { PlaceId = slot.Id, TableId = table.Id, SeatNumber = 1 };
        db.Add(seat);
        await db.SaveChangesAsync();
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, false)));
        Assert.Equal(5, row.TotalSlots);
        Assert.True(await db.Set<PlanningSeatAssignment>().IgnoreQueryFilters().AnyAsync(s => s.PlaceId == slot.Id));
        row = await Read<WeddingGuestRowDto>(await owner.PostAsJsonAsync(root + "/publish", new PublishParty(row.Version, groom.Id)));
        Assert.True(row.Published);
        Assert.Equal("OPEN", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);
        Assert.Equal("UNPUBLISHED", row.Receptions.Single(r => r.ReceptionId == bride.Id).Phase);
        await Problem("RSVP_OPEN_EDIT_BLOCKED", await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, true, "ATTENDING")));
        await Problem("PARTY_ALREADY_PUBLISHED", await owner.DeleteAsync(root + $"/members/{nhi.Id}?expectedVersion={row.Version}"));
        await Problem("PARTY_ALREADY_PUBLISHED", await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 2)], row.Version)));
        await Problem("PARTY_ALREADY_PUBLISHED", await owner.PutAsJsonAsync(root, new UpdateParty(row.Version, row.RecipientName, row.Honorific, row.Side, row.Group, row.Phone, row.Email, row.Note, nhi.Id)));
        var stale = row;
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 3), new(bride.Id, 3)], row.Version)));
        var conflict = await owner.PutAsJsonAsync(root, new UpdateParty(stale.Version, stale.RecipientName, stale.Honorific, stale.Side, stale.Group, stale.Phone, stale.Email, "stale", stale.LeaderGuestId));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        await Problem("RSVP_OPEN_EDIT_BLOCKED", await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 2), new(bride.Id, 3)], row.Version)));
        var lockPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/rsvps/locks";
        Assert.True((await owner.PutAsJsonAsync(lockPath, new LockRsvps(true, [created.Id]))).IsSuccessStatusCode);
        row = await Get();
        Assert.Equal("LOCKED", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, true, "ATTENDING")));
        Assert.Equal(1, row.Receptions.Single(r => r.ReceptionId == groom.Id).ConfirmedPartySize);
        Assert.Equal("ATTENDING", row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception[groom.Id]);
        Assert.False(row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception.ContainsKey(bride.Id));
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(nhi.Id.ToString(), groom.Id, false)));
        Assert.Equal(6, row.TotalSlots);
        Assert.Equal(0, row.TotalConfirmed);
        Assert.False(row.Members.Single(m => m.Key == nhi.Id.ToString()).StatusByReception.ContainsKey(groom.Id));
        var page = await Read<WeddingGuestListPage>(await owner.GetAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests?search=Nhi"));
        Assert.Single(page.Items);
        Assert.Equal(2, page.Summary.NamedGuests);
        Assert.DoesNotContain(page.Items.SelectMany(p => p.Members), m => m.Key.StartsWith("SLOT:"));
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/member-reception", new ToggleMemberReception(row.LeaderGuestId!.Value.ToString(), groom.Id, false)));
        await db.Set<PlanningSeatAssignment>().IgnoreQueryFilters().Where(s => s.PlaceId == slot.Id).ExecuteDeleteAsync();
        row = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(root + "/receptions", new SetWeddingGuestReceptions([new(groom.Id, 0), new(bride.Id, 3)], row.Version)));
        var zero = row.Receptions.Single(r => r.ReceptionId == groom.Id);
        Assert.NotNull(zero.PlanningGuestId);
        Assert.Equal(0, zero.ExpectedPeople);
        Assert.Equal("LOCKED", zero.Phase);
        var newer = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{groom.Id}", new UpdateReception(groom.Version, null, null, groom.Timezone, null, null, DateTimeOffset.UtcNow.AddHours(-1), 20)));
        await Problem("RSVP_REOPEN_BLOCKED", await owner.PutAsJsonAsync(lockPath, new LockRsvps(false, [created.Id])));
        row = await Get();
        Assert.Equal("EXPIRED", row.Receptions.Single(r => r.ReceptionId == groom.Id).Phase);
    });

    [PostgreSqlFact]
    public Task ReceptionDefaultsApplyToBlankImportAndExtraRequestsCanBeDisabled() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "default-slots-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "default-slots");
        var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception(InviteMe.Domain.Weddings.WeddingReceptionType.GROOM, DefaultPartySlots: 2, AllowExtraSlotRequests: false)));
        var path = $"/api/weddings/{wedding.Id}/guest-planning/imports";
        var input = new PlanningImport([new(2, "An", ExpectedPeople: null)], DefaultReceptionIds: [rec.Id], Decisions: [new(2, "CREATE_SEPARATE")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(path + "/check", input));
        Assert.Equal(2, preview.ProposedPlaces);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(input with { PreviewToken = preview.PreviewToken }) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await Read<PlanningImportResult>(await owner.SendAsync(request));
        var id = Assert.Single(imported.Items).GuestId;
        var invitation = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == id);
        var updated = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{rec.Id}", new UpdateReception(rec.Version, null, null, rec.Timezone, null, null, null, null, DefaultPartySlots: 4, AllowExtraSlotRequests: false)));
        Assert.Equal(4, updated.DefaultPartySlots);
        Assert.Equal(2, invitation.ExpectedPeople);
        using var guest = factory.CreateHttpsClient();
        await Problem("EXTRA_REQUESTS_DISABLED", await guest.PostAsJsonAsync($"/api/rsvp/{invitation.InvitationToken}", new SubmitRsvp(0, "ATTENDING", 3)));
        var answer = await Read<RsvpDto>(await guest.PostAsJsonAsync($"/api/rsvp/{invitation.InvitationToken}", new SubmitRsvp(0, "ATTENDING", 2)));
        Assert.Equal(2, answer.PartySize);
    });

    private static async Task Problem(string code, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
    }
    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

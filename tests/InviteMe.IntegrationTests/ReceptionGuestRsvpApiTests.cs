using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionGuestRsvpApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ConcurrentReceptionsShareQuotaIncludingUnmigratedLegacyAndArchiveRestore() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "scoped-quota-owner");
        var at = DateTimeOffset.UtcNow.AddMonths(3);
        var wedding = await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings",
            new CreateWeddingInput("Quota test", "scoped-quota", at, "Shared hall", "Shared address", 200, at.AddDays(-7))), HttpStatusCode.Created);
        var legacyId = Guid.NewGuid();
        var legacy = new ReceptionInvitation { Id = legacyId, WeddingId = wedding.Id, PartyName = "Preserved legacy",
            InvitationToken = new string('b', 64), Version = 7 };
        db.Add(legacy);
        PlanningTestData.AddNamedMembers(db, legacy, 46, "PENDING");
        await db.SaveChangesAsync();
        // Two receptions on FREE so the shared FREE guest quota (50) is what this test exercises.
        await PlanApiTests.SetReceptionLimit(db, InviteMe.Domain.Billing.Plan.Free, 2);
        var groom = await CreateReception(owner, wedding.Id, "GROOM");
        var bride = await CreateReception(owner, wedding.Id, "BRIDE");
        var responses = await Task.WhenAll(CreateGuest(owner, wedding.Id, groom.Id, new CreatePlanningGuest("Groom family").Named(3)),
            CreateGuest(owner, wedding.Id, bride.Id, new CreatePlanningGuest("Bride family").Named(3)));
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Created);
        var rejected = Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Forbidden);
        Assert.Equal(PlanRules.LimitReached, (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var guest = (await responses.Single(x => x.StatusCode == HttpStatusCode.Created).Content.ReadFromJsonAsync<PlanningGuestDto>())!;
        Assert.NotNull(guest.ReceptionId);
        var ownReception = guest.ReceptionId!.Value;
        var otherReception = ownReception == groom.Id ? bride.Id : groom.Id;
        var own = GuestPath(wedding.Id, ownReception);
        var other = GuestPath(wedding.Id, otherReception);
        Assert.Contains($"/receptions/{ownReception}/", responses.Single(x => x.StatusCode == HttpStatusCode.Created).Headers.Location!.ToString());
        Assert.Equal(49, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        Assert.Empty((await owner.GetFromJsonAsync<PlanningGuestPage>(other + "/guests"))!.Items);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(other + $"/guests/{guest.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync(other + $"/guests/{guest.Id}?expectedVersion={guest.Version}")).StatusCode);
        var oldPage = (await owner.GetFromJsonAsync<PlanningGuestPage>($"/api/weddings/{wedding.Id}/guest-planning/guests"))!;
        Assert.Equal(legacyId, Assert.Single(oldPage.Items).Id);
        var archived = await Read<ArchivePlanningGuestResult>(await owner.DeleteAsync(own + $"/guests/{guest.Id}?expectedVersion={guest.Version}"), HttpStatusCode.OK);
        var filling = await Read<PlanningGuestDto>(await CreateGuest(owner, wedding.Id, otherReception, new CreatePlanningGuest("Other allocation").Named(4)), HttpStatusCode.Created);
        var restore = own + $"/guests/{guest.Id}/restore?expectedVersion={archived.Version}";
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsync(restore, null)).StatusCode);
        Assert.Equal(50, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        await Read<ArchivePlanningGuestResult>(await owner.DeleteAsync(other + $"/guests/{filling.Id}?expectedVersion={filling.Version}"), HttpStatusCode.OK);
        var restored = await Read<PlanningGuestDto>(await owner.PostAsync(restore, null), HttpStatusCode.OK);
        Assert.Equal(49, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(x => x.WeddingId == wedding.Id && x.ArchivedAt == null).SumAsync(x => x.Members.Count(s => s.ArchivedAt == null)));
        // Under A+ Sprint 5, reception-scoped import rejects UPDATE; slot resizing uses the party reception-slots endpoint.
        var retiredUpdate = new PlanningImport([new(2, restored.RecipientName, ExpectedPeople: 4)],
            Decisions: [new(2, "UPDATE", restored.Id, restored.Version, ["expectedPeople"])]);
        var retiredCheck = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(own + "/imports/check", retiredUpdate), HttpStatusCode.OK);
        Assert.Contains(retiredCheck.Errors, e => e.Code == "IMPORT_ACTION_NOT_SUPPORTED");

        async Task<HttpResponseMessage> ChangeAllowance(int allowance)
        {
            var currentRow = await Read<WeddingGuestRowDto>(
                await owner.GetAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{restored.PartyId}"),
                HttpStatusCode.OK);
            return await owner.PutAsJsonAsync(
                $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{restored.PartyId}/additional-guest-allowance",
                new SetAdditionalGuestAllowance(allowance, currentRow.Version, ownReception));
        }
        await Read<WeddingGuestRowDto>(await ChangeAllowance(1), HttpStatusCode.OK);
        var increased = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == restored.Id);
        // The three named people stay; the fourth place is an allowance and uses no plan quota until somebody fills it.
        Assert.Equal(1, increased.AdditionalGuestAllowance);
        Assert.Equal(3, await db.Set<Guest>().IgnoreQueryFilters().CountAsync(x => x.ReceptionInvitationId == restored.Id && x.ArchivedAt == null));
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateGuest(owner, wedding.Id, otherReception, new CreatePlanningGuest("Over the plan").Named(2))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ChangeAllowance(-1)).StatusCode); // cannot go below the named people
        Assert.Equal(49, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        var retained = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == legacyId)
            .Select(x => new { NamedGuestCount = x.Members.Count(m => m.ArchivedAt == null), x.Version, x.InvitationToken, ReceptionId = EF.Property<Guid?>(x, "ReceptionId") })
            .SingleAsync();
        Assert.Equal((46, 7, new string('b', 64)), (retained.NamedGuestCount, retained.Version, retained.InvitationToken));
        Assert.Null(retained.ReceptionId);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ContactsPreviewDeadlineAndRsvpHistoryAreReceptionScopedWithAdditionalPeopleRequests() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "scoped-rsvp-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "scoped-rsvp");
        var groom = await CreateReception(owner, wedding.Id, "GROOM");
        var bride = await CreateReception(owner, wedding.Id, "BRIDE");
        var now = DateTimeOffset.UtcNow;
        foreach (var (reception, deadline) in new[] { (groom, now.AddDays(-1)), (bride, now.AddDays(10)) })
            await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{reception.Id}",
                new UpdateReception(reception.Version, reception.Name, now.AddDays(20), null, "Asia/Ho_Chi_Minh", "Reception hall", null, deadline, 20)), HttpStatusCode.OK);
        var groomPath = GuestPath(wedding.Id, groom.Id);
        var bridePath = GuestPath(wedding.Id, bride.Id);
        var a = await Read<PlanningGuestDto>(await CreateGuest(owner, wedding.Id, groom.Id, new CreatePlanningGuest("Groom guest", Phone: "0901234567").Named(2)), HttpStatusCode.Created);
        var partyId = a.Id;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{partyId}/additional-guest-allowance",
            new SetAdditionalGuestAllowance(0, a.Version, bride.Id))).StatusCode);
        var b = await Read<PlanningGuestDto>(await CreateGuest(owner, wedding.Id, bride.Id, new CreatePlanningGuest("Groom guest", Phone: "0901234567").Named(2)), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Conflict, (await CreateGuest(owner, wedding.Id, groom.Id, new("Groom guest", Phone: "0901234567"))).StatusCode);
        var input = new PlanningImport([new(2, "New import", ExpectedPeople: 1)]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(groomPath + "/imports/check", input), HttpStatusCode.OK);
        using var wrongPreview = new HttpRequestMessage(HttpMethod.Post, bridePath + "/imports")
        { Content = JsonContent.Create(input with { PreviewToken = preview.PreviewToken, Decisions = [new(2, "CREATE_SEPARATE")] }) };
        wrongPreview.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await owner.SendAsync(wrongPreview)).StatusCode);
        var groomPolicyPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/rsvp-settings";
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(groomPolicyPath, new SaveRsvpSettings(0)), HttpStatusCode.OK);
        var bridePolicy = (await owner.GetFromJsonAsync<RsvpSettingsDto>($"/api/weddings/{wedding.Id}/receptions/{bride.Id}/rsvp-settings"))!;
        Assert.Equal((0, bride.Id), (bridePolicy.AutoApproveExtraLimit, bridePolicy.ReceptionId));
        Assert.Equal(0, await db.Set<InviteMe.Domain.Rsvps.WeddingRsvpSettings>().CountAsync());
        var tokens = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(x => x.WeddingId == wedding.Id)
            .ToDictionaryAsync(x => x.Id, x => x.InvitationToken!);
        foreach (var reception in new[] { groom, bride })
        {
            var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
            var current = (await owner.GetFromJsonAsync<ReceptionDto>(root))!;
            await Read<ReceptionDto>(await owner.PutAsJsonAsync(root + "/rsvp-window",
                new { expectedVersion = current.Version, opensAt = now.AddDays(-2), deadline = current.RsvpDeadline, locked = false }), HttpStatusCode.OK);
        }
        using var anonymous = factory.CreateHttpsClient();
        var queued = await Read<RsvpDto>(await anonymous.PostAsJsonAsync($"/api/rsvp/{tokens[a.Id]}", new SubmitRsvp(0, "ATTENDING", 2)), HttpStatusCode.Accepted);
        Assert.Equal(groom.Id, queued.ReceptionId);
        var accepted = await Read<RsvpDto>(await anonymous.PostAsJsonAsync($"/api/rsvp/{tokens[b.Id]}", await anonymous.AnswerFor($"/api/rsvp/{tokens[b.Id]}", 0, "ATTENDING", 4)), HttpStatusCode.Accepted);
        Assert.False(accepted.OverLimit);
        Assert.Equal(2, accepted.PartySize);
        Assert.Equal("EXTRA_PEOPLE", accepted.PendingRequest!.Reason);
        Assert.Equal(bride.Id, accepted.ReceptionId);
        Assert.Equal(4, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.GuestPlaces);
        Assert.NotNull(queued.PendingRequest);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync($"/api/weddings/{wedding.Id}/receptions/{bride.Id}/rsvps/requests/{queued.PendingRequest!.Id}/approve", null)).StatusCode);
        var groomEntity = await db.Set<WeddingReception>().SingleAsync(x => x.Id == groom.Id);
        groomEntity.BeginDeletion(now); await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.GetAsync(groomPath + "/guests")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/rsvp/{tokens[a.Id]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/rsvp/{tokens[b.Id]}")).StatusCode);
    });

    private static string GuestPath(Guid wedding, Guid reception) => $"/api/weddings/{wedding}/receptions/{reception}/guest-planning";
    private static async Task<ReceptionDto> CreateReception(HttpClient owner, Guid wedding, string name) =>
        await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding}/receptions", new CreateReception(LegacyReceptionLabel.Resolve(name), MaxCapacity: 50)), HttpStatusCode.Created);
    private static Task<HttpResponseMessage> CreateGuest(HttpClient owner, Guid wedding, Guid reception, CreatePlanningGuest input)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, GuestPath(wedding, reception) + "/guests") { Content = JsonContent.Create(input) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return owner.SendAsync(request);
    }
    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.True(response.StatusCode == expected, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

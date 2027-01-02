using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class GuestPlanningApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ManualCreateIsIdempotentAndArchiveRevokesAccessAndRemovesActiveSeats() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "manual-guest-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "manual-guest-test");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id, openRsvp: false);
        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning";
        var groupScope = await owner.GetFromJsonAsync<PlanningGroupList>(path + "/groups");
        Assert.True(groupScope!.IsWeddingWide);
        Assert.Contains(GuestGroupKind.FAMILY, groupScope.Items);
        Assert.Contains(GuestGroupKind.VIP, groupScope.Items);
        var key = Guid.NewGuid();
        var input = new CreatePlanningGuest("Nguyễn Thị Mai", "Cô", "BRIDE", GuestGroupKind.FAMILY,
            "0900123456", "Dị ứng đậu phộng", "mai@example.test", AdditionalGuestLimitOverride: 2);

        async Task<HttpResponseMessage> Create(CreatePlanningGuest body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path + "/guests") { Content = JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", key.ToString());
            return await owner.SendAsync(request);
        }

        var created = await Create(input);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var guest = (await created.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
        Assert.Equal("mai@example.test", guest.Email);
        Assert.Equal(GuestGroupKind.FAMILY, guest.Group);
        Assert.Equal(1, guest.GuestCount);
        Assert.NotNull(guest.InvitationPath);
        // One known person; the two places without a name are only an allowance.
        Assert.Equal(2, await db.Set<ReceptionInvitation>().Where(x => x.Id == guest.Id).Select(x => x.AdditionalGuestLimitOverride).SingleAsync());
        Assert.Single(await db.Set<Guest>().Where(x => x.ReceptionInvitationId == guest.Id).ToListAsync());

        var replay = await Create(input);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(guest.Id, (await replay.Content.ReadFromJsonAsync<PlanningGuestDto>())!.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await Create(input with { RecipientName = "Khách khác" })).StatusCode);
        Assert.Equal(1, await db.Set<ReceptionInvitation>().CountAsync(x => x.WeddingId == wedding.Id));

        var updated = await owner.PutAsJsonAsync(path + $"/guests/{guest.Id}",
            new UpdatePlanningGuest(guest.Version, guest.RecipientName, input.Honorific, "BRIDE", GuestGroupKind.VIP,
                input.Phone, input.Note, input.Email));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var updatedDetail = await owner.GetFromJsonAsync<JsonElement>(path + $"/guests/{guest.Id}");
        Assert.Equal("VIP", updatedDetail.GetProperty("group").GetString());
        Assert.Equal("PENDING", updatedDetail.GetProperty("members")[0].GetProperty("person").GetProperty("attendanceStatus").GetString());
        guest = guest with { Version = updatedDetail.GetProperty("version").GetInt32() };

        var planPath = path + "/seating-plan";
        var plan = await owner.GetFromJsonAsync<PlanningSeatingDto>(planPath);
        var table = await owner.PatchAsJsonAsync(planPath, new ChangePlanningSeating(plan!.Version, "CREATE_TABLE",
            Name: "Bàn kiểm thử", Capacity: 4));
        Assert.Equal(HttpStatusCode.OK, table.StatusCode);
        plan = await owner.GetFromJsonAsync<PlanningSeatingDto>(planPath);
        Assert.Equal(1, plan!.Places.Count(x => x.ReceptionInvitationId == guest.Id));
        Assert.Single(plan.Tables);
        var move = await owner.PatchAsJsonAsync(planPath, new ChangePlanningSeating(plan.Version, "MOVE_PLACES",
            TableId: plan.Tables[0].Id, GuestIds: [plan.Places.First(x => x.ReceptionInvitationId == guest.Id).Id]));
        Assert.Equal(HttpStatusCode.OK, move.StatusCode);
        plan = await owner.GetFromJsonAsync<PlanningSeatingDto>(planPath);
        Assert.Single(plan!.Assignments);

        var tokenBeforeArchive = await db.Set<ReceptionInvitation>().Where(x => x.Id == guest.Id)
            .Select(x => x.InvitationToken).SingleAsync();
        using var guestClient = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.OK, (await guestClient.GetAsync($"/api/rsvp/{tokenBeforeArchive}")).StatusCode);
        var archive = await owner.DeleteAsync(path + $"/guests/{guest.Id}?expectedVersion={guest.Version}");
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        var archived = await archive.Content.ReadFromJsonAsync<ArchivePlanningGuestResult>();
        Assert.Equal(guest.Version + 1, archived!.Version);
        Assert.NotEqual(default, archived.ArchivedAt);
        var stored = await db.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.Id == guest.Id);
        Assert.Null(stored.InvitationToken);
        Assert.NotNull(stored.ArchivedAt);
        Assert.Equal(1, await db.Set<ReceptionInvitation>().CountAsync(x => x.WeddingId == wedding.Id));
        Assert.Empty((await owner.GetFromJsonAsync<PlanningGuestPage>(path + "/guests"))!.Items);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path + $"/guests/{guest.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PutAsJsonAsync(path + $"/guests/{guest.Id}",
            new UpdatePlanningGuest(guest.Version, "Mai", null, "BRIDE", GuestGroupKind.OTHER, null, null, null))).StatusCode);
        Assert.Empty((await owner.GetFromJsonAsync<PlanningSeatingDto>(planPath))!.Assignments);
        Assert.Equal(plan.Version + 1, (await owner.GetFromJsonAsync<PlanningSeatingDto>(planPath))!.Version);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/guest-invitations/{tokenBeforeArchive}/qr")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/rsvp/{tokenBeforeArchive}")).StatusCode);

        var archivedPage = await owner.GetFromJsonAsync<PlanningGuestPage>(path + "/guests?archivedOnly=true");
        var archivedGuest = Assert.Single(archivedPage!.Items);
        Assert.Equal(guest.Id, archivedGuest.Id);
        Assert.NotNull(archivedGuest.ArchivedAt);
        var archivedDetail = await owner.GetFromJsonAsync<JsonElement>(path + $"/guests/{guest.Id}?includeArchived=true");
        Assert.Equal(guest.Id, archivedDetail.GetProperty("id").GetGuid());
        Assert.NotEqual(JsonValueKind.Null, archivedDetail.GetProperty("archivedAt").ValueKind);

        var restorePath = path + $"/guests/{guest.Id}/restore?expectedVersion={archivedGuest.Version}";
        var restoredResponse = await owner.PostAsync(restorePath, content: null);
        Assert.Equal(HttpStatusCode.OK, restoredResponse.StatusCode);
        var restored = (await restoredResponse.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
        Assert.Equal(archivedGuest.Version + 1, restored.Version);
        Assert.NotNull(restored.InvitationPath);
        Assert.NotEqual($"/invite/{tokenBeforeArchive}", restored.InvitationPath);
        var newToken = await db.Set<ReceptionInvitation>().Where(x => x.Id == guest.Id).Select(x => x.InvitationToken).SingleAsync();
        Assert.NotNull(newToken);
        Assert.Equal(HttpStatusCode.OK, (await guestClient.GetAsync($"/api/rsvp/{newToken}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guestClient.GetAsync($"/api/rsvp/{tokenBeforeArchive}")).StatusCode);
        var restoreReplay = await owner.PostAsync(restorePath, content: null);
        Assert.Equal(HttpStatusCode.OK, restoreReplay.StatusCode);
        Assert.Equal(restored.InvitationPath, (await restoreReplay.Content.ReadFromJsonAsync<PlanningGuestDto>())!.InvitationPath);
        Assert.Single((await owner.GetFromJsonAsync<PlanningGuestPage>(path + "/guests"))!.Items);
        Assert.Empty((await owner.GetFromJsonAsync<PlanningGuestPage>(path + "/guests?archivedOnly=true"))!.Items);
        Assert.Empty((await owner.GetFromJsonAsync<PlanningSeatingDto>(planPath))!.Assignments);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ManualCreateRequiresConfirmationForSameNameAndNormalizedPhone() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "manual-guest-duplicate-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "manual-guest-duplicate-test");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id);
        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning/guests";

        async Task<PlanningGuestDto> Create(CreatePlanningGuest input)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(input) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var response = await owner.SendAsync(request);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
        }

        var first = await Create(new("An Nguyễn", Phone: "+84 (900) 123-456"));
        var duplicateRequest = new HttpRequestMessage(HttpMethod.Post, path)
        { Content = JsonContent.Create(new CreatePlanningGuest("An Nguyễn", Phone: "0900123456")) };
        duplicateRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var duplicate = await owner.SendAsync(duplicateRequest);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("LOCAL_DUPLICATE_CONFIRMATION_REQUIRED", (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.False(first.PossibleDuplicate);
        Assert.Equal(1, await db.Set<ReceptionInvitation>().CountAsync(x => x.WeddingId == wedding.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ScopedCoHostCanOnlyCreateManualGuestsInsideAssignedGroup() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = await CoHostPermissionTests.SignIn(factory, "manual-guest-scoped-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "manual-guest-scoped-cohost");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "manual-guest-scoped-test");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id);
        var assigned = GuestGroupKind.RELATIVES;
        var other = GuestGroupKind.FRIENDS;
        await CoHostPermissionTests.AddCoHostAsync(owner, cohost, wedding.Id, "GUEST_VIEW", "GUEST_EDIT");
        var cohostAccount = (await cohost.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var scope = new UpdateCoHostScopesInput([
            new("GUEST_EDIT", [assigned])
        ]);
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(
            $"/api/weddings/{wedding.Id}/co-hosts/{cohostAccount.Id}/scopes", scope)).StatusCode);

        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning";
        var ownerCreate = new HttpRequestMessage(HttpMethod.Post, path + "/guests")
        {
            Content = JsonContent.Create(new CreatePlanningGuest("Thông tin riêng", Group: other, Phone: "0900123456"))
        };
        ownerCreate.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var ownerCreated = await owner.SendAsync(ownerCreate);
        Assert.True(ownerCreated.StatusCode == HttpStatusCode.Created, await ownerCreated.Content.ReadAsStringAsync());
        var groups = await cohost.GetFromJsonAsync<PlanningGroupList>(path + "/groups");
        Assert.False(groups!.IsWeddingWide);
        Assert.Equal(assigned, Assert.Single(groups.Items));

        async Task<HttpResponseMessage> Create(CreatePlanningGuest input)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path + "/guests") { Content = JsonContent.Create(input) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await cohost.SendAsync(request);
        }

        var missingGroup = await Create(new("Thiếu nhóm"));
        Assert.Equal(HttpStatusCode.NotFound, missingGroup.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Create(new("Ngoài scope", Group: other))).StatusCode);
        var valid = await Create(new("Trong scope", Group: assigned, Phone: "0900123456"));
        // A shared phone alone must not expose an out-of-scope invitation.
        Assert.DoesNotContain("Thông tin riêng", await valid.Content.ReadAsStringAsync());
        Assert.True(valid.StatusCode == HttpStatusCode.Created, await valid.Content.ReadAsStringAsync());
        var guest = (await valid.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
        Assert.Equal(assigned, guest.Group);
        Assert.False(guest.PossibleDuplicate);
        var visible = await cohost.GetFromJsonAsync<PlanningGuestPage>(path + "/guests");
        Assert.Equal(guest.Id, Assert.Single(visible!.Items).Id);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ImportIsAtomicIdempotentScopedAndCreatesReservedPlaces() => ReceptionFixture.WithApi(async (setup, factory) =>
    {
        using var owner = factory.CreateHttpsClient();
        const string password = "Test-only-Pass123!";
        await owner.PostAsJsonAsync("/api/auth/register", new RegisterAccount("planning@example.test", password, "Planning"));
        var login = await owner.PostAsJsonAsync("/api/auth/login", new LoginAccount("planning@example.test", password));
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<TokenDto>())!.AccessToken);
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "planning-test");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id);
        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning";
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path + "/guests")).StatusCode);
        using var outsider = factory.CreateHttpsClient();
        await outsider.PostAsJsonAsync("/api/auth/register", new RegisterAccount("planning-outsider@example.test", password, "Outsider"));
        var outsiderLogin = await outsider.PostAsJsonAsync("/api/auth/login", new LoginAccount("planning-outsider@example.test", password));
        outsider.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await outsiderLogin.Content.ReadFromJsonAsync<TokenDto>())!.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path + "/guests")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(path + "/imports", new PlanningImport([new(2, "An")]))).StatusCode);
        async Task<HttpResponseMessage> Import(PlanningImport body, Guid key)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path + "/imports") { Content = JsonContent.Create(body) };
            request.Headers.Add("Idempotency-Key", key.ToString());
            return await owner.SendCheckedImportAsync(request);
        }
        var group = GuestGroupKind.FAMILY;
        var good = new PlanningRow(2, "Nguyễn Văn An", "Bác", "BRIDE", group,
            Phone: "0900123456", Email: " an@example.com ");
        var badContact = await Import(new([good, new(7, "Nam", Phone: "abc", Email: "invalid")]), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badContact.StatusCode);
        var contactErrors = (await badContact.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.Contains(contactErrors.EnumerateArray(), x => x.GetProperty("rowNumber").GetInt32() == 7 && x.GetProperty("field").GetString() == "email");
        Assert.Equal(0, await db.Set<ReceptionInvitation>().CountAsync());
        var invalid = await Import(new([good, new(3, "Hoa", Members: Enumerable.Range(30, 12).Select(i => new PlanningImportMember(i, "Guest")).ToArray())]), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(0, await db.Set<ReceptionInvitation>().CountAsync());
        var key = Guid.NewGuid();
        var body = new PlanningImport([good, new(3, "Trần Thị Hoa", Group: GuestGroupKind.VIP)]);
        var response = await Import(body, key);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        Assert.Equal(2, result.CreatedGroupCount); Assert.Equal(2, result.CreatedGuestCount);
        var tokens = await db.Set<ReceptionInvitation>().AsNoTracking()
            .OrderBy(x => x.Id).Select(x => x.InvitationToken).ToArrayAsync();
        Assert.Equal(2, tokens.Length);
        Assert.All(tokens, token => Assert.Matches("^[0-9a-f]{64}$", token!));
        Assert.Equal(tokens.Length, tokens.Distinct().Count());
        var replay = await Import(body, key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(result.ImportId, (await replay.Content.ReadFromJsonAsync<PlanningImportResult>())!.ImportId);
        Assert.Equal(tokens, await db.Set<ReceptionInvitation>().AsNoTracking()
            .OrderBy(x => x.Id).Select(x => x.InvitationToken).ToArrayAsync());
        Assert.Equal(2, await db.Set<ReceptionInvitation>().CountAsync());
        Assert.Equal(2, await db.Set<Guest>().CountAsync());
        Assert.All(await db.Set<Guest>().ToListAsync(), person => Assert.Equal("PENDING", person.AttendanceStatus));
        // Outside a reception an import keeps the named people only.
        Assert.Equal(0, await db.Set<ReceptionInvitation>().CountAsync(x => x.AdditionalGuestLimitOverride != null));
        Assert.Equal(HttpStatusCode.Conflict, (await Import(new([good]), key)).StatusCode);
        var detail = await owner.GetFromJsonAsync<JsonElement>(path + "/guests/" + result.Items[0].GuestId);
        var places = detail.GetProperty("members").EnumerateArray().ToArray();
        Assert.Equal("0900123456", detail.GetProperty("phone").GetString());
        Assert.Equal("an@example.com", detail.GetProperty("email").GetString());
        Assert.False(detail.TryGetProperty("invitationToken", out _));
        Assert.Single(places);
        Assert.Equal("PENDING", places[0].GetProperty("person").GetProperty("attendanceStatus").GetString());
        var page = await owner.GetFromJsonAsync<PlanningGuestPage>(path + "/guests?search=Nguyễn&side=BRIDE");
        Assert.Equal(1, page!.TotalItems);
        Assert.Equal("an@example.com", page.Items[0].Email);
        var badGroup = await Import(new([good with { Group = (GuestGroupKind)99 }]), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badGroup.StatusCode);
        Assert.Equal(2, await db.Set<ReceptionInvitation>().CountAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path + "/guests/" + Guid.NewGuid())).StatusCode);
        var otherId = (await CoHostPermissionTests.CreateWedding(db, owner, "planning-other")).Id;
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/weddings/{otherId}/guest-planning/guests/{result.Items[0].GuestId}")).StatusCode);
    });
}

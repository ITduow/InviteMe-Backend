using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class Sprint4GuestManagementAndCoHostTests
{
    private static Task WithAPlusApi(Func<InviteMeDbContext, DatabaseApiFactory, Task> test) =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?>
                {
                    ["MultiReception:Enabled"] = "true"
                });
            await test(db, factory);
        });

    private static async Task<HttpResponseMessage> CreateGuestRawAsync(
        HttpClient client,
        Guid weddingId,
        Guid receptionId,
        CreatePlanningGuest input,
        Guid? idempotencyKey = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/receptions/{receptionId}/guest-planning/guests")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", (idempotencyKey ?? Guid.NewGuid()).ToString());
        return await client.SendAsync(req);
    }

    [PostgreSqlFact]
    public Task S4_1_IndependentReceptions_LocalDuplicateRules_ArchiveRestore_AndRsvpIsolation() =>
        WithAPlusApi(async (db, factory) =>
        {
            using var owner = await CoHostPermissionTests.SignIn(factory, "s4-1-owner");
            using var publicGuest = factory.CreateHttpsClient();
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s4-1-wedding");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);
            await PlanApiTests.SetReceptionLimit(db, Plan.Basic, 5);

            var recARes = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc ở quê", InvitationTitle: "Lễ Vu Quy", MaxCapacity: 100, DefaultPartySlots: 2));
            Assert.Equal(HttpStatusCode.Created, recARes.StatusCode);
            var recA = (await recARes.Content.ReadFromJsonAsync<ReceptionDto>())!;

            var recBRes = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc báo hỷ", InvitationTitle: "Tiệc Báo Hỷ", MaxCapacity: 100, DefaultPartySlots: 2));
            Assert.Equal(HttpStatusCode.Created, recBRes.StatusCode);
            var recB = (await recBRes.Content.ReadFromJsonAsync<ReceptionDto>())!;

            // 1. MA and MB with identical name, phone (different VN format), and email are created independently!
            var maRes = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("Nguyễn Văn Minh", Honorific: "Anh", ExpectedPeople: 2, Side: "BRIDE",
                    Group: GuestGroupKind.FRIENDS, Phone: "0901234567", Email: "minh@example.test"));
            Assert.Equal(HttpStatusCode.Created, maRes.StatusCode);
            var ma = (await maRes.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            Assert.False(ma.PossibleDuplicate);

            var mbRes = await CreateGuestRawAsync(owner, wedding.Id, recB.Id,
                new CreatePlanningGuest("Nguyễn Văn Minh", Honorific: "Anh", ExpectedPeople: 3, Side: "GROOM",
                    Group: GuestGroupKind.FRIENDS, Phone: "+84 901 234 567", Email: "MINH@example.test"));
            Assert.Equal(HttpStatusCode.Created, mbRes.StatusCode);
            var mb = (await mbRes.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            Assert.False(mb.PossibleDuplicate);
            Assert.NotEqual(ma.PartyId, mb.PartyId);
            Assert.NotEqual(ma.InvitationPath, mb.InvitationPath);

            // 2. Open RSVP on RecA -> MUST NOT lock editing, archiving, or restoring MB in RecB!
            var openARes = await owner.PutAsJsonAsync($"/api/weddings/{wedding.Id}/receptions/{recA.Id}/rsvp-window",
                new SetReceptionRsvp(recA.Version, DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddDays(10), false));
            Assert.Equal(HttpStatusCode.OK, openARes.StatusCode);

            var updateMbRes = await owner.PutAsJsonAsync(
                $"/api/weddings/{wedding.Id}/receptions/{recB.Id}/guest-planning/guests/{mb.Id}",
                new UpdatePlanningGuest(mb.Version, mb.RecipientName, mb.Honorific, mb.Side, mb.Group, "0909999888", "Đã đổi SĐT ở tiệc B", mb.Email));
            Assert.Equal(HttpStatusCode.OK, updateMbRes.StatusCode);
            mb = (await updateMbRes.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            Assert.Equal("0909999888", mb.Phone);

            var archiveMbRes = await owner.DeleteAsync(
                $"/api/weddings/{wedding.Id}/receptions/{recB.Id}/guest-planning/guests/{mb.Id}?expectedVersion={mb.Version}");
            Assert.Equal(HttpStatusCode.OK, archiveMbRes.StatusCode);
            var archivedMb = (await archiveMbRes.Content.ReadFromJsonAsync<ArchivePlanningGuestResult>())!;

            var restoreMbRes = await owner.PostAsync(
                $"/api/weddings/{wedding.Id}/receptions/{recB.Id}/guest-planning/guests/{mb.Id}/restore?expectedVersion={archivedMb.Version}",
                null);
            Assert.Equal(HttpStatusCode.OK, restoreMbRes.StatusCode);

            // Verify MA in RecA and its public RSVP hub are 100% untouched!
            var maDetail = await owner.GetFromJsonAsync<PlanningGuestDto>(
                $"/api/weddings/{wedding.Id}/receptions/{recA.Id}/guest-planning/guests/{ma.Id}");
            Assert.Equal("0901234567", maDetail!.Phone);
            Assert.Equal(1, maDetail.ExpectedPeople); // the second place has no name yet

            var tokenA = ma.InvitationPath!.Split('/').Last();
            var hubA = await publicGuest.GetFromJsonAsync<RsvpHubDto>($"/api/rsvp/{tokenA}/hub");
            Assert.Single(hubA!.Receptions);
            Assert.Equal(recA.Id, hubA.Receptions[0].ReceptionId);

            // 3. Local duplicate cases within RecA:
            // 3a. Different name + shared phone -> ALLOWED with soft hint (PossibleDuplicate = true)
            var sharedContactDiffNameRes = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("Trần Thị Hoa", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS, Phone: "+84 901 234 567"));
            Assert.Equal(HttpStatusCode.Created, sharedContactDiffNameRes.StatusCode);
            var sharedContactDiffName = (await sharedContactDiffNameRes.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            Assert.True(sharedContactDiffName.PossibleDuplicate);

            // 3b. Same name + different contact -> ALLOWED
            var sameNameDiffContactRes = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("Nguyễn Văn Minh", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS, Phone: "0911222333"));
            Assert.Equal(HttpStatusCode.Created, sameNameDiffContactRes.StatusCode);

            // 3c. Two guests with same name + missing contacts -> ALLOWED (two empties never match as strong duplicate!)
            var missing1 = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("Lê Không Liên Hệ", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS));
            Assert.Equal(HttpStatusCode.Created, missing1.StatusCode);
            var missing2 = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("Lê Không Liên Hệ", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS));
            Assert.Equal(HttpStatusCode.Created, missing2.StatusCode);

            // 3d. Same normalized name (extra spaces + case + Unicode) + matching VN phone (0 vs +84) + conflicting email -> 409 LOCAL_DUPLICATE_CONFIRMATION_REQUIRED
            var strongDupUnconfirmedRes = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("  nguyễn   văn  MINH  ", ExpectedPeople: 2, Group: GuestGroupKind.FRIENDS,
                    Phone: "+84 (901) 234-567", Email: "minh-other@example.test", ConfirmDuplicate: false));
            Assert.Equal(HttpStatusCode.Conflict, strongDupUnconfirmedRes.StatusCode);
            var conflictJson = await strongDupUnconfirmedRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("LOCAL_DUPLICATE_CONFIRMATION_REQUIRED", conflictJson.GetProperty("code").GetString());
            Assert.Equal("Tiệc ở quê", conflictJson.GetProperty("receptionName").GetString());
            var candidate = conflictJson.GetProperty("candidates")[0];
            Assert.Contains("email", candidate.GetProperty("conflictingFields").EnumerateArray().Select(x => x.GetString()));

            // 3e. ConfirmDuplicate = true ("Vẫn tạo riêng") -> ALLOWED as separate Party!
            var strongDupConfirmedRes = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("  nguyễn   văn  MINH  ", ExpectedPeople: 2, Group: GuestGroupKind.FRIENDS,
                    Phone: "+84 (901) 234-567", Email: "minh-other@example.test", ConfirmDuplicate: true));
            Assert.Equal(HttpStatusCode.Created, strongDupConfirmedRes.StatusCode);
            var maSeparate = (await strongDupConfirmedRes.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            Assert.NotEqual(ma.PartyId, maSeparate.PartyId);

            // 3f. Editing only Note on maSeparate does NOT re-trigger duplicate confirmation warning!
            var editNoteOnlyRes = await owner.PutAsJsonAsync(
                $"/api/weddings/{wedding.Id}/receptions/{recA.Id}/guest-planning/guests/{maSeparate.Id}",
                new UpdatePlanningGuest(maSeparate.Version, maSeparate.RecipientName, maSeparate.Honorific,
                    maSeparate.Side, maSeparate.Group, maSeparate.Phone, "Chỉ sửa ghi chú đơn thuần", maSeparate.Email, ConfirmDuplicate: false));
            Assert.Equal(HttpStatusCode.OK, editNoteOnlyRes.StatusCode);
        });

    [PostgreSqlFact]
    public Task S4_2_ThreeNamedPeopleQuota_VersionConflict_AndParallelLastSlotRace() =>
        WithAPlusApi(async (db, factory) =>
        {
            using var owner = await CoHostPermissionTests.SignIn(factory, "s4-2-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s4-2-wedding");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);

            var recARes = await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc Sảnh Chính", MaxCapacity: 4, DefaultPartySlots: 2));
            Assert.Equal(HttpStatusCode.Created, recARes.StatusCode);
            var recA = (await recARes.Content.ReadFromJsonAsync<ReceptionDto>())!;

            // 1. Three named people -> consumes ONLY 3 places!
            var create3Res = await CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest(
                    "Phạm Quốc Bảo",
                    Honorific: "Anh",
                    ExpectedPeople: 3,
                    Group: GuestGroupKind.FRIENDS,
                    Phone: "0905111222",
                    Companions: ["Nguyễn Thu Hà", "Phạm Gia Huy"]));
            Assert.Equal(HttpStatusCode.Created, create3Res.StatusCode);
            var created3 = (await create3Res.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            Assert.Equal(3, created3.ExpectedPeople);

            var capAfter3 = await owner.GetFromJsonAsync<PlanningCapacityDto>(
                $"/api/weddings/{wedding.Id}/receptions/{recA.Id}/guest-planning/capacity");
            Assert.Equal(3, capAfter3!.Allocated);
            Assert.Equal(1, capAfter3.Remaining);

            var partyRow = await owner.GetFromJsonAsync<WeddingGuestRowDto>(
                $"/api/weddings/{wedding.Id}/receptions/{recA.Id}/guest-planning/wedding-guests/{created3.PartyId}");
            Assert.Equal(3, partyRow!.Members.Count);
            Assert.Equal(3, partyRow.TotalSlots);
            Assert.Equal(0, partyRow.Receptions.Single(r => r.ReceptionId == recA.Id).UnnamedSlots);

            // 2. Concurrent edit of same version from two tabs -> second tab gets 409 GUEST_VERSION_CONFLICT
            var partyPath = $"/api/weddings/{wedding.Id}/receptions/{recA.Id}/guest-planning/wedding-guests/{created3.PartyId}";
            var edited = partyRow.Members.Single(m => m.FullName == "Nguyễn Thu Hà");
            var edit = new UpdateParty(partyRow.Version, edited.FullName, "Chị", "BRIDE", GuestGroupKind.COLLEAGUES, edited.Phone, edited.Email, "Tab 1 lưu trước", Guid.Parse(edited.Key));
            var tab1Res = await owner.PutAsJsonAsync(partyPath, edit);
            Assert.Equal(HttpStatusCode.OK, tab1Res.StatusCode);
            var saved = (await tab1Res.Content.ReadFromJsonAsync<WeddingGuestRowDto>())!;
            Assert.Equal("Tab 1 lưu trước", saved.Members.Single(m => m.Key == edited.Key).Note);
            Assert.All(saved.Members.Where(m => m.Key != edited.Key), m => Assert.Null(m.Note));
            Assert.All(saved.Members.Where(m => m.Key != edited.Key), m => Assert.Equal(GuestGroupKind.FRIENDS, m.Group));
            var tab2Res = await owner.PutAsJsonAsync(partyPath, edit with { Note = "Tab 2 lưu trễ" });
            Assert.Equal(HttpStatusCode.Conflict, tab2Res.StatusCode);
            Assert.Contains("GUEST_VERSION_CONFLICT", await tab2Res.Content.ReadAsStringAsync());

            // 3. Parallel race for the LAST 1 remaining slot in RecA (MaxCapacity = 4, Allocated = 3, Remaining = 1)
            using var owner2 = factory.CreateHttpsClient();
            owner2.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;

            var raceTask1 = CreateGuestRawAsync(owner, wedding.Id, recA.Id,
                new CreatePlanningGuest("Khách Đua Suất 1", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS));
            var raceTask2 = CreateGuestRawAsync(owner2, wedding.Id, recA.Id,
                new CreatePlanningGuest("Khách Đua Suất 2", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS));

            var outcomes = await Task.WhenAll(raceTask1, raceTask2);
            Assert.Equal(1, outcomes.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(1, outcomes.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));

            var finalCap = await owner.GetFromJsonAsync<PlanningCapacityDto>(
                $"/api/weddings/{wedding.Id}/receptions/{recA.Id}/guest-planning/capacity");
            Assert.Equal(4, finalCap!.Allocated);
            Assert.Equal(0, finalCap.Remaining);
        });

    [PostgreSqlFact]
    public Task S4_3_CoHostScopedByReceptionAndGroup_ZeroCrossGroupDuplicateLeak_ExportAndRevocation() =>
        WithAPlusApi(async (db, factory) =>
        {
            using var owner = await CoHostPermissionTests.SignIn(factory, "s4-3-owner");
            using var cohostA = await CoHostPermissionTests.SignIn(factory, "s4-3-cohost-a");
            using var ownerW2 = await CoHostPermissionTests.SignIn(factory, "s4-3-owner-w2");

            var w1 = await CoHostPermissionTests.CreateWedding(db, owner, "s4-3-w1");
            await PlanApiTests.UseBasicPlan(db, w1.Id);
            await PlanApiTests.SetReceptionLimit(db, Plan.Basic, 5);

            var w2 = await CoHostPermissionTests.CreateWedding(db, ownerW2, "s4-3-w2");
            var recW2 = await (await ownerW2.PostAsJsonAsync($"/api/weddings/{w2.Id}/receptions",
                new CreateReception("Tiệc W2", MaxCapacity: 50))).Content.ReadFromJsonAsync<ReceptionDto>();

            var recA = await (await owner.PostAsJsonAsync($"/api/weddings/{w1.Id}/receptions",
                new CreateReception("Tiệc A", MaxCapacity: 7, DefaultPartySlots: 1))).Content.ReadFromJsonAsync<ReceptionDto>();
            var recB = await (await owner.PostAsJsonAsync($"/api/weddings/{w1.Id}/receptions",
                new CreateReception("Tiệc B", MaxCapacity: 50, DefaultPartySlots: 1))).Content.ReadFromJsonAsync<ReceptionDto>();

            // Seed secret RELATIVES guest in RecA, FRIENDS guest in RecA, and FRIENDS guest in RecB
            var secretRelatives = await (await CreateGuestRawAsync(owner, w1.Id, recA!.Id,
                new CreatePlanningGuest("Bác Họ Bí Mật", ExpectedPeople: 2, Group: GuestGroupKind.RELATIVES,
                    Phone: "0912345678", Email: "secret@example.test").Named())).Content.ReadFromJsonAsync<PlanningGuestDto>();

            var allowedFriend = await (await CreateGuestRawAsync(owner, w1.Id, recA.Id,
                new CreatePlanningGuest("Bạn Thân Minh", ExpectedPeople: 2, Group: GuestGroupKind.FRIENDS,
                    Phone: "0987654321", Email: "friend@example.test").Named())).Content.ReadFromJsonAsync<PlanningGuestDto>();

            var recBFriend = await (await CreateGuestRawAsync(owner, w1.Id, recB!.Id,
                new CreatePlanningGuest("Bạn Tiệc B", ExpectedPeople: 2, Group: GuestGroupKind.FRIENDS,
                    Phone: "0987000111").Named())).Content.ReadFromJsonAsync<PlanningGuestDto>();

            // Invite CoHostA with ONLY RecA x FRIENDS (GUEST_VIEW + GUEST_EDIT, NO INVITATION_SEND)
            var cohostAccount = (await cohostA.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
            var inviteRes = await owner.PostAsJsonAsync($"/api/weddings/{w1.Id}/co-host-invitations",
                new CreateCoHostInvitationInput(cohostAccount.Email,
                [
                    new("GUEST_VIEW", [GuestGroupKind.FRIENDS], false, recA.Id),
                    new("GUEST_EDIT", [GuestGroupKind.FRIENDS], false, recA.Id)
                ]));
            Assert.Equal(HttpStatusCode.Accepted, inviteRes.StatusCode);
            var acceptToken = DatabaseApiFactory.GetInvitationToken(cohostAccount.Email);
            Assert.Equal(HttpStatusCode.NoContent,
                (await cohostA.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = acceptToken })).StatusCode);

            var recAPath = $"/api/weddings/{w1.Id}/receptions/{recA.Id}/guest-planning";

            // 1. CoHostA lists RecA -> sees ONLY FRIENDS guest, NO token/InvitationPath, zero RELATIVES or RecB rows!
            var listPage = await cohostA.GetFromJsonAsync<WeddingGuestListPage>($"{recAPath}/wedding-guests");
            var onlyRow = Assert.Single(listPage!.Items);
            Assert.Equal(allowedFriend!.PartyId, onlyRow.Id);
            Assert.Null(onlyRow.InvitationPath);
            Assert.All(onlyRow.Receptions, r => Assert.Null(r.InvitationPath));

            // 2. CoHostA can edit party, add companion, adjust slots, and export CSV within RecA x FRIENDS!
            var addMemberRes = await cohostA.PostAsJsonAsync(
                $"{recAPath}/wedding-guests/{allowedFriend.PartyId}/members",
                new CreatePartyMember(Guid.NewGuid(), "Người Đi Cùng Của Bạn"));
            Assert.Equal(HttpStatusCode.OK, addMemberRes.StatusCode);

            var refreshedParty = await cohostA.GetFromJsonAsync<WeddingGuestRowDto>(
                $"{recAPath}/wedding-guests/{allowedFriend.PartyId}");
            var updatePartyRes = await cohostA.PutAsJsonAsync(
                $"{recAPath}/wedding-guests/{allowedFriend.PartyId}",
                new UpdateParty(refreshedParty!.Version, refreshedParty.RecipientName, "Anh", refreshedParty.Side,
                    GuestGroupKind.FRIENDS, refreshedParty.Phone, refreshedParty.Email, "Co-host cập nhật", Guid.Parse(refreshedParty.Members.First().Key)));
            Assert.Equal(HttpStatusCode.OK, updatePartyRes.StatusCode);

            // Moving party to RELATIVES is blocked!
            var moveGroupParty = (await updatePartyRes.Content.ReadFromJsonAsync<WeddingGuestRowDto>())!;
            var forbiddenMoveRes = await cohostA.PutAsJsonAsync(
                $"{recAPath}/wedding-guests/{allowedFriend.PartyId}",
                new UpdateParty(moveGroupParty.Version, moveGroupParty.RecipientName, moveGroupParty.Honorific,
                    moveGroupParty.Side, GuestGroupKind.RELATIVES, moveGroupParty.Phone, moveGroupParty.Email, moveGroupParty.Note, Guid.Parse(moveGroupParty.Members.First().Key)));
            Assert.Equal(HttpStatusCode.NotFound, forbiddenMoveRes.StatusCode);

            // 3. Direct ID / search / export / cross-reception / cross-wedding isolation:
            Assert.Equal(HttpStatusCode.NotFound,
                (await cohostA.GetAsync($"{recAPath}/guests/{secretRelatives!.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await cohostA.GetAsync($"{recAPath}/wedding-guests/{secretRelatives.PartyId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await cohostA.GetAsync($"{recAPath}/wedding-guests/{recBFriend!.PartyId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await cohostA.GetAsync($"/api/weddings/{w1.Id}/receptions/{recB.Id}/guest-planning/guests")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,
                (await cohostA.GetAsync($"/api/weddings/{w2.Id}/receptions/{recW2!.Id}/guest-planning/guests")).StatusCode);

            var searchLeakPage = await cohostA.GetFromJsonAsync<WeddingGuestListPage>($"{recAPath}/wedding-guests?search=Bí%20Mật");
            Assert.Empty(searchLeakPage!.Items);

            var csvRes = await cohostA.GetAsync($"{recAPath}/guests/export");
            Assert.Equal(HttpStatusCode.OK, csvRes.StatusCode);
            var csvText = await csvRes.Content.ReadAsStringAsync();
            Assert.Contains("Bạn Thân Minh", csvText);
            Assert.DoesNotContain("Bác Họ Bí Mật", csvText);
            Assert.DoesNotContain("0912345678", csvText);
            Assert.DoesNotContain("Bạn Tiệc B", csvText);

            // 4. ZERO duplicate side-channel leak across groups:
            // CoHostA creating a FRIENDS guest with the exact same name & phone as secretRelatives MUST NOT trigger 409 or reveal secretRelatives!
            var zeroLeakCreateRes = await CreateGuestRawAsync(cohostA, w1.Id, recA.Id,
                new CreatePlanningGuest("Bác Họ Bí Mật", ExpectedPeople: 2, Group: GuestGroupKind.FRIENDS,
                    Phone: "0912345678", Email: "secret@example.test", ConfirmDuplicate: false).Named());
            Assert.Equal(HttpStatusCode.Created, zeroLeakCreateRes.StatusCode);
            var zeroLeakCreated = (await zeroLeakCreateRes.Content.ReadFromJsonAsync<PlanningGuestDto>())!;
            Assert.False(zeroLeakCreated.PossibleDuplicate);

            // 5. Archive + Restore when out of capacity -> 422 RECEPTION_CAPACITY_EXCEEDED, then restore succeeds after freeing capacity!
            // Currently RecA (MaxCapacity = 7) has: secretRelatives(2) + allowedFriend(3) + zeroLeakCreated(2) = 7!
            var archiveFriendRes = await cohostA.DeleteAsync($"{recAPath}/guests/{zeroLeakCreated.Id}?expectedVersion={zeroLeakCreated.Version}");
            Assert.Equal(HttpStatusCode.OK, archiveFriendRes.StatusCode);
            var archivedFriend = (await archiveFriendRes.Content.ReadFromJsonAsync<ArchivePlanningGuestResult>())!;

            // Owner fills the 2 freed slots so RecA is at 7/7 capacity
            var filler = await (await CreateGuestRawAsync(owner, w1.Id, recA.Id,
                new CreatePlanningGuest("Khách Lấp Đầy Chỗ", ExpectedPeople: 2, Group: GuestGroupKind.COLLEAGUES).Named())).Content.ReadFromJsonAsync<PlanningGuestDto>();

            var restoreFullRes = await cohostA.PostAsync(
                $"{recAPath}/guests/{zeroLeakCreated.Id}/restore?expectedVersion={archivedFriend.Version}", null);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, restoreFullRes.StatusCode);
            Assert.Contains("RECEPTION_CAPACITY_EXCEEDED", await restoreFullRes.Content.ReadAsStringAsync());

            // Owner archives filler -> CoHostA can now restore archivedFriend cleanly!
            Assert.Equal(HttpStatusCode.OK,
                (await owner.DeleteAsync($"{recAPath}/guests/{filler!.Id}?expectedVersion={filler.Version}")).StatusCode);
            var restoreOkRes = await cohostA.PostAsync(
                $"{recAPath}/guests/{zeroLeakCreated.Id}/restore?expectedVersion={archivedFriend.Version}", null);
            Assert.Equal(HttpStatusCode.OK, restoreOkRes.StatusCode);

            // A link grants access to the entire roster. A partially authorized co-host cannot open it.
            // A new named member needs a place, so make room for one more person.
            await db.Set<InviteMe.Domain.Weddings.WeddingReception>().IgnoreQueryFilters().Where(r => r.Id == recA.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.MaxCapacity, 8));
            var mixedPath = $"{recAPath}/wedding-guests/{allowedFriend.PartyId}";
            var createMixed = await owner.PostAsJsonAsync(mixedPath + "/members",
                new CreatePartyMember(Guid.NewGuid(), "Private relative", Group: GuestGroupKind.RELATIVES));
            Assert.Equal(HttpStatusCode.OK, createMixed.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await cohostA.GetAsync(mixedPath)).StatusCode);
            var scopedList = await cohostA.GetFromJsonAsync<WeddingGuestListPage>($"{recAPath}/wedding-guests");
            Assert.DoesNotContain(scopedList!.Items, item => item.Id == allowedFriend.PartyId);
            Assert.DoesNotContain("Private relative", await cohostA.GetStringAsync($"{recAPath}/guests/export"));
            Assert.Equal(HttpStatusCode.NotFound, (await cohostA.PostAsJsonAsync(mixedPath + "/members",
                new CreatePartyMember(Guid.NewGuid(), "No access", Group: GuestGroupKind.FRIENDS))).StatusCode);

            // 6. Owner revokes CoHostA's permissions -> replaying requests immediately fails!
            var revokeRes = await owner.PutAsJsonAsync(
                $"/api/weddings/{w1.Id}/co-hosts/{cohostAccount.Id}/scopes",
                new UpdateCoHostScopesInput([]));
            Assert.Equal(HttpStatusCode.OK, revokeRes.StatusCode);

            Assert.Equal(HttpStatusCode.NotFound, (await cohostA.GetAsync($"{recAPath}/wedding-guests")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await cohostA.GetAsync($"{recAPath}/guests/export")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await CreateGuestRawAsync(cohostA, w1.Id, recA.Id,
                    new CreatePlanningGuest("Sau Thu Hồi", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS))).StatusCode);
        });
}

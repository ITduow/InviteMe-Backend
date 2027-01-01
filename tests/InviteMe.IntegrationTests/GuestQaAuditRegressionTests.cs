using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class GuestQaAuditRegressionTests
{
    [PostgreSqlFact]
    public Task Validation_Search_ExportRoundTrip_Permissions_Summary_AndMemberOrder() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "qa-audit-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "qa-audit-wedding");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, PlanLimits.Unlimited.ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions", new CreateReception("Tiệc A", MaxCapacity: 50)));
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions", new CreateReception("Tiệc B", MaxCapacity: 50)));
            var pathA = $"{basePath}/receptions/{recA.Id}/guest-planning";
            var pathB = $"{basePath}/receptions/{recB.Id}/guest-planning";

            // 1. BUG-K06 & BUG-K15 & BUG-CRUD-12: invalid emails rejected on main & companion with Vietnamese detail
            using (var badMain = new HttpRequestMessage(HttpMethod.Post, $"{pathA}/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Mai Sai", ExpectedPeople: 1, Email: "mai sai@abc .com")) })
            {
                badMain.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var res = await owner.SendAsync(badMain);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                var body = await res.Content.ReadAsStringAsync();
                Assert.Contains("chưa hợp lệ", body);
            }
            using (var badComp = new HttpRequestMessage(HttpMethod.Post, $"{pathA}/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(
                    "Hoàng Hợp Lệ", ExpectedPeople: 2, Companions: ["Hoàng Hà K15"],
                    MemberDetails: [new GuestContactInput("Hoàng Hà K15", Email: "abc@abc")]))
            })
            {
                badComp.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var res = await owner.SendAsync(badComp);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }

            // 2. BUG-K16 & BUG-IMP-07: member phone error reports row 3 + field "phone" in Vietnamese
            var checkErr = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{pathA}/imports/check",
                new PlanningImport([new PlanningRow(2, "Hoàng Hợp Lệ", Phone: "0912000111", ExpectedPeople: 2,
                    Members: [new PlanningImportMember(3, "Giang Lỗi SĐT", Phone: "123")])])));
            var phoneIssue = Assert.Single(checkErr.Errors);
            Assert.Equal(3, phoneIssue.RowNumber);
            Assert.Equal("phone", phoneIssue.Field);
            Assert.Contains("7–15 chữ số", phoneIssue.Message);

            // 3. Create guests in RecA:
            //    - Solo guest Bùi Đức Mạnh (+84 912 345 678, DietaryNote="Ăn chay trường", +1 allowance)
            //    - Mixed-side group: Trần Văn Minh (GROOM) + Nguyễn Ngọc Lan (BRIDE), PartyName="Hội Đồng Hương"
            PlanningGuestDto manh;
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{pathA}/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(
                    "Bùi Đức Mạnh", "Anh", ExpectedPeople: 2, Side: "BRIDE", Group: GuestGroupKind.FRIENDS,
                    Phone: "+84 912 345 678", Email: "manh@example.test", Note: "Ghi chú Mạnh", DietaryNote: "Ăn chay trường"))
            })
            {
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                manh = await Read<PlanningGuestDto>(await owner.SendAsync(req));
            }

            PlanningGuestDto groupMinh;
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{pathA}/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(
                    "Trần Văn Minh", "Anh", ExpectedPeople: 2, Side: "GROOM", Group: GuestGroupKind.COLLEAGUES,
                    Phone: "0912000999", Companions: ["Nguyễn Ngọc Lan"],
                    MemberDetails: [new GuestContactInput("Nguyễn Ngọc Lan", "Chị", "0912000888", null, "BRIDE", GuestGroupKind.COLLEAGUES, "Ghi chú Lan", "Không ăn hải sản")]))
            })
            {
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                groupMinh = await Read<PlanningGuestDto>(await owner.SendAsync(req));
            }
            var renamed = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(
                $"{pathA}/wedding-guests/{groupMinh.Id}/name", new RenameParty(groupMinh.Version, "Hội Đồng Hương")));
            Assert.Equal("Hội Đồng Hương", renamed.PartyName);

            // 4. BUG-CRUD-08, BUG-NEW-07, BUG-K12: member order preserved (not alphabetical), totalGuests == filteredGuests, side=BRIDE counts only BRIDE members
            var allPage = await Read<WeddingGuestListPage>(await owner.GetAsync($"{pathA}/wedding-guests"));
            Assert.Equal(3, allPage.Summary.TotalGuests);
            Assert.Equal(3, allPage.Summary.FilteredGuests);
            var minhRow = allPage.Items.Single(x => x.Id == groupMinh.Id);
            Assert.Equal(["Trần Văn Minh", "Nguyễn Ngọc Lan"], minhRow.Members.Select(m => m.FullName).ToArray());

            var bridePage = await Read<WeddingGuestListPage>(await owner.GetAsync($"{pathA}/wedding-guests?side=BRIDE"));
            Assert.Equal(2, bridePage.Summary.TotalGuests);
            Assert.Equal(2, bridePage.Summary.FilteredGuests);

            // 5. BUG-K17: invalid side / status / delivery consistently return 400
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync($"{pathA}/wedding-guests?side=UNKNOWN")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync($"{pathA}/wedding-guests?status=UNKNOWN")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync($"{pathA}/wedding-guests?delivery=UNKNOWN")).StatusCode);

            // 6. BUG-CRUD-05, BUG-M04, BUG-M03, BUG-NEW-13: unaccented Vietnamese (Đ/D) + normalized phone + PartyName search across all 3 endpoints
            var unaccentedWg = await Read<WeddingGuestListPage>(await owner.GetAsync($"{pathA}/wedding-guests?search=Bui%20Duc%20Manh"));
            Assert.Single(unaccentedWg.Items);
            var phoneWg = await Read<WeddingGuestListPage>(await owner.GetAsync($"{pathA}/wedding-guests?search=84912345678"));
            Assert.Single(phoneWg.Items);
            var phoneGuests = await Read<PlanningGuestPage>(await owner.GetAsync($"{pathA}/guests?search=0912345678"));
            Assert.Single(phoneGuests.Items);

            // 7. BUG-K11 & BUG-M03 & Export round-trip: status/delivery/PartyName filters + PartyName & DietaryNote columns
            var csvAttending = await owner.GetStringAsync($"{pathA}/guests/export?status=ATTENDING");
            Assert.Single(csvAttending.Trim().Split('\n')); // header only
            var csvPartyName = await owner.GetStringAsync($"{pathA}/guests/export?search=Hoi%20Dong%20Huong");
            Assert.Contains("Trần Văn Minh", csvPartyName);
            Assert.Contains("Nguyễn Ngọc Lan", csvPartyName);
            Assert.Contains("Hội Đồng Hương", csvPartyName);
            Assert.Contains("Không ăn hải sản", csvPartyName);
            var csvFull = await owner.GetStringAsync($"{pathA}/guests/export");
            Assert.Contains("Ăn chay trường", csvFull);

            // 8. Round-trip import into RecB preserves PartyName & DietaryNote
            var rtRows = new PlanningRow[]
            {
                new(2, "Trần Văn Minh", "Anh", 2, "GROOM", GuestGroupKind.COLLEAGUES, "0912000999", null, null, null,
                    [new PlanningImportMember(3, "Nguyễn Ngọc Lan", "0912000888", null, "Chị", "BRIDE", GuestGroupKind.COLLEAGUES, "Ghi chú Lan", "Không ăn hải sản")],
                    PartyName: "Hội Đồng Hương", DietaryNote: null),
                new(4, "Bùi Đức Mạnh", "Anh", 1, "BRIDE", GuestGroupKind.FRIENDS, "+84 912 345 678", "Ghi chú Mạnh", "manh@example.test", null, null,
                    PartyName: null, DietaryNote: "Ăn chay trường")
            };
            var rtPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{pathB}/imports/check", new PlanningImport(rtRows)));
            Assert.Empty(rtPreview.Errors);
            using (var importReq = new HttpRequestMessage(HttpMethod.Post, $"{pathB}/imports")
            {
                Content = JsonContent.Create(new PlanningImport(
                    rtRows, rtPreview.PreviewToken,
                    [new(2, "CREATE_SEPARATE"), new(4, "CREATE_SEPARATE")]))
            })
            {
                importReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var imported = await Read<PlanningImportResult>(await owner.SendAsync(importReq));
                Assert.Equal(2, imported.CreatedGroupCount);
            }
            var recBPage = await Read<WeddingGuestListPage>(await owner.GetAsync($"{pathB}/wedding-guests"));
            var rtGroup = recBPage.Items.Single(x => x.PartyName == "Hội Đồng Hương");
            Assert.Equal("Không ăn hải sản", rtGroup.Members.Single(m => m.FullName == "Nguyễn Ngọc Lan").DietaryNote);
            var rtManh = recBPage.Items.Single(x => x.RecipientName == "Bùi Đức Mạnh");
            Assert.Equal("Ăn chay trường", rtManh.Members.Single().DietaryNote);

            // 9. BUG-IMP-05: SHARED_PHONE warning returns matching guest name while staying WARNING
            var sharedPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{pathA}/imports/check",
                new PlanningImport([new PlanningRow(2, "Trần Dũng", Phone: "0912345678", ExpectedPeople: 1)])));
            var sharedRow = Assert.Single(sharedPreview.Rows);
            Assert.Equal("WARNING", sharedRow.Status);
            Assert.Contains("SHARED_PHONE", sharedRow.Reasons);
            Assert.Contains(sharedRow.Matches, m => m.RecipientName == "Bùi Đức Mạnh");

            // 10. BUG-NEW-10 & BUG-K02: GUEST_VIEW-only co-host can call GET /groups and GET /capacity
            using var viewer = await CoHostPermissionTests.SignIn(factory, "qa-audit-viewer");
            var viewerEmail = (await viewer.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("email").GetString()!;
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(
                $"{basePath}/co-host-invitations",
                new CreateCoHostInvitationInput(
                    viewerEmail,
                    [new("GUEST_VIEW", [GuestGroupKind.FRIENDS], false, recA.Id)]))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await viewer.PostAsJsonAsync(
                "/api/co-host-invitations/accept",
                new { token = DatabaseApiFactory.GetInvitationToken(viewerEmail) })).StatusCode);
            var viewerGroups = await Read<PlanningGroupList>(await viewer.GetAsync($"{pathA}/groups"));
            Assert.Equal([GuestGroupKind.FRIENDS], viewerGroups.Items);
            var viewerCap = await Read<PlanningCapacityDto>(await viewer.GetAsync($"{pathA}/capacity"));
            Assert.Equal(3, viewerCap.Allocated);
            Assert.Equal(50, viewerCap.Limit);

            // 11. BUG-CRUD-12: 409 GUEST_VERSION_CONFLICT returns Vietnamese detail
            var staleUpdate = await owner.PutAsJsonAsync(
                $"{pathA}/guests/{manh.Id}",
                new UpdatePlanningGuest(999, "Bùi Đức Mạnh", "Anh", "BRIDE", GuestGroupKind.FRIENDS, "+84 912 345 678", null, null));
            Assert.Equal(HttpStatusCode.Conflict, staleUpdate.StatusCode);
            Assert.Contains("tải lại", await staleUpdate.Content.ReadAsStringAsync());

            // 12. Copy endpoint removed cleanly -> 404
            Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync($"{pathA}/copy/preview", new { sourceReceptionId = recB.Id })).StatusCode);

            // 13. Legacy D4 & Part 3: Updating allowance directly via AdditionalGuestAllowance increments Version by exactly +1 (not +2)
            var manhBefore = await Read<WeddingGuestRowDto>(await owner.GetAsync($"{pathA}/wedding-guests/{manh.Id}"));
            var manhAfter = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(
                $"{pathA}/wedding-guests/{manh.Id}/additional-guest-allowance",
                new SetAdditionalGuestAllowance(ExpectedVersion: manhBefore.Version, AdditionalGuestAllowance: 2)));
            Assert.Equal(manhBefore.Version + 1, manhAfter.Version);
            Assert.Equal(2, manhAfter.Receptions.Single(r => r.ReceptionId == recA.Id).AdditionalGuestAllowance);

            // 14. Legacy D5: PostReceptionSummary counts per-Guest AttendanceStatus so PENDING in partial response is NOT miscounted as DECLINED
            var recBParty = recBPage.Items.Single(x => x.PartyName == "Hội Đồng Hương");
            var firstMemberId = Guid.Parse(recBParty.Members[0].Key);
            await db.Set<Guest>().Where(g => g.Id == firstMemberId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AttendanceStatus, "ATTENDING"));
            var partialRsvp = InviteMe.Domain.Rsvps.RsvpResponse.Create(wedding.Id, recBParty.Id, DateTimeOffset.UtcNow);
            partialRsvp.Submit("ATTENDING", 1, 0, DateTimeOffset.UtcNow);
            db.Add(partialRsvp);
            await db.SaveChangesAsync();
            var summaryB = await Read<PostReceptionSummaryDto>(await owner.GetAsync($"{basePath}/receptions/{recB.Id}/summary"));
            Assert.Equal(1, summaryB.RsvpAnalysis.AttendingPlaces);
            Assert.Equal(0, summaryB.RsvpAnalysis.DeclinedPlaces);
            Assert.Equal(2, summaryB.RsvpAnalysis.NotRespondedPlaces);
        });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

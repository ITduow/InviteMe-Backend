using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class Sprint5ImportAndCopyTests
{
    private static readonly string FixtureDir =
        Path.Combine(Path.GetTempPath(), "InviteMe-Sprint5-Fixtures", Guid.NewGuid().ToString("N"));

    [PostgreSqlFact]
    public Task S5_1_ReceptionScopedImport_Fixtures_IntraFileAndLocalDuplicates_SharedContacts_AndSlots() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            Directory.CreateDirectory(FixtureDir);
            await File.WriteAllTextAsync(
                Path.Combine(FixtureDir, "s5-clean.csv"),
                "Họ và tên,Danh xưng,Số suất mời,Phía khách mời,Nhóm khách,SĐT,Email,Ghi chú,Mã nhóm,Người đại diện\r\n" +
                "Nguyễn Văn Minh,Anh,,Nhà trai,Bạn bè,0901234567,minh@example.test,Khách sảnh chính,,\r\n" +
                "Trần Thị Hoa,Chị,,Nhà gái,Gia đình,0902345678,hoa@example.test,Gia đình 3 người,1,Có\r\n" +
                "Lê Văn Hùng,,,, ,0902345679,,,1,\r\n" +
                "Bé An,,,,,,,,1,\r\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            await File.WriteAllTextAsync(
                Path.Combine(FixtureDir, "s5-intra-file-duplicate.csv"),
                "Họ và tên,Danh xưng,Số suất mời,Phía khách mời,Nhóm khách,SĐT,Email,Ghi chú,Mã nhóm,Người đại diện\r\n" +
                "Đặng Quốc Bảo,Anh,2,Nhà trai,Đồng nghiệp,0908889999,bao@example.test,,,\r\n" +
                "Đặng Quốc Bảo,Anh,2,Nhà trai,Đồng nghiệp,0908889999,bao@example.test,,,\r\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "s5-1-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s5-1-wedding");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, PlanLimits.Unlimited.ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Lễ Vu Quy", MaxCapacity: 60, DefaultPartySlots: 2)));
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc Tân Hôn", MaxCapacity: 60, DefaultPartySlots: 1)));

            var importPathA = $"{basePath}/receptions/{recA.Id}/guest-planning/imports";
            var importPathB = $"{basePath}/receptions/{recB.Id}/guest-planning/imports";

            // 1. Explicit ExpectedPeople lower than named members (1 < 3) returns row validation error
            var invalidSlotsPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{importPathA}/check",
                new PlanningImport(
                [
                    new PlanningRow(
                        2,
                        "Trần Thị Hoa",
                        ExpectedPeople: 1,
                        Group: GuestGroupKind.FAMILY,
                        Phone: "0902345678",
                        Members:
                        [
                            new PlanningImportMember(3, "Lê Văn Hùng"),
                            new PlanningImportMember(4, "Bé An")
                        ])
                ])));
            Assert.Null(invalidSlotsPreview.PreviewToken);
            Assert.Contains(invalidSlotsPreview.Errors, e => e.RowNumber == 2 && e.Code == "EXPECTED_PEOPLE_BELOW_MEMBERS");

            // 2. Clean import into RecA: empty ExpectedPeople defaults to Max(DefaultPartySlots=2, 1+companions) -> 1 + 3 = 4 named places
            var cleanRows = new[]
            {
                new PlanningRow(2, "Nguyễn Văn Minh", "Anh", null, "GROOM", GuestGroupKind.FRIENDS, "0901234567", "Khách sảnh chính", "minh@example.test"),
                new PlanningRow(
                    3,
                    "Trần Thị Hoa",
                    "Chị",
                    null,
                    "BRIDE",
                    GuestGroupKind.FAMILY,
                    "0902345678",
                    "Gia đình 3 người",
                    "hoa@example.test",
                    Members:
                    [
                        new PlanningImportMember(4, "Lê Văn Hùng", "0902345679"),
                        new PlanningImportMember(5, "Bé An")
                    ])
            };
            var cleanPreviewA = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{importPathA}/check",
                new PlanningImport(cleanRows)));
            Assert.NotNull(cleanPreviewA.PreviewToken);
            Assert.Empty(cleanPreviewA.Errors);
            Assert.Equal(4, cleanPreviewA.ProposedPlaces);
            Assert.All(cleanPreviewA.Rows, r => Assert.NotEqual("NEED_DECISION", r.Status));

            var cleanResultA = await CommitImport(
                owner,
                importPathA,
                new PlanningImport(
                    cleanRows,
                    cleanPreviewA.PreviewToken,
                    [new(2, "CREATE_SEPARATE"), new(3, "CREATE_SEPARATE")]));
            Assert.Equal((2, 4, 0, 0), (cleanResultA.CreatedGuestCount, cleanResultA.CreatedPlaceCount, cleanResultA.UpdatedGuestCount, cleanResultA.SkippedCount));

            // 3. Re-importing same file into RecA flags NEED_DECISION, never updates, and blocks legacy UPDATE/ALLOCATE_EXISTING payloads
            var recheckA = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{importPathA}/check",
                new PlanningImport(cleanRows)));
            Assert.All(recheckA.Rows, r => Assert.Equal("NEED_DECISION", r.Status));

            var legacyBypassCheck = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{importPathA}/check",
                new PlanningImport(cleanRows, Decisions: [new(2, "UPDATE", cleanResultA.Items[0].GuestId), new(3, "SKIP")])));
            Assert.Contains(legacyBypassCheck.Errors, e => e.Code == "IMPORT_ACTION_NOT_SUPPORTED");

            var skipReimportResult = await CommitImport(
                owner,
                importPathA,
                new PlanningImport(
                    cleanRows,
                    recheckA.PreviewToken,
                    [new(2, "SKIP"), new(3, "SKIP")]));
            Assert.Equal((0, 0, 2), (skipReimportResult.CreatedGuestCount, skipReimportResult.CreatedPlaceCount, skipReimportResult.SkippedCount));

            // 4. Importing the EXACT SAME file into RecB has ZERO cross-reception duplicate matches and creates separate Party records!
            var cleanPreviewB = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{importPathB}/check",
                new PlanningImport(cleanRows)));
            Assert.Empty(cleanPreviewB.Errors);
            Assert.All(cleanPreviewB.Rows, r =>
            {
                Assert.NotEqual("NEED_DECISION", r.Status);
                Assert.Empty(r.Matches);
            });
            // RecB has DefaultPartySlots = 1, so row 2 -> 1 place, row 3 (3 named members) -> 3 places = 4 places
            Assert.Equal(4, cleanPreviewB.ProposedPlaces);

            var cleanResultB = await CommitImport(
                owner,
                importPathB,
                new PlanningImport(
                    cleanRows,
                    cleanPreviewB.PreviewToken,
                    [new(2, "CREATE_SEPARATE"), new(3, "CREATE_SEPARATE")]));
            Assert.Equal((2, 4), (cleanResultB.CreatedGuestCount, cleanResultB.CreatedPlaceCount));

            var partiesA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(p => p.WeddingId == wedding.Id && EF.Property<Guid?>(p, "ReceptionId") == recA.Id).Select(p => p.Id).ToListAsync();
            var partiesB = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(p => p.WeddingId == wedding.Id && EF.Property<Guid?>(p, "ReceptionId") == recB.Id).Select(p => p.Id).ToListAsync();
            Assert.Equal(2, partiesA.Count);
            Assert.Equal(2, partiesB.Count);
            Assert.Empty(partiesA.Intersect(partiesB));

            // 5. Intra-file duplicate rows: Row 10 is candidate, Row 11 is NEED_DECISION (EXACT_DUPLICATE_IN_FILE), AND confirming CREATE_SEPARATE on both creates both!
            var dupInFileRows = new[]
            {
                new PlanningRow(10, "Đặng Quốc Bảo", "Anh", 2, "GROOM", GuestGroupKind.COLLEAGUES, "0908889999", null, "bao@example.test").Named(),
                new PlanningRow(11, "Đặng Quốc Bảo", "Anh", 2, "GROOM", GuestGroupKind.COLLEAGUES, "+84 908 889 999", null, "BAO@EXAMPLE.TEST").Named()
            };
            var dupFilePreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{importPathA}/check",
                new PlanningImport(dupInFileRows)));
            Assert.Equal("NEW", dupFilePreview.Rows[0].Status);
            Assert.Equal("NEED_DECISION", dupFilePreview.Rows[1].Status);
            Assert.Contains("EXACT_DUPLICATE_IN_FILE", dupFilePreview.Rows[1].Reasons);

            var createBothResult = await CommitImport(
                owner,
                importPathA,
                new PlanningImport(
                    dupInFileRows,
                    dupFilePreview.PreviewToken,
                    [new(10, "CREATE_SEPARATE"), new(11, "CREATE_SEPARATE")]));
            Assert.Equal((2, 4), (createBothResult.CreatedGuestCount, createBothResult.CreatedPlaceCount));

            // 6. One incoming row matching TWO profiles in RecA + another row sharing phone with different name (WARNING, non-blocking)
            var mixedRows = new[]
            {
                new PlanningRow(20, "Đặng Quốc Bảo", "Anh", 1, "GROOM", GuestGroupKind.COLLEAGUES, "0908889999", null, "bao@example.test"),
                new PlanningRow(21, "Đặng Thị Vợ Bảo", "Chị", 1, "GROOM", GuestGroupKind.COLLEAGUES, "0908889999", null, null)
            };
            var mixedPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{importPathA}/check",
                new PlanningImport(mixedRows)));
            Assert.Equal("NEED_DECISION", mixedPreview.Rows[0].Status);
            Assert.Equal(2, mixedPreview.Rows[0].MatchCount);
            Assert.Equal("WARNING", mixedPreview.Rows[1].Status);
            Assert.Contains("SHARED_PHONE", mixedPreview.Rows[1].Reasons);

            var mixedCommit = await CommitImport(
                owner,
                importPathA,
                new PlanningImport(
                    mixedRows,
                    mixedPreview.PreviewToken,
                    [new(20, "SKIP"), new(21, "CREATE_SEPARATE")]));
            Assert.Equal((1, 1, 1), (mixedCommit.CreatedGuestCount, mixedCommit.CreatedPlaceCount, mixedCommit.SkippedCount));
        });

    [PostgreSqlFact]
    public Task S5_2_ValidationLimits_QuotaAndCapacityRace_CoHostGroupScope_IdempotencyAndRevokedPermission() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "s5-2-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s5-2-wedding");
            var basePath = $"/api/weddings/{wedding.Id}";

            // Plan quota = 6 guest places
            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, (PlanLimits.Unlimited with { GuestPlaces = 6 }).ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc A", MaxCapacity: 5, DefaultPartySlots: 1)));
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc B", MaxCapacity: 6, DefaultPartySlots: 1)));

            // 1. Unscoped import endpoint requires reception scope (422 RECEPTION_SCOPE_REQUIRED)
            var unscopedRes = await owner.PostAsJsonAsync(
                $"{basePath}/guest-planning/imports/check",
                new PlanningImport([new PlanningRow(2, "Khách Lẻ", ExpectedPeople: 1)]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unscopedRes.StatusCode);
            Assert.Contains("RECEPTION_SCOPE_REQUIRED", await unscopedRes.Content.ReadAsStringAsync());

            // 2. Boundary validations: > 500 rows, > 12 places, invalid email/phone
            var rows501 = Enumerable.Range(2, 501).Select(i => new PlanningRow(i, $"Khách {i}", ExpectedPeople: 1)).ToArray();
            var over500Preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/imports/check",
                new PlanningImport(rows501)));
            Assert.Null(over500Preview.PreviewToken);
            Assert.Contains(over500Preview.Errors, e => e.Code == "INVALID_ROWS");

            var badFieldsPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/imports/check",
                new PlanningImport(
                [
                    new PlanningRow(2, "Sai SĐT", ExpectedPeople: 1, Phone: "123abc"),
                    new PlanningRow(3, "Sai Email", ExpectedPeople: 1, Email: "bad@@mail"),
                    new PlanningRow(4, "Quá Suất", ExpectedPeople: 13)
                ])));
            Assert.Null(badFieldsPreview.PreviewToken);
            Assert.Contains(badFieldsPreview.Errors, e => e.RowNumber == 2 && e.Code == "INVALID_PHONE");
            Assert.Contains(badFieldsPreview.Errors, e => e.RowNumber == 3 && e.Code == "INVALID_EMAIL");
            Assert.Contains(badFieldsPreview.Errors, e => e.RowNumber == 4 && e.Code == "INVALID_EXPECTED_PEOPLE");

            // 3. Co-host restricted to RecA x FRIENDS
            // Seed a VIP guest in RecA to verify zero cross-group duplicate leak
            using (var vipReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest("Khách Bí Mật VIP", ExpectedPeople: 1, Group: GuestGroupKind.VIP, Phone: "0999888777"))
            })
            {
                vipReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(vipReq)).StatusCode);
            }

            using var cohost = await CoHostPermissionTests.SignIn(factory, "s5-2-cohost");
            var cohostMe = await cohost.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var cohostUserId = cohostMe.GetProperty("id").GetGuid();
            var cohostEmail = cohostMe.GetProperty("email").GetString()!;
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(
                $"{basePath}/co-host-invitations",
                new CreateCoHostInvitationInput(
                    cohostEmail,
                    [
                        new("GUEST_VIEW", [GuestGroupKind.FRIENDS], false, recA.Id),
                        new("GUEST_EDIT", [GuestGroupKind.FRIENDS], false, recA.Id)
                    ]))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await cohost.PostAsJsonAsync(
                "/api/co-host-invitations/accept",
                new { token = DatabaseApiFactory.GetInvitationToken(cohostEmail) })).StatusCode);

            // Co-host blocked on RecB (404)
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await cohost.PostAsJsonAsync(
                    $"{basePath}/receptions/{recB.Id}/guest-planning/imports/check",
                    new PlanningImport([new PlanningRow(2, "Bạn B", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS)]))).StatusCode);

            // Co-host importing out-of-scope group (RELATIVES) gets GROUP_OUT_OF_SCOPE; VIP duplicate is NOT leaked!
            var cohostMixed = new[]
            {
                new PlanningRow(2, "Khách Bí Mật VIP", ExpectedPeople: 2, Group: GuestGroupKind.FRIENDS, Phone: "0999888777").Named(),
                new PlanningRow(3, "Họ Hàng Ngoài Quyền", ExpectedPeople: 1, Group: GuestGroupKind.RELATIVES)
            };
            var cohostPreview = await Read<PlanningImportPreview>(await cohost.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/imports/check",
                new PlanningImport(cohostMixed)));
            Assert.Empty(cohostPreview.Rows[0].Matches);
            Assert.NotEqual("NEED_DECISION", cohostPreview.Rows[0].Status);
            Assert.Contains(cohostPreview.Errors, e => e.RowNumber == 3 && e.Code == "GROUP_OUT_OF_SCOPE");

            // Skipping row 3 clears GROUP_OUT_OF_SCOPE and allows commit; double-click with same Idempotency-Key replays 200 OK
            var cohostValidDecisions = new PlanningImportDecision[] { new(2, "CREATE_SEPARATE"), new(3, "SKIP") };
            var cohostCleanPreview = await Read<PlanningImportPreview>(await cohost.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/imports/check",
                new PlanningImport(cohostMixed, Decisions: cohostValidDecisions)));
            Assert.Empty(cohostCleanPreview.Errors);

            var idemKey = Guid.NewGuid().ToString();
            var commitPayload = new PlanningImport(cohostMixed, cohostCleanPreview.PreviewToken, cohostValidDecisions);
            using var req1 = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/imports")
            { Content = JsonContent.Create(commitPayload) };
            req1.Headers.Add("Idempotency-Key", idemKey);
            var res1 = await cohost.SendAsync(req1);
            Assert.Equal(HttpStatusCode.Created, res1.StatusCode);

            using var req2 = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/imports")
            { Content = JsonContent.Create(commitPayload) };
            req2.Headers.Add("Idempotency-Key", idemKey);
            var res2 = await cohost.SendAsync(req2);
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);

            // Reusing same Idempotency-Key on RecB by owner conflicts (409 IDEMPOTENCY_KEY_REUSED)
            using var crossKeyReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recB.Id}/guest-planning/imports")
            { Content = JsonContent.Create(commitPayload) };
            crossKeyReq.Headers.Add("Idempotency-Key", idemKey);
            Assert.Equal(HttpStatusCode.Conflict, (await owner.SendAsync(crossKeyReq)).StatusCode);

            // 4. Capacity race after preview -> PREVIEW_STALE (0 partial writes), and quota exact vs exceed
            // Currently RecA has 1 (VIP) + 2 (co-host) = 3 places used out of 5 capacity, wedding total = 3 out of 6 quota.
            var raceRows = new[] { new PlanningRow(2, "Tranh Chỗ", ExpectedPeople: 2, Group: GuestGroupKind.FRIENDS).Named() };
            var stalePreview = await Read<PlanningImportPreview>(await cohost.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/imports/check",
                new PlanningImport(raceRows)));

            // Owner takes 1 place in RecA (capacity remaining drops from 2 to 1)
            using (var takeReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Người Đến Trước", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS)) })
            {
                takeReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(takeReq)).StatusCode);
            }

            using (var staleCommitReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/imports")
            { Content = JsonContent.Create(new PlanningImport(raceRows, stalePreview.PreviewToken, [new(2, "CREATE_SEPARATE")])) })
            {
                staleCommitReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var staleRes = await cohost.SendAsync(staleCommitReq);
                Assert.Equal(HttpStatusCode.Conflict, staleRes.StatusCode);
                Assert.Contains("PREVIEW_STALE", await staleRes.Content.ReadAsStringAsync());
            }

            // 5. Revoke co-host GUEST_EDIT permission after preview -> commit rejected with 403
            var beforeRevokeRows = new[] { new PlanningRow(2, "Sau Thu Hồi", ExpectedPeople: 1, Group: GuestGroupKind.FRIENDS) };
            var beforeRevokePreview = await Read<PlanningImportPreview>(await cohost.PostAsJsonAsync(
                $"{basePath}/receptions/{recA.Id}/guest-planning/imports/check",
                new PlanningImport(beforeRevokeRows)));

            Assert.True((await owner.PutAsJsonAsync(
                $"{basePath}/co-hosts/{cohostUserId}/scopes",
                new { grants = new[] { new { permission = "GUEST_VIEW", groupIds = new[] { "FRIENDS" }, weddingWide = false, receptionId = recA.Id } } })).IsSuccessStatusCode);

            using (var revokedCommit = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/imports")
            { Content = JsonContent.Create(new PlanningImport(beforeRevokeRows, beforeRevokePreview.PreviewToken, [new(2, "CREATE_SEPARATE")])) })
            {
                revokedCommit.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                Assert.Equal(HttpStatusCode.Forbidden, (await cohost.SendAsync(revokedCommit)).StatusCode);
            }

            // 6. Quota exact fit (currently 4/6 used -> import 2 places in RecB succeeds = 6/6; next 1 place fails with PLAN_LIMIT_REACHED)
            var exactQuotaRows = new[] { new PlanningRow(2, "Vừa Đủ Quota", ExpectedPeople: 2).Named() };
            var exactQuotaPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recB.Id}/guest-planning/imports/check",
                new PlanningImport(exactQuotaRows)));
            var exactCommit = await CommitImport(
                owner,
                $"{basePath}/receptions/{recB.Id}/guest-planning/imports",
                new PlanningImport(exactQuotaRows, exactQuotaPreview.PreviewToken, [new(2, "CREATE_SEPARATE")]));
            Assert.Equal(2, exactCommit.CreatedPlaceCount);

            var overQuotaRows = new[] { new PlanningRow(2, "Vượt Quota 1 Suất", ExpectedPeople: 1) };
            var overQuotaPreview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions/{recB.Id}/guest-planning/imports/check",
                new PlanningImport(overQuotaRows)));
            using var overQuotaReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recB.Id}/guest-planning/imports")
            { Content = JsonContent.Create(new PlanningImport(overQuotaRows, overQuotaPreview.PreviewToken, [new(2, "CREATE_SEPARATE")])) };
            overQuotaReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            var overQuotaRes = await owner.SendAsync(overQuotaReq);
            Assert.Equal(HttpStatusCode.Forbidden, overQuotaRes.StatusCode);
            Assert.Contains(PlanRules.LimitReached, await overQuotaRes.Content.ReadAsStringAsync());
        });

    [PostgreSqlFact]
    public Task S5_3_CopyGuestsAcrossReceptions_Duplicates_IndependentState_AndSecurityGuards() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "s5-3-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s5-3-wedding");
            var otherWedding = await CoHostPermissionTests.CreateWedding(db, owner, "s5-3-other");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, PlanLimits.Unlimited.ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Lễ Vu Quy", MaxCapacity: 50, DefaultPartySlots: 4)));
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc Tân Hôn", MaxCapacity: 50, DefaultPartySlots: 2)));
            var recEnded = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions",
                new CreateReception("Tiệc Đã Xong", MaxCapacity: 20, DefaultPartySlots: 1)));
            var recOtherWedding = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"/api/weddings/{otherWedding.Id}/receptions",
                new CreateReception("Tiệc Đám Khác", MaxCapacity: 20, DefaultPartySlots: 1)));

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE inviteme.wedding_receptions SET \"Status\" = 'FINALIZED' WHERE \"Id\" = {recEnded.Id}");

            // Create MA in RecA (4 slots, 2 companions, seated + RSVP responded + gift recorded) and clean guest CA in RecA
            PlanningGuestDto ma;
            using (var maReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(
                    "Nguyễn Văn Minh",
                    "Anh",
                    ExpectedPeople: 4,
                    Side: "BRIDE",
                    Group: GuestGroupKind.FRIENDS,
                    Phone: "0901234567",
                    Email: "minh@example.test",
                    Companions: ["Chị Lan", "Bé An"]))
            })
            {
                maReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                ma = await Read<PlanningGuestDto>(await owner.SendAsync(maReq));
            }

            PlanningGuestDto ca;
            using (var caReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(
                    "Hoàng Thu Trang",
                    "Chị",
                    ExpectedPeople: 3,
                    Side: "BRIDE",
                    Group: GuestGroupKind.RELATIVES,
                    Phone: "0905556666").Named())
            })
            {
                caReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                ca = await Read<PlanningGuestDto>(await owner.SendAsync(caReq));
            }

            // Attach operational history to MA in RecA (seat + gift + RSVP) to prove NONE of it leaks to copy
            var maSlot = await db.Set<Guest>().IgnoreQueryFilters().AsNoTracking()
                .OrderBy(s => s.InvitationOrder).FirstAsync(s => s.ReceptionInvitationId == ma.Id);
            var tableA = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Bàn A1", Capacity = 10 };
            db.Add(tableA);
            db.Entry(tableA).Property("ReceptionId").CurrentValue = recA.Id;
            db.Add(new SeatAssignment { TableId = tableA.Id, PlaceId = maSlot.Id, PersonGuestId = maSlot.Id, SeatNumber = 1 });
            await db.SaveChangesAsync();

            using (var giftReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/gifts")
            { Content = JsonContent.Create(new InviteMe.Application.Features.Gifts.RecordGift("CASH", 1_000_000L, GuestId: ma.Id)) })
            {
                giftReq.Headers.Add("Idempotency-Key", "s5-3-gift-ma");
                Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(giftReq)).StatusCode);
            }

            // Seed MB in RecB with same name + phone as MA
            PlanningGuestDto mb;
            using (var mbReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recB.Id}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(
                    "Nguyễn Văn Minh",
                    "Anh",
                    ExpectedPeople: 1,
                    Side: "GROOM",
                    Group: GuestGroupKind.FRIENDS,
                    Phone: "+84 901 234 567"))
            })
            {
                mbReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                mb = await Read<PlanningGuestDto>(await owner.SendAsync(mbReq));
            }

            var copyPathB = $"{basePath}/receptions/{recB.Id}/guest-planning/copy";

            // 1. Preview copying MA + CA into RecB:
            // A party of several people cannot be copied without its members.
            var withoutMembers = await owner.PostAsJsonAsync(
                $"{copyPathB}/preview",
                new CopyGuestsRequest(recA.Id, [ma.PartyId!.Value, ca.PartyId!.Value]));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, withoutMembers.StatusCode);
            Assert.Contains("COPY_MEMBERS_REQUIRED", await withoutMembers.Content.ReadAsStringAsync());

            // With CopyMembers=true -> MA has 3 named people (leader + 2 companions), so TargetExpectedPeople auto-raises from 2 to 3!
            var membersPreview = await Read<CopyGuestsPreviewDto>(await owner.PostAsJsonAsync(
                $"{copyPathB}/preview",
                new CopyGuestsRequest(recA.Id, [ma.PartyId!.Value, ca.PartyId!.Value], CopyContacts: true, CopyMembers: true, KeepExpectedPeople: false)));
            var maPreviewMembers = membersPreview.Rows.Single(r => r.SourcePartyId == ma.PartyId);
            Assert.Equal("WARNING", maPreviewMembers.Status); // same phone as MB; the group is named after all its members
            Assert.Equal(3, maPreviewMembers.TargetExpectedPeople);
            Assert.Equal(["Bé An", "Chị Lan", "Nguyễn Văn Minh"], maPreviewMembers.CopiedMembers.OrderBy(x => x, StringComparer.Ordinal).ToArray());

            // 2. First commit: SKIP MA, CREATE_SEPARATE CA -> creates only CA
            using (var copySkipReq = new HttpRequestMessage(HttpMethod.Post, copyPathB)
            {
                Content = JsonContent.Create(new CopyGuestsRequest(
                    recA.Id,
                    [ma.PartyId!.Value, ca.PartyId!.Value],
                    CopyMembers: true,
                    Decisions: [new(ma.PartyId.Value, "SKIP"), new(ca.PartyId.Value, "CREATE_SEPARATE")]))
            })
            {
                copySkipReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var skipOutcome = await Read<CopyGuestsResultDto>(await owner.SendAsync(copySkipReq));
                Assert.Equal((1, 3, 1), (skipOutcome.CreatedPartyCount, skipOutcome.CreatedPlaceCount, skipOutcome.SkippedCount));
            }

            // 3. Second commit: Copy MA with CREATE_SEPARATE and CopyMembers=true -> independent PartyId, GuestIds, InvitationId, token, and zero operational state!
            CopyGuestsResultDto copiedMaOutcome;
            using (var copyCreateReq = new HttpRequestMessage(HttpMethod.Post, copyPathB)
            {
                Content = JsonContent.Create(new CopyGuestsRequest(
                    recA.Id,
                    [ma.PartyId!.Value],
                    CopyContacts: true,
                    CopyMembers: true,
                    KeepExpectedPeople: false,
                    Decisions: [new(ma.PartyId.Value, "CREATE_SEPARATE")]))
            })
            {
                copyCreateReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                copiedMaOutcome = await Read<CopyGuestsResultDto>(await owner.SendAsync(copyCreateReq));
            }
            Assert.Equal((1, 3, 0), (copiedMaOutcome.CreatedPartyCount, copiedMaOutcome.CreatedPlaceCount, copiedMaOutcome.SkippedCount));
            var copiedInvId = Assert.Single(copiedMaOutcome.CreatedInvitationIds);
            Assert.NotEqual(ma.Id, copiedInvId);
            Assert.NotEqual(mb.Id, copiedInvId);

            var copiedInvEntry = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .Include(g => g.Members)
                .AsNoTracking()
                .Where(g => g.Id == copiedInvId)
                .Select(g => new { Invitation = g, ReceptionId = EF.Property<Guid?>(g, "ReceptionId") })
                .SingleAsync();
            var copiedInv = copiedInvEntry.Invitation;
            Assert.NotEqual(ma.Id, copiedInv.Id);
            Assert.Equal(recB.Id, copiedInvEntry.ReceptionId);
            Assert.False(string.IsNullOrWhiteSpace(copiedInv.InvitationToken));
            Assert.NotEqual(
                await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(g => g.Id == ma.Id).Select(g => g.InvitationToken).SingleAsync(),
                copiedInv.InvitationToken);

            var sourceGuestIds = await db.Set<Guest>().AsNoTracking().Where(g => g.ReceptionInvitationId == ma.Id).Select(g => g.Id).ToListAsync();
            var copiedGuestIds = await db.Set<Guest>().AsNoTracking().Where(g => g.ReceptionInvitationId == copiedInv.Id).Select(g => g.Id).ToListAsync();
            Assert.Equal(3, copiedGuestIds.Count);
            Assert.Empty(sourceGuestIds.Intersect(copiedGuestIds));

            var copiedPlaceIds = copiedInv.Members.Select(s => s.Id).ToArray();
            Assert.False(await db.Set<SeatAssignment>().IgnoreQueryFilters().AnyAsync(s => copiedPlaceIds.Contains(s.PlaceId)));
            var copiedGifts = await owner.GetFromJsonAsync<JsonElement>($"{basePath}/receptions/{recB.Id}/gifts/reception");
            Assert.Equal(0, copiedGifts.GetArrayLength());

            // 4. Mutating source MA in RecA does NOT affect copied record in RecB
            var maPath = $"{basePath}/receptions/{recA.Id}/guest-planning/wedding-guests/{ma.Id}";
            var maDetail = await Read<WeddingGuestRowDto>(await owner.GetAsync(maPath));
            Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(
                maPath,
                new UpdateParty(
                    maDetail.Version,
                    "Nguyễn Văn Minh Đã Đổi Ở A",
                    "Chú",
                    "BRIDE",
                    GuestGroupKind.FRIENDS,
                    "0900001111",
                    "changed@example.test",
                    "Đổi ghi chú A",
                    maSlot.Id))).StatusCode);

            var copiedAfterSourceEdit = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(p => p.Members).AsNoTracking().SingleAsync(p => p.Id == copiedInv.Id);
            Assert.Equal("Nguyễn Văn Minh & Chị Lan & Bé An", copiedAfterSourceEdit.RecipientName);
            Assert.Equal("0901234567", PartyContacts.FirstPhone(copiedAfterSourceEdit.Members));

            // 5. Security & lifecycle guards: copy to itself (422), copy from other wedding (404), copy to finalized reception (422), forbidden co-host (404/403)
            Assert.Equal(
                HttpStatusCode.UnprocessableEntity,
                (await owner.PostAsJsonAsync($"{copyPathB}/preview", new CopyGuestsRequest(recB.Id))).StatusCode);
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await owner.PostAsJsonAsync($"{copyPathB}/preview", new CopyGuestsRequest(recOtherWedding.Id))).StatusCode);
            Assert.Equal(
                HttpStatusCode.UnprocessableEntity,
                (await owner.PostAsJsonAsync($"{basePath}/receptions/{recEnded.Id}/guest-planning/copy/preview", new CopyGuestsRequest(recA.Id))).StatusCode);

            using var restrictedCohost = await CoHostPermissionTests.SignIn(factory, "s5-3-cohost");
            var cohostEmail = (await restrictedCohost.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("email").GetString()!;
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(
                $"{basePath}/co-host-invitations",
                new CreateCoHostInvitationInput(
                    cohostEmail,
                    [new("GUEST_EDIT", [GuestGroupKind.FRIENDS], false, recB.Id)]))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await restrictedCohost.PostAsJsonAsync(
                "/api/co-host-invitations/accept",
                new { token = DatabaseApiFactory.GetInvitationToken(cohostEmail) })).StatusCode);

            // Co-host only granted RecB cannot copy from RecA (404 RECEPTION_NOT_FOUND - zero existence leak)
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await restrictedCohost.PostAsJsonAsync($"{copyPathB}/preview", new CopyGuestsRequest(recA.Id))).StatusCode);
        });

    [PostgreSqlFact]
    public Task CopyChain_AToBToC_And_PresetIdentity_ShareThankYouIdentityIdWithoutOverwriting() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "s5-copy-tyid");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s5-copy-tyid-wedding");
            var basePath = $"/api/weddings/{wedding.Id}";

            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, PlanLimits.Unlimited.ToJson(), Plan.Active);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions", new CreateReception("Tiệc A", MaxCapacity: 50, DefaultPartySlots: 1)));
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions", new CreateReception("Tiệc B", MaxCapacity: 50, DefaultPartySlots: 1)));
            var recC = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
                $"{basePath}/receptions", new CreateReception("Tiệc C", MaxCapacity: 50, DefaultPartySlots: 1)));

            // Create guest A (no ThankYouIdentityId initially)
            PlanningGuestDto createdA;
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Nguyễn Văn A", "Anh", ExpectedPeople: 1, Side: "GROOM", Group: GuestGroupKind.FRIENDS, Phone: "0901112222", Email: "a@example.test")) })
            {
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                createdA = await Read<PlanningGuestDto>(await owner.SendAsync(req));
            }

            // Create guest X with a pre-existing ThankYouIdentityId
            var presetId = Guid.NewGuid();
            PlanningGuestDto createdX;
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Trần Thị X", "Chị", ExpectedPeople: 1, Side: "BRIDE", Group: GuestGroupKind.FAMILY, Phone: "0903334444", Email: "x@example.test")) })
            {
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                createdX = await Read<PlanningGuestDto>(await owner.SendAsync(req));
            }
            var invXEntity = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().SingleAsync(i => i.Id == createdX.Id);
            invXEntity.ThankYouIdentityId = presetId;
            await db.SaveChangesAsync();

            // Copy A & X from A -> B
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recB.Id}/guest-planning/copy")
            { Content = JsonContent.Create(new CopyGuestsRequest(recA.Id, PartyIds: [createdA.PartyId!.Value, createdX.PartyId!.Value])) })
            {
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var resAB = await Read<CopyGuestsResultDto>(await owner.SendAsync(req));
                Assert.Equal(2, resAB.CreatedPartyCount);
            }

            var invA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == createdA.Id);
            var invX = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == createdX.Id);
            var invBList = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(i => EF.Property<Guid?>(i, "ReceptionId") == recB.Id).ToListAsync();
            Assert.Equal(2, invBList.Count);
            Assert.NotNull(invA.ThankYouIdentityId);
            Assert.Equal(presetId, invX.ThankYouIdentityId); // Never overwritten!
            Assert.Contains(invBList, i => i.ThankYouIdentityId == invA.ThankYouIdentityId);
            Assert.Contains(invBList, i => i.ThankYouIdentityId == presetId);

            // Copy B -> C (chain A -> B -> C)
            var invBA = invBList.Single(i => i.ThankYouIdentityId == invA.ThankYouIdentityId);
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recC.Id}/guest-planning/copy")
            { Content = JsonContent.Create(new CopyGuestsRequest(recB.Id, PartyIds: [invBA.Id])) })
            {
                req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var resBC = await Read<CopyGuestsResultDto>(await owner.SendAsync(req));
                Assert.Equal(1, resBC.CreatedPartyCount);
            }

            var invC = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(i => EF.Property<Guid?>(i, "ReceptionId") == recC.Id);
            var invBAAfter = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == invBA.Id);
            Assert.Equal(invA.ThankYouIdentityId, invBAAfter.ThankYouIdentityId);
            Assert.Equal(invA.ThankYouIdentityId, invC.ThankYouIdentityId);
        });

    private static async Task<PlanningImportResult> CommitImport(HttpClient client, string importPath, PlanningImport body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, importPath)
        {
            Content = JsonContent.Create(body)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<PlanningImportResult>(await client.SendAsync(req));
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

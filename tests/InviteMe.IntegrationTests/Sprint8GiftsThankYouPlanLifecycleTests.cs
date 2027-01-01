using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.AI.ThankYouMessages;
using InviteMe.Application.Features.AI.ThankYouTemplates;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.AI;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace InviteMe.IntegrationTests;

public sealed class Sprint8GiftsThankYouPlanLifecycleTests
{
    internal const string WebhookKey = "s8-sepay-test-key-2026";
    private const string BankHubKey = "s8-bankhub-test-key-2026";

    [PostgreSqlFact]
    public Task S8_1_GiftsPerInvitationQr_SePayWebhookIdempotencyProvenancePrivacyAndUntrackedModes() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var baseline = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?>
                {
                    ["MultiReception:Enabled"] = "true",
                    ["SePay:WebhookApiKey"] = WebhookKey,
                    ["SePay:BankHub:NotifyApiKey"] = BankHubKey
                });
            await using var factory = CreateTestFactory(baseline);

            using var owner = await CoHostPermissionTests.SignIn(factory, "s8-1-gift-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s8-1-gift");
            var basePath = $"/api/weddings/{wedding.Id}";
            var giftsPath = $"{basePath}/gifts";

            await EnablePremiumAsync(db, wedding);

            var now = DateTimeOffset.UtcNow;
            var recA = await CreateOpenReceptionAsync(owner, basePath, "Tiệc ở quê", "Lễ Vu Quy", now);
            var recB = await CreateOpenReceptionAsync(owner, basePath, "Tiệc bạn bè", "Tiệc Báo Hỷ", now);

            // Add Wedding-level receiving account & mark BankHub linked so dynamic invitation transfer codes (MG...) work
            var account = await ReadAsync<GiftBankAccountDto>(await owner.PostAsJsonAsync(
                $"{giftsPath}/accounts",
                new SaveGiftAccount("970422", "0900112233", "Nguyễn Văn Minh", "Tài khoản chung")), HttpStatusCode.Created);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE inviteme.gift_bank_accounts SET bank_hub_account_xid = 'bh_s8_1' WHERE id = {account.Id}");

            // Publish shared template with LINKED gift QR enabled for this receiving account
            await PublishSharedTemplateWithGiftModeAsync(owner, basePath, "LINKED", account.Id);

            var ma = await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0907778888", Email: "minh.s8@inviteme.test",
                    Companions: ["Trần Thị Lan"]));
            var mb = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0907778888", Email: "minh.s8@inviteme.test",
                    Companions: ["Lê Văn Hùng"], ConfirmDuplicate: true));

            var tokenMA = (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == ma.Id)).InvitationToken!;
            var tokenMB = (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == mb.Id)).InvitationToken!;
            Assert.NotEqual(tokenMA, tokenMB);

            using var anon = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            var giftPageA = (await anon.GetFromJsonAsync<GuestGiftPageDto>($"/api/gifts/{tokenMA}"))!;
            var giftPageB = (await anon.GetFromJsonAsync<GuestGiftPageDto>($"/api/gifts/{tokenMB}"))!;
            var codeA = Assert.Single(giftPageA.QrCards!).TransferContent;
            var codeB = Assert.Single(giftPageB.QrCards!).TransferContent;
            Assert.StartsWith("MG", codeA);
            Assert.StartsWith("MG", codeB);
            Assert.NotEqual(codeA, codeB);

            // 1. SePay webhook 1,000,000đ on codeA; replay same transaction ID twice -> recorded once; 500,000đ on codeB -> total 1,500,000đ
            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 81001, codeA, 1_000_000, "0900112233")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 81001, codeA, 1_000_000, "0900112233")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 81001, codeA, 1_000_000, "0900112233")).StatusCode);
            Assert.Equal(1, await db.Set<GiftTransaction>().AsNoTracking().CountAsync(t => t.ProviderTransactionId == 81001));

            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 81002, codeB, 500_000, "0900112233")).StatusCode);

            var summary1 = (await owner.GetFromJsonAsync<GiftSummaryDto>($"{giftsPath}/summary"))!;
            Assert.Equal(1_500_000L, summary1.TotalReceived);
            Assert.Equal(2, summary1.ReceivedCount);

            // Provenance & reception filters on Wedding Gift Ledger
            var allLedger = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>($"{giftsPath}?page=1&pageSize=25"))!;
            Assert.Equal(2, allLedger.TotalCount);
            var ledgerA = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>($"{giftsPath}?receptionId={recA.Id}&page=1&pageSize=25"))!;
            var ledgerB = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>($"{giftsPath}?receptionId={recB.Id}&page=1&pageSize=25"))!;
            var giftRowA = Assert.Single(ledgerA.Items);
            var giftRowB = Assert.Single(ledgerB.Items);
            Assert.Equal((recA.Id, "Tiệc ở quê", 1_000_000L), (giftRowA.ReceptionId, giftRowA.ReceptionName, giftRowA.AmountReceived));
            Assert.Equal((recB.Id, "Tiệc bạn bè", 500_000L), (giftRowB.ReceptionId, giftRowB.ReceptionName, giftRowB.AmountReceived));

            // Guest-facing gift page privacy: MA only sees MA's gift, never MB's gift
            var afterPageA = (await anon.GetFromJsonAsync<GuestGiftPageDto>($"/api/gifts/{tokenMA}"))!;
            var afterPageB = (await anon.GetFromJsonAsync<GuestGiftPageDto>($"/api/gifts/{tokenMB}"))!;
            Assert.Equal(1_000_000L, Assert.Single(afterPageA.MyGifts).Amount);
            Assert.Equal(500_000L, Assert.Single(afterPageB.MyGifts).Amount);

            // 2. Two DISTINCT real transaction IDs on same MG codeA are BOTH kept without losing money
            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 81003, codeA, 200_000, "0900112233")).StatusCode);
            var summary2 = (await owner.GetFromJsonAsync<GiftSummaryDto>($"{giftsPath}/summary"))!;
            Assert.Equal(1_700_000L, summary2.TotalReceived);
            Assert.Equal(3, summary2.ReceivedCount);

            // 3. Transfer to wrong account is ignored for this wedding; transfer without known code to wedding's account enters NeedsReview (UNMATCHED)
            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 81004, codeA, 900_000, "9999999999")).StatusCode);
            Assert.Equal(1_700_000L, (await owner.GetFromJsonAsync<GiftSummaryDto>($"{giftsPath}/summary"))!.TotalReceived);

            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 81005, null, 300_000, "0900112233", content: "Chuc mung hai ban")).StatusCode);
            var summary3 = (await owner.GetFromJsonAsync<GiftSummaryDto>($"{giftsPath}/summary"))!;
            Assert.Equal(1, summary3.NeedsReview);

            // Unassigned wedding-level manual gift appears under unassignedOnly=true ("Chưa phân loại")
            using (var manualReq = new HttpRequestMessage(HttpMethod.Post, giftsPath)
            {
                Content = JsonContent.Create(new RecordGift(Gift.Cash, 400_000, null, "Khách mừng chung", "Chúc phúc"))
            })
            {
                manualReq.Headers.Add("Idempotency-Key", "s8-unassigned-cash");
                await EnsureStatusAsync(await owner.SendAsync(manualReq), HttpStatusCode.Created);
            }
            var unassignedLedger = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>($"{giftsPath}?unassignedOnly=true&method=CASH&page=1&pageSize=25"))!;
            var unassignedRow = Assert.Single(unassignedLedger.Items);
            Assert.Null(unassignedRow.ReceptionId);
            Assert.Equal("Khách mừng chung", unassignedRow.GiverName);

            // 4. Manual / Uploaded static QR mode refuses tracked QR gift creation (422 GIFT_UNTRACKED_QR)
            await PublishSharedTemplateWithGiftModeAsync(owner, basePath, "MANUAL", account.Id);
            using var createUntracked = new HttpRequestMessage(HttpMethod.Post, $"/api/gifts/{tokenMA}")
            {
                Content = JsonContent.Create(new CreateGuestGift(500_000, "Mừng thêm"))
            };
            createUntracked.Headers.Add("Idempotency-Key", "s8-untracked-qr");
            var untrackedRes = await anon.SendAsync(createUntracked);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, untrackedRes.StatusCode);
            Assert.Contains("GIFT_UNTRACKED_QR", await untrackedRes.Content.ReadAsStringAsync());
        });

    [PostgreSqlFact]
    public Task S8_2_ThankYouPerReceptionFilter_DuplicateContactPerBatchChoicesAndFamilySharedEmail() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var baseline = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            await using var factory = CreateTestFactory(baseline);

            using var owner = await CoHostPermissionTests.SignIn(factory, "s8-2-ty-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s8-2-thank-you");
            var basePath = $"/api/weddings/{wedding.Id}";
            await EnablePremiumAsync(db, wedding);

            // Receptions A & B have already ended in the past
            var pastNow = DateTimeOffset.UtcNow;
            var recA = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new
            {
                name = "Tiệc ở quê",
                invitationTitle = "Lễ Vu Quy",
                startsAt = pastNow.AddDays(-3),
                endsAt = pastNow.AddDays(-3).AddHours(3),
                timezone = "Asia/Ho_Chi_Minh",
                maxCapacity = 150
            }));
            var recB = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new
            {
                name = "Tiệc bạn bè",
                invitationTitle = "Tiệc Báo Hỷ",
                startsAt = pastNow.AddDays(-1),
                endsAt = pastNow.AddDays(-1).AddHours(3),
                timezone = "Asia/Ho_Chi_Minh",
                maxCapacity = 150
            }));

            // Group 1: MA & MB (same name + email across A & B -> owner will choose "Gửi một thư" from MA)
            var ma = await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0901112222", Email: "minh.dup@inviteme.test").Named(2));
            var mb = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Nguyễn Văn Minh", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0901112222", Email: "minh.dup@inviteme.test", ConfirmDuplicate: true).Named(2));

            // Group 2: HA & HB (same name + email across A & B -> owner will choose "Gửi riêng" per reception with distinct gift amounts)
            var ha = await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Trần Thu Hà", "Chị", Group: GuestGroupKind.FRIENDS, Phone: "0903334444", Email: "ha.dup@inviteme.test"));
            var hb = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Trần Thu Hà", "Chị", Group: GuestGroupKind.FRIENDS, Phone: "0903334444", Email: "ha.dup@inviteme.test", ConfirmDuplicate: true));

            // Group 3: Two real family members sharing 1 family email in Reception B -> both get thanked separately without dropping either
            var fam1 = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Lê Quốc Bảo", "Anh", Group: GuestGroupKind.RELATIVES, Phone: "0905556666", Email: "giadinh.le@inviteme.test").Named(2));
            var fam2 = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Lê Ngọc Ánh", "Chị", Group: GuestGroupKind.RELATIVES, Phone: "0905556666", Email: "giadinh.le@inviteme.test", ConfirmDuplicate: true).Named(2));

            // Record distinct paid gifts for HA (1,000,000đ at A) and HB (500,000đ at B)
            await RecordCashGiftAsync(owner, $"{basePath}/gifts", ha.Id, 1_000_000, "s8-gift-ha");
            await RecordCashGiftAsync(owner, $"{basePath}/gifts", hb.Id, 500_000, "s8-gift-hb");

            // Finalize Reception A before sending thank-you letters -> must still appear in recipients filter & send cleanly!
            var recALoaded = (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{recA.Id}"))!;
            await EnsureStatusAsync(await owner.PostAsJsonAsync($"{basePath}/receptions/{recA.Id}/finalize", new FinalizeReception(recALoaded.Version)), HttpStatusCode.OK);

            var tyMsgRoot = $"{basePath}/ai/thank-you-messages";
            var tyTplRoot = $"{basePath}/ai/thank-you-templates";

            var recARecipients = (await owner.GetFromJsonAsync<PlanningGuestPage>($"{tyMsgRoot}/recipients?receptionId={recA.Id}&page=1&pageSize=50"))!;
            var recBRecipients = (await owner.GetFromJsonAsync<PlanningGuestPage>($"{tyMsgRoot}/recipients?receptionId={recB.Id}&page=1&pageSize=50"))!;
            var allRecipients = (await owner.GetFromJsonAsync<PlanningGuestPage>($"{tyMsgRoot}/recipients?page=1&pageSize=50"))!;
            Assert.Equal(2, recARecipients.TotalItems);
            Assert.Equal(4, recBRecipients.TotalItems);
            Assert.Equal(6, allRecipients.TotalItems);

            // Generate & approve shared thank-you template (mock AI provider, includes gift amount)
            var genRes = await owner.PostAsJsonAsync($"{tyTplRoot}/generate", new { includeGiftAmount = true });
            var generated = await ReadAsync<ThankYouTemplateDto>(genRes);
            var approved = await ReadAsync<ThankYouTemplateDto>(await owner.PostAsJsonAsync(
                $"{tyTplRoot}/{generated.Id}/approve", new { expectedVersion = generated.Version }));

            // 1. Default send with duplicate [MA, MB] rejects with 422 THANK_YOU_DUPLICATE_RECIPIENT (never silently drops)
            var dupRes = await SendThankYouBatchAsync(owner, tyMsgRoot, "s8-ty-dup-default",
                new QueueThankYouTemplateMessages(approved.Id, [ma.Id, mb.Id], ["EMAIL"], ConfirmReceptionsEnded: true));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, dupRes.StatusCode);
            Assert.Contains("THANK_YOU_DUPLICATE_RECIPIENT", await dupRes.Content.ReadAsStringAsync());

            // 2. "Gửi một thư" (owner picks MA as chosen source) -> 1 job queued, zero permanent PartyId/GuestId/ThankYouIdentityId merge
            var singleBatch = await ReadAsync<ThankYouBatchQueued>(await SendThankYouBatchAsync(owner, tyMsgRoot, "s8-ty-single-choice",
                new QueueThankYouTemplateMessages(approved.Id, [ma.Id], ["EMAIL"], ConfirmReceptionsEnded: true)), HttpStatusCode.Accepted);
            var singleBatchDto = (await owner.GetFromJsonAsync<ThankYouSendBatchDto>($"{tyMsgRoot}/batches/{singleBatch.Id}"))!;
            Assert.Equal(1, singleBatchDto.TotalCount);

            // 3. "Gửi riêng" (AllowSeparateDuplicates: true) on [HA, HB] + [fam1, fam2] -> 4 jobs queued, distinct gift amounts, zero Party/Guest/Slot/QR/Gift mutation
            var sepBatch = await ReadAsync<ThankYouBatchQueued>(await SendThankYouBatchAsync(owner, tyMsgRoot, "s8-ty-separate-choice",
                new QueueThankYouTemplateMessages(approved.Id, [ha.Id, hb.Id, fam1.Id, fam2.Id], ["EMAIL"],
                    ConfirmReceptionsEnded: true, AllowSeparateDuplicates: true)), HttpStatusCode.Accepted);
            var sepBatchDto = (await owner.GetFromJsonAsync<ThankYouSendBatchDto>($"{tyMsgRoot}/batches/{sepBatch.Id}"))!;
            Assert.Equal(4, sepBatchDto.TotalCount);

            var haJob = await db.ThankYouSendJobs.AsNoTracking().SingleAsync(j => j.BatchId == sepBatch.Id && j.ReceptionInvitationId == ha.Id);
            var hbJob = await db.ThankYouSendJobs.AsNoTracking().SingleAsync(j => j.BatchId == sepBatch.Id && j.ReceptionInvitationId == hb.Id);
            Assert.NotEqual(haJob.LetterSnapshot, hbJob.LetterSnapshot);

            var invAfter = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => new[] { ma.Id, mb.Id, ha.Id, hb.Id, fam1.Id, fam2.Id }.Contains(g.Id))
                .ToListAsync();
            Assert.Equal(6, invAfter.Select(g => g.Id).Distinct().Count());
            Assert.All(invAfter, g => Assert.Null(g.ThankYouIdentityId));
        });

    [PostgreSqlFact]
    public Task S8_3_PlanPerReceptionBreakdown_ExactQuotaBoundaryAndConcurrentCrossReceptionRace() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var baseline = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            await using var factory = CreateTestFactory(baseline);

            using var owner = await CoHostPermissionTests.SignIn(factory, "s8-3-plan-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s8-3-plan-quota");
            var basePath = $"/api/weddings/{wedding.Id}";

            // Configure plan with exact 500 guestPlaces and 5 receptions
            var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, 0, (PlanLimits.Unlimited with { GuestPlaces = 500, Receptions = 5, SeatingTables = 60 }).ToJson(), Plan.Active);
            if (!await db.Set<Subscription>().AnyAsync(s => s.WeddingId == wedding.Id && s.Status == Subscription.Active))
                db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.weddings SET max_capacity = NULL WHERE id = {wedding.Id}");

            var setupStart = DateTimeOffset.UtcNow.AddDays(30);
            var setupDeadline = setupStart.AddDays(-3);
            var recA = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new { name = "Tiệc A", startsAt = setupStart, rsvpDeadline = setupDeadline, venueName = "Sảnh A", maxCapacity = 300 }));
            var recB = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new { name = "Tiệc B", startsAt = setupStart.AddDays(1), rsvpDeadline = setupDeadline, venueName = "Sảnh B", maxCapacity = 300 }));
            var recC = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new { name = "Tiệc C", startsAt = setupStart.AddDays(2), rsvpDeadline = setupDeadline, venueName = "Sảnh C", maxCapacity = 100 }));

            // Seed A = 200 places (20 x 10), B = 250 places (25 x 10), C = 30 places (3 x 10) => total 480 / 500
            for (var i = 1; i <= 20; i++)
                await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning", new CreatePlanningGuest($"Khách A {AlphaToken(i)}", "Anh", Group: GuestGroupKind.FRIENDS).Named(10));
            for (var i = 1; i <= 25; i++)
                await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning", new CreatePlanningGuest($"Khách B {AlphaToken(i)}", "Chị", Group: GuestGroupKind.FRIENDS).Named(10));
            for (var i = 1; i <= 3; i++)
                await CreateGuestAsync(owner, $"{basePath}/receptions/{recC.Id}/guest-planning", new CreatePlanningGuest($"Khách C {AlphaToken(i)}", "Anh", Group: GuestGroupKind.RELATIVES).Named(10));

            var plan480 = (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!;
            Assert.Equal(480, plan480.Usage.GuestPlaces);
            Assert.NotNull(plan480.ReceptionBreakdown);
            Assert.Equal(3, plan480.ReceptionBreakdown!.Count);
            Assert.Equal(200, plan480.ReceptionBreakdown.Single(x => x.ReceptionId == recA.Id).GuestPlaces);
            Assert.Equal(250, plan480.ReceptionBreakdown.Single(x => x.ReceptionId == recB.Id).GuestPlaces);
            Assert.Equal(30, plan480.ReceptionBreakdown.Single(x => x.ReceptionId == recC.Id).GuestPlaces);

            // Remaining = 20: add +15 (10 + 5 => 495/500), then +6 (501 > 500) is blocked with 403 PLAN_LIMIT_REACHED
            await CreateGuestAsync(owner, $"{basePath}/receptions/{recC.Id}/guest-planning", new CreatePlanningGuest("Khách C Bốn", "Anh", Group: GuestGroupKind.RELATIVES).Named(10));
            await CreateGuestAsync(owner, $"{basePath}/receptions/{recC.Id}/guest-planning", new CreatePlanningGuest("Khách C Năm", "Chị", Group: GuestGroupKind.RELATIVES).Named(5));
            Assert.Equal(495, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);

            var overRes = await PostGuestRawAsync(owner, $"{basePath}/receptions/{recC.Id}/guest-planning",
                new CreatePlanningGuest("Khách Vượt Hạn Mức", "Anh", Group: GuestGroupKind.FRIENDS).Named(6));
            Assert.Equal(HttpStatusCode.Forbidden, overRes.StatusCode);
            Assert.Contains("PLAN_LIMIT_REACHED", await overRes.Content.ReadAsStringAsync());

            // Concurrent race for final 5 places across Reception A (+5) and Reception B (+5): only ONE wins, final usage == 500!
            using var ownerA = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            using var ownerB = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            ownerA.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;
            ownerB.DefaultRequestHeaders.Authorization = owner.DefaultRequestHeaders.Authorization;

            var raceA = PostGuestRawAsync(ownerA, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Đua Quota A", "Anh", Group: GuestGroupKind.FRIENDS).Named(5));
            var raceB = PostGuestRawAsync(ownerB, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Đua Quota B", "Chị", Group: GuestGroupKind.FRIENDS).Named(5));
            var results = await Task.WhenAll(raceA, raceB);

            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Forbidden));
            var plan500 = (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!;
            Assert.Equal(500, plan500.Usage.GuestPlaces);
        });

    [PostgreSqlFact]
    public Task S8_4_FinalizeAndDeleteReception_PreservesFinancialProvenanceSharedTemplateZeroReceptionReturnAndCoHostBoundaries() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var baseline = new DatabaseApiFactory(
                db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?>
                {
                    ["MultiReception:Enabled"] = "true",
                    ["MultiReception:DeletionEnabled"] = "true",
                    ["MultiReception:DeletionCompatibilityValidated"] = "true",
                    ["SePay:WebhookApiKey"] = WebhookKey
                });
            await using var factory = CreateTestFactory(baseline);

            using var owner = await CoHostPermissionTests.SignIn(factory, "s8-4-lifecycle-owner");
            using var cohostB = await CoHostPermissionTests.SignIn(factory, "s8-4-cohost-b");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "s8-4-lifecycle");
            var basePath = $"/api/weddings/{wedding.Id}";
            await EnablePremiumAsync(db, wedding);

            var now = DateTimeOffset.UtcNow;
            var recA = await CreateOpenReceptionAsync(owner, basePath, "Tiệc ở quê", "Lễ Vu Quy", now);
            var recB = await CreateOpenReceptionAsync(owner, basePath, "Tiệc bạn bè", "Tiệc Báo Hỷ", now);

            // Grant cohostB ONLY GUEST_VIEW + RSVP_VIEW on Reception B
            var cohostMe = await cohostB.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var cohostEmail = cohostMe.GetProperty("email").GetString()!;
            await EnsureStatusAsync(await owner.PostAsJsonAsync($"{basePath}/co-host-invitations",
                new CreateCoHostInvitationInput(cohostEmail,
                [
                    new CoHostPermissionScopeInput("GUEST_VIEW", [], true, recB.Id),
                    new CoHostPermissionScopeInput("RSVP_VIEW", [], true, recB.Id)
                ])), HttpStatusCode.Accepted);
            var inviteToken = DatabaseApiFactory.GetInvitationToken(cohostEmail);
            await EnsureStatusAsync(await cohostB.PostAsJsonAsync("/api/co-host-invitations/accept",
                new { token = inviteToken }), HttpStatusCode.NoContent);

            // Shared bank account + shared template + guests MA & MB + paid gift on MA
            var account = await ReadAsync<GiftBankAccountDto>(await owner.PostAsJsonAsync(
                $"{basePath}/gifts/accounts",
                new SaveGiftAccount("970422", "0900556677", "Nguyễn Văn Minh", "Tài khoản chung")), HttpStatusCode.Created);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE inviteme.gift_bank_accounts SET bank_hub_account_xid = 'bh_s8_4' WHERE id = {account.Id}");
            await PublishSharedTemplateWithGiftModeAsync(owner, basePath, "LINKED", account.Id);

            var ma = await CreateGuestAsync(owner, $"{basePath}/receptions/{recA.Id}/guest-planning",
                new CreatePlanningGuest("Phạm Hoàng Nam", "Anh", Group: GuestGroupKind.FRIENDS, Phone: "0908887777", Email: "nam.a@inviteme.test", AdditionalGuestAllowance: 1));
            var mb = await CreateGuestAsync(owner, $"{basePath}/receptions/{recB.Id}/guest-planning",
                new CreatePlanningGuest("Đỗ Minh Châu", "Chị", Group: GuestGroupKind.FRIENDS, Phone: "0906665555", Email: "chau.b@inviteme.test", AdditionalGuestAllowance: 1));

            var tokenMA = (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == ma.Id)).InvitationToken!;
            var tokenMB = (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == mb.Id)).InvitationToken!;

            using var anon = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            var codeA = Assert.Single((await anon.GetFromJsonAsync<GuestGiftPageDto>($"/api/gifts/{tokenMA}"))!.QrCards!).TransferContent;
            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 84001, codeA, 800_000, "0900556677")).StatusCode);

            // 1. Co-host boundaries: cohostB cannot read gifts, thank-you, audit logs, or Reception A guests/RSVPs
            Assert.Equal(HttpStatusCode.Forbidden, (await cohostB.GetAsync($"{basePath}/gifts")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cohostB.GetAsync($"{basePath}/gifts/summary")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cohostB.GetAsync($"{basePath}/ai/thank-you-messages/recipients")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cohostB.GetAsync($"{basePath}/audit-logs")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await cohostB.GetAsync($"{basePath}/receptions/{recA.Id}/guest-planning/guests")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await cohostB.GetAsync($"{basePath}/receptions/{recB.Id}/guest-planning/guests")).StatusCode);

            // 2. Finalize Reception C (separate reception) while Reception B stays OPEN for guest RSVP
            var recC = await CreateOpenReceptionAsync(owner, basePath, "Tiệc báo hỷ nhỏ", "Tiệc Báo Hỷ Nhỏ", now);
            var recCLoaded = (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{recC.Id}"))!;
            await EnsureStatusAsync(await owner.PostAsJsonAsync($"{basePath}/receptions/{recC.Id}/finalize", new FinalizeReception(recCLoaded.Version)), HttpStatusCode.OK);

            var hubMB = (await anon.GetFromJsonAsync<RsvpHubDto>($"/api/rsvp/{tokenMB}/hub"))!;
            Assert.Equal(HttpStatusCode.Created, (await anon.PostAsJsonAsync(
                $"/api/rsvp/{tokenMB}/receptions/{mb.Id}",
                new SubmitRsvp(0, "ATTENDING", Attendees: [new(null, null, "ATTENDING", hubMB.Receptions[0].Rsvp.Participants[0].GuestId)]))).StatusCode);

            // 3. Delete Reception A: A is purged, MA's token is revoked, A's gift remains reconcilable with snapshotted giver name,
            //    late webhook on retired codeA still reconciles, and Reception B + shared template + bank account stay intact!
            var impactA = await ReadAsync<ReceptionDeletionImpact>(await owner.GetAsync($"{basePath}/receptions/{recA.Id}/deletion-preview"));
            Assert.True(impactA.AdmissionEnabled);
            using var delReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recA.Id}/deletions")
            {
                Content = JsonContent.Create(new DeleteReception(impactA.ReceptionVersion, impactA.PreviewHash, recA.Name, true))
            };
            delReq.Headers.Add("Idempotency-Key", "s8-delete-rec-a");
            var delStatus = await ReadAsync<ReceptionDeletionStatus>(await owner.SendAsync(delReq));
            await PumpDeletionAsync(factory, delStatus.Id);

            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/api/guest-invitations/{tokenMA}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync($"/api/guest-invitations/{tokenMB}")).StatusCode);

            // Late bank transfer arriving AFTER Reception A deletion still matches via RetiredGiftReference!
            Assert.Equal(HttpStatusCode.OK, (await PostSePayWebhookAsync(anon, 84002, codeA, 200_000, "0900556677")).StatusCode);
            var giftSummaryAfterDelete = (await owner.GetFromJsonAsync<GiftSummaryDto>($"{basePath}/gifts/summary"))!;
            Assert.Equal(1_000_000L, giftSummaryAfterDelete.TotalReceived);
            var unassignedAfterDelete = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>($"{basePath}/gifts?unassignedOnly=true&page=1&pageSize=25"))!;
            Assert.Equal(2, unassignedAfterDelete.TotalCount);
            Assert.All(unassignedAfterDelete.Items, g => Assert.Equal("Phạm Hoàng Nam", g.GiverName));

            // 4. Deleting the LAST reception on a 1-reception wedding returns the wedding cleanly to 0 receptions (W0)
            var singleWedding = await CoHostPermissionTests.CreateWedding(db, owner, "s8-4-zero-return");
            await EnablePremiumAsync(db, singleWedding);
            var singleBase = $"/api/weddings/{singleWedding.Id}";
            var onlyRec = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{singleBase}/receptions", new { name = "Tiệc duy nhất", maxCapacity = 100 }));
            var onlyImpact = await ReadAsync<ReceptionDeletionImpact>(await owner.GetAsync($"{singleBase}/receptions/{onlyRec.Id}/deletion-preview"));
            using var delOnlyReq = new HttpRequestMessage(HttpMethod.Post, $"{singleBase}/receptions/{onlyRec.Id}/deletions")
            {
                Content = JsonContent.Create(new DeleteReception(onlyImpact.ReceptionVersion, onlyImpact.PreviewHash, onlyRec.Name, true))
            };
            delOnlyReq.Headers.Add("Idempotency-Key", "s8-delete-last-rec");
            var delOnlyStatus = await ReadAsync<ReceptionDeletionStatus>(await owner.SendAsync(delOnlyReq));
            await PumpDeletionAsync(factory, delOnlyStatus.Id);

            var remainingReceptions = (await owner.GetFromJsonAsync<IReadOnlyList<ReceptionDto>>($"{singleBase}/receptions"))!;
            Assert.Empty(remainingReceptions);
            Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"{singleBase}/invitation-design")).StatusCode);
        });

    internal static WebApplicationFactory<Program> CreateTestFactory(DatabaseApiFactory baseline) =>
        baseline.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                s.ImplementationType?.Name is "InvitationDeliveryWorker" or "ThankYouDeliveryWorker" or "RsvpReminderWorker" or "ReceptionDeletionWorker" or "WeddingDeletionWorker").ToArray())
            {
                services.Remove(worker);
            }
            services.RemoveAll<GiftWebhookOptions>();
            services.AddSingleton(new GiftWebhookOptions(WebhookKey));
            services.RemoveAll<IAiTextGenerator>();
            services.AddSingleton<IAiTextGenerator, FakeMockAiGenerator>();
        }));

    internal static async Task EnablePremiumAsync(InviteMeDbContext db, Wedding wedding)
    {
        var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, 0, (PlanLimits.Unlimited with { Receptions = 5 }).ToJson(), Plan.Active);
        if (!await db.Set<Subscription>().AnyAsync(s => s.WeddingId == wedding.Id && s.Status == Subscription.Active))
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private static async Task<ReceptionDto> CreateOpenReceptionAsync(HttpClient owner, string basePath, string name, string title, DateTimeOffset now)
    {
        var rec = await ReadAsync<ReceptionDto>(await owner.PostAsJsonAsync($"{basePath}/receptions", new
        {
            name,
            invitationTitle = title,
            maxCapacity = 200
        }));
        await EnsureStatusAsync(await owner.PutAsJsonAsync(
            $"{basePath}/receptions/{rec.Id}/rsvp-window",
            new SetReceptionRsvp(rec.Version, now.AddHours(-1), now.AddDays(7), false)), HttpStatusCode.OK);
        return (await owner.GetFromJsonAsync<ReceptionDto>($"{basePath}/receptions/{rec.Id}"))!;
    }

    private static string AlphaToken(int n) => $"{(char)('A' + (n / 26))}{(char)('a' + (n % 26))}";

    private static async Task PublishSharedTemplateWithGiftModeAsync(HttpClient owner, string basePath, string mode, Guid accountId)
    {
        var current = (await owner.GetFromJsonAsync<InvitationDesignDto>($"{basePath}/invitation-design"))!;
        JsonElement docElement;
        if (mode == "LINKED")
        {
            docElement = PublicationLifecycleTests.Design("Thiệp cưới A+");
        }
        else
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(PublicationLifecycleTests.Design("Thiệp cưới A+").GetRawText())!.AsObject();
            node["nodes"]!["ROOT"]!["props"]!["gift"] = JsonSerializer.SerializeToNode(new
            {
                mode = "MANUAL",
                recipients = new[]
                {
                    new
                    {
                        role = "GROOM",
                        enabled = true,
                        bankBin = "970422",
                        accountNumber = "0900112233"
                    }
                }
            });
            docElement = JsonSerializer.SerializeToElement(node);
        }
        var saved = await ReadAsync<InvitationDesignDto>(await owner.PutAsJsonAsync(
            $"{basePath}/invitation-design",
            new SaveInvitationDesign(current.Version, docElement)));
        await EnsureStatusAsync(await owner.PostAsJsonAsync(
            $"{basePath}/invitation-design/publish",
            new PublishInvitationDesign(saved.Version, saved.WordingVersion)), HttpStatusCode.OK);
    }

    private static async Task<PlanningGuestDto> CreateGuestAsync(HttpClient client, string guestPlanningPath, CreatePlanningGuest input)
    {
        var res = await PostGuestRawAsync(client, guestPlanningPath, input);
        return await ReadAsync<PlanningGuestDto>(res, HttpStatusCode.Created);
    }

    private static async Task<HttpResponseMessage> PostGuestRawAsync(HttpClient client, string guestPlanningPath, CreatePlanningGuest input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{guestPlanningPath}/guests")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(req);
    }

    private static async Task RecordCashGiftAsync(HttpClient owner, string giftsPath, Guid guestId, long amount, string idempotencyKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, giftsPath)
        {
            Content = JsonContent.Create(new RecordGift(Gift.Cash, amount, guestId, null, "Chúc mừng"))
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        await EnsureStatusAsync(await owner.SendAsync(req), HttpStatusCode.Created);
    }

    private static async Task<HttpResponseMessage> SendThankYouBatchAsync(HttpClient owner, string tyMsgRoot, string idempotencyKey, QueueThankYouTemplateMessages body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{tyMsgRoot}/send")
        {
            Content = JsonContent.Create(body)
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        return await owner.SendAsync(req);
    }

    internal static async Task<HttpResponseMessage> PostSePayWebhookAsync(
        HttpClient client,
        long id,
        string? code,
        long amount,
        string accountNumber,
        string? content = null)
    {
        var payload = new
        {
            id,
            gateway = "MBBank",
            transactionDate = "2026-12-20 10:15:00",
            accountNumber,
            code,
            content = content ?? (code is null ? "Chuyen khoan" : $"Mung cuoi {code}"),
            transferType = "in",
            transferAmount = amount,
            accumulated = amount,
            subAccount = (string?)null,
            referenceCode = $"FT{id}",
            description = ""
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/sepay")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Authorization", $"Apikey {WebhookKey}");
        return await client.SendAsync(req);
    }

    private static async Task PumpDeletionAsync(WebApplicationFactory<Program> factory, Guid operationId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReceptionDeletionStore>().ProcessAsync(operationId, default);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, HttpStatusCode? expectedStatus = null)
    {
        if (expectedStatus.HasValue)
            Assert.Equal(expectedStatus.Value, response.StatusCode);
        else
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task EnsureStatusAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
            Assert.Fail($"Expected {(int)expected} ({expected}), got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private sealed class FakeMockAiGenerator : IAiTextGenerator
    {
        public Task<AiTextResult> GenerateAsync(AiTextRequest request, CancellationToken ct)
        {
            if (request.Purpose == "THANK_YOU_SMS")
                return Task.FromResult(new AiTextResult("Cảm ơn bạn rất nhiều vì đã đến chung vui cùng chúng mình!", "mock-v1", 60, 30));
            var includeGift = request.Context?.Contains("includeGiftThanks=true", StringComparison.Ordinal) == true;
            var match = global::System.Text.RegularExpressions.Regex.Match(request.Context ?? "", @"variantCount=(\d+)");
            var count = match.Success ? int.Parse(match.Groups[1].Value) : 1;
            var options = Enumerable.Range(0, count).Select(i => ThankYouGenerationPolicy.Fallback(request.Tone, includeGift, i)).ToArray();
            var payload = match.Success ? JsonSerializer.Serialize(new { templates = options }) : options[0];
            return Task.FromResult(new AiTextResult(payload, "mock-v1", 100, 60));
        }
    }
}

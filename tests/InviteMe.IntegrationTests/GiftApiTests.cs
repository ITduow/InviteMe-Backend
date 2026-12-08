using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Ports.Authentication;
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

/// <summary>
/// Guest08 / Couple08 through the real HTTP pipeline and PostgreSQL: VietQR gift, SePay webhook (same body as the
/// SePay Test mode payload), duplicates, unmatched transfers, cash entries, manual confirmation and owner-only access.
/// </summary>
public sealed class GiftApiTests
{
    private const string Password = "Test-only-Pass123!", WebhookKey = "test-key-123", BankHubKey = "bankhub-key-456";

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PublishedWebsiteQrVerifiesAccountAmountAndPrivateStatus() => WithApi(async (db, factory, owner, ownerId) =>
    {
        var weddingId = await Wedding(db, ownerId, "public-website-gifts");
        var groom = GiftBankAccount.Create(weddingId, "970422", "MBBank", "0000000001", "GROOM", null, DateTimeOffset.UtcNow);
        var bride = GiftBankAccount.Create(weddingId, "970422", "MBBank", "0000000002", "BRIDE", null, DateTimeOffset.UtcNow);
        groom.LinkBankHub("linked-groom-account");
        var settings = WeddingSettings.Create(weddingId);
        settings.SaveWebsiteDraft($$$$"""
            {"kind":"wedding-website","schemaVersion":4,"pages":[{"sections":[{"type":"gift"}]}],
             "content":{"gift":{"enabled":true,"selectedAccounts":[{"role":"groom","accountId":"{{{{groom.Id}}}}"},{"role":"bride","accountId":"{{{{bride.Id}}}}"}]}}}
            """);
        db.AddRange(groom, bride, settings);
        await db.SaveChangesAsync();
        using var guest = Client(factory);
        using var sepay = Client(factory);
        const string website = "/api/public/weddings/public-website-gifts";
        var host = $"/api/weddings/{weddingId}/gifts";
        var key = new string('a', 64);
        var input = new CreateWebsiteGift("groom", "  Nguyễn Văn A  ", 500_000, "970422", "0000000001");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(guest, website + "/gifts", input, key)).StatusCode);
        settings.PublishWebsite();
        await db.SaveChangesAsync();
        var publicSite = await guest.GetFromJsonAsync<JsonElement>(website);
        var accounts = publicSite.GetProperty("document").GetProperty("content").GetProperty("gift").GetProperty("publicAccounts");
        Assert.True(accounts[0].GetProperty("reconciliationEnabled").GetBoolean());
        Assert.False(accounts[1].GetProperty("reconciliationEnabled").GetBoolean());
        Assert.False(accounts[0].TryGetProperty("accountId", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(guest, website + "/gifts", input with { GiverName = " " }, key)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(guest, website + "/gifts", input with { Role = "bride" }, key)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(guest, website + "/gifts", input with { AccountNumber = "0000000002" }, key)).StatusCode);
        var created = await Send(guest, website + "/gifts", input, key);
        Assert.True(created.Headers.CacheControl?.NoStore);
        var first = await Read<WebsiteGiftQrDto>(created, HttpStatusCode.Created);
        var replay = await Read<WebsiteGiftQrDto>(await Send(guest, website + "/gifts", input, key), HttpStatusCode.OK);
        Assert.Equal(first, replay);
        Assert.Contains("amount=500000&addInfo=" + first.TransferContent, first.QrImageUrl);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(guest, website + "/gifts", input with { Amount = 300_000 }, key)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await WebsiteStatus(guest, first.Id, new string('b', 64))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "101", first.TransferContent, 500_000, account: bride.AccountNumber)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "102", first.TransferContent, 500_000, gateway: "Vietcombank")).StatusCode);
        Assert.Equal(Gift.Pending, (await Read<WebsiteGiftStatusDto>(await WebsiteStatus(guest, first.Id, key), HttpStatusCode.OK)).Status);

        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "103", first.TransferContent, 490_000)).StatusCode);
        Assert.Equal("REVIEW", (await Read<WebsiteGiftStatusDto>(await WebsiteStatus(guest, first.Id, key), HttpStatusCode.OK)).Status);
        Assert.Equal(0, (await owner.GetFromJsonAsync<GiftSummaryDto>(host + "/summary"))!.TotalReceived);
        var review = Assert.Single((await owner.GetFromJsonAsync<GiftTransactionDto[]>(host + "/transactions"))!);
        Assert.Equal((first.Id, "AMOUNT_MISMATCH", "Nguyễn Văn A", 500_000L),
            (review.GiftId, review.ReviewReason, review.WebsiteGiverName, review.WebsiteAmountExpected));
        var confirmed = await Read<GiftDto>(await owner.PostAsJsonAsync(host + $"/transactions/{review.Id}/assign",
            new AssignGiftTransaction(first.Id)), HttpStatusCode.OK);
        Assert.Null(confirmed.GuestId);
        Assert.Equal((490_000L, "groom"), (confirmed.AmountReceived, confirmed.WebsiteRole));
        var status = await WebsiteStatus(guest, first.Id, key);
        Assert.True(status.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
        Assert.Equal(Gift.Paid, Assert.Single(body.RootElement.EnumerateObject()).Value.GetString());

        var secondKey = new string('c', 64);
        var second = await Read<WebsiteGiftQrDto>(await Send(guest, website + "/gifts", input, secondKey), HttpStatusCode.Created);
        var lateAt = second.ExpiresAt.AddMinutes(1);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "104", second.TransferContent, 500_000, at: lateAt)).StatusCode);
        Assert.Equal("LATE", Assert.Single((await owner.GetFromJsonAsync<GiftTransactionDto[]>(host + "/transactions"))!).ReviewReason);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "105", second.TransferContent, 500_000)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "105", second.TransferContent, 500_000)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "106", second.TransferContent, 500_000)).StatusCode);
        Assert.Equal(Gift.Paid, (await Read<WebsiteGiftStatusDto>(await WebsiteStatus(guest, second.Id, secondKey), HttpStatusCode.OK)).Status);
        Assert.Equal(990_000L, (await owner.GetFromJsonAsync<GiftSummaryDto>(host + "/summary"))!.TotalReceived);
        Assert.Equal(1, await db.Set<GiftTransaction>().CountAsync(x => x.ProviderTransactionId == 105));

        var guests = await Import(db, owner, weddingId, "Nguyễn Văn An");
        var recipient = Assert.Single((await owner.GetFromJsonAsync<WebsiteGiftGuestOption[]>(host + "/website-guests?search=Nguy"))!);
        Assert.Equal(guests["Nguyễn Văn An"].Id, recipient.GuestId);
        var linked = await Read<GiftDto>(await owner.PutAsJsonAsync(host + $"/{second.Id}/website-guest",
            new LinkWebsiteGiftGuest(recipient.GuestId)), HttpStatusCode.OK);
        Assert.Equal(recipient.GuestId, linked.GuestId);
        Assert.Equal("Nguyễn Văn A", linked.GiverName);
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync($"/api/gifts/{guests["Nguyễn Văn An"].Token}/{second.Id}")).StatusCode);
        settings.UnpublishWebsite();
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await Send(guest, website + "/gifts", input, new string('d', 64))).StatusCode);
        Assert.Equal(Gift.Paid, (await Read<WebsiteGiftStatusDto>(await WebsiteStatus(guest, second.Id, secondKey), HttpStatusCode.OK)).Status);
    });

    private static async Task<HttpResponseMessage> WebsiteStatus(HttpClient guest, Guid giftId, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/public/website-gifts/{giftId}/status");
        request.Headers.Add("X-Gift-Status-Key", key);
        return await guest.SendAsync(request);
    }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GuestQrGiftIsPaidBySePayOnceAndTheBookReconciles() => WithApi(async (db, factory, owner, ownerId) =>
    {
        var w = await Wedding(db, ownerId, "gift-flow");
        var path = $"/api/weddings/{w}/gifts";
        var account = await Read<GiftBankAccountDto>(await owner.PostAsJsonAsync(path + "/accounts",
            new SaveGiftAccount("970422", "0000000001", "Nguyễn Tuấn Kiệt", "Nhà trai")), HttpStatusCode.Created);
        Assert.Equal(("MBBank", "NGUYEN TUAN KIET"), (account.BankName, account.AccountName));
        var guests = await Import(db, owner, w, "An", "Bình");
        using var guest = Client(factory);
        var an = "/api/gifts/" + guests["An"].Token;

        var page = (await guest.GetFromJsonAsync<GuestGiftPageDto>(an))!;
        Assert.Equal(("An", 1, 3), (page.RecipientName, page.Accounts.Count, page.SuggestedAmounts.Count));
        Assert.Equal(HttpStatusCode.BadRequest, (await guest.PostAsJsonAsync(an, new CreateGuestGift(500_000))).StatusCode); // no Idempotency-Key
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(guest, an, new CreateGuestGift(5_000), "k0")).StatusCode);
        var gift = await Read<GuestGiftDto>(await Send(guest, an, new CreateGuestGift(500_000, "Chúc hai bạn hạnh phúc"), "k1"), HttpStatusCode.Created);
        Assert.Matches("^MC[A-Z2-9]{8}$", gift.Code!);
        Assert.Equal(Gift.Pending, gift.Status);
        Assert.Contains($"970422-0000000001-compact2.png?amount=500000&addInfo={gift.Code}", gift.QrImageUrl);
        var replay = await Read<GuestGiftDto>(await Send(guest, an, new CreateGuestGift(500_000, "Chúc hai bạn hạnh phúc"), "k1"), HttpStatusCode.OK);
        Assert.Equal(gift.Id, replay.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(guest, an, new CreateGuestGift(600_000), "k1")).StatusCode);

        // SePay webhook (body copied from a real SePay Test mode delivery).
        using var sepay = Client(factory);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Webhook(sepay, 40532, gift.Code!, 500_000, "wrong")).StatusCode);
        var ok = await Webhook(sepay, 40532, gift.Code!, 500_000);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True(JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement.GetProperty("success").GetBoolean());
        var paid = (await guest.GetFromJsonAsync<GuestGiftDto>($"{an}/{gift.Id}"))!;
        Assert.Equal((Gift.Paid, 500_000L), (paid.Status, paid.Amount!.Value));
        Assert.Null(paid.QrImageUrl);
        Assert.Contains("Cảm ơn", paid.Notice);
        Assert.Equal(HttpStatusCode.OK, (await Webhook(sepay, 40532, gift.Code!, 500_000)).StatusCode); // SePay retry: stored once
        Assert.Equal(1, await db.Set<GiftTransaction>().CountAsync(x => x.ProviderTransactionId == 40532));

        // A second payment with the same code, a transfer without code and money going out.
        Assert.Equal(HttpStatusCode.OK, (await Webhook(sepay, 40533, gift.Code!, 500_000)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Webhook(sepay, 40534, null, 300_000, content: "chuc mung hanh phuc")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Webhook(sepay, 40535, null, 100_000, transferType: "out")).StatusCode);
        Assert.Equal(1, await db.Set<GiftTransaction>().CountAsync(x => x.ProviderTransactionId == 40535 && x.Status == GiftTransaction.Ignored));
        var review = (await owner.GetFromJsonAsync<List<GiftTransactionDto>>(path + "/transactions"))!;
        Assert.Equal(new[] { GiftTransaction.Duplicate, GiftTransaction.Unmatched }, review.Select(x => x.Status).OrderBy(x => x).ToArray());
        var unmatched = review.Single(x => x.Status == GiftTransaction.Unmatched);
        var assigned = await Read<GiftDto>(await owner.PostAsJsonAsync($"{path}/transactions/{unmatched.Id}/assign",
            new AssignGiftTransaction(GiverName: "Cô Lan")), HttpStatusCode.OK);
        Assert.Equal((Gift.Transfer, Gift.Paid, 300_000L), (assigned.Method, assigned.Status, assigned.AmountReceived!.Value));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync($"{path}/transactions/{review.Single(x => x.Status == GiftTransaction.Duplicate).Id}/dismiss", null)).StatusCode);
        Assert.Empty((await owner.GetFromJsonAsync<List<GiftTransactionDto>>(path + "/transactions"))!);

        // A guest id from another wedding (or Swagger's sample id) is refused, not a server error.
        await AssertProblem(HttpStatusCode.NotFound, "GUEST_NOT_FOUND", await Send(owner, path,
            new RecordGift(Gift.Cash, 1_000_000, Guid.Parse("3fa85f64-5717-4562-b3fc-2c963f66afa6"), "Bác Ba"), "bad-guest"));

        // Cash envelope (idempotent) and a guest who says "đã chuyển" but the couple confirms a different amount.
        var cash = await Read<GiftDto>(await Send(owner, path, new RecordGift(Gift.Cash, 1_000_000, GiverName: "Bác Ba"), "cash-1"), HttpStatusCode.Created);
        Assert.Equal(cash.Id, (await Read<GiftDto>(await Send(owner, path, new RecordGift(Gift.Cash, 1_000_000, GiverName: "Bác Ba"), "cash-1"), HttpStatusCode.Created)).Id);
        var binh = "/api/gifts/" + guests["Bình"].Token;
        var promise = await Read<GuestGiftDto>(await Send(guest, binh, new CreateGuestGift(200_000), "b1"), HttpStatusCode.Created);
        Assert.Equal(Gift.Claimed, (await Read<GuestGiftDto>(await guest.PostAsync($"{binh}/{promise.Id}/claim", null), HttpStatusCode.OK)).Status);
        var confirmed = await Read<GiftDto>(await owner.PostAsJsonAsync($"{path}/{promise.Id}/confirm", new ConfirmGift(300_000)), HttpStatusCode.OK);
        Assert.Equal((Gift.Manual, true), (confirmed.Confirmation, confirmed.AmountMismatch));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PostAsync($"{path}/{promise.Id}/cancel", null)).StatusCode);

        var summary = (await owner.GetFromJsonAsync<GiftSummaryDto>(path + "/summary"))!;
        Assert.Equal((2_100_000L, 4, 800_000L, 1_000_000L, 300_000L, 1, 0), (summary.TotalReceived, summary.ReceivedCount, summary.QrTotal,
            summary.CashTotal, summary.TransferTotal, summary.AmountMismatches, summary.NeedsReview));
        var ledger = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>(path + "?method=QR"))!;
        Assert.Equal(2, ledger.TotalCount);
        var export = await owner.GetAsync(path + "/export");
        Assert.Equal("application/octet-stream", export.Content.Headers.ContentType!.MediaType); // Swagger UI keeps the BOM of non-text files
        var csv = await export.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, csv[..3]); // Excel reads Vietnamese as UTF-8
        Assert.Contains("Bác Ba", Encoding.UTF8.GetString(csv[3..]));
        Assert.Equal(Gift.Paid, (await db.Set<Gift>().AsNoTracking().SingleAsync(x => x.Id == gift.Id)).Status);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task BankHubIpnPaysTheGiftOnceAndKeepsItsOwnIds() => WithApi(async (db, factory, owner, ownerId) =>
    {
        var w = await Wedding(db, ownerId, "gift-bankhub");
        var path = $"/api/weddings/{w}/gifts";
        await Read<GiftBankAccountDto>(await owner.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("970422", "0000000001", "Kiệt")), HttpStatusCode.Created);
        var guests = await Import(db, owner, w, "An");
        using var guest = Client(factory);
        var an = "/api/gifts/" + guests["An"].Token;
        var gift = await Read<GuestGiftDto>(await Send(guest, an, new CreateGuestGift(500_000), "bh1"), HttpStatusCode.Created);

        using var sepay = Client(factory);
        // The code of this couple's gift, paid into an account that is not theirs (another couple's Bank Hub account): not received,
        // and that account's movements are not kept.
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "40999", $"{gift.Code} mung cuoi", 500_000, account: "9999999999")).StatusCode);
        Assert.Equal(Gift.Pending, (await guest.GetFromJsonAsync<GuestGiftDto>($"{an}/{gift.Id}"))!.Status);
        Assert.False(await db.Set<GiftTransaction>().AnyAsync(x => x.Provider == GiftTransaction.SePayBankHub && x.ProviderTransactionId == 40999));
        Assert.Equal(HttpStatusCode.Unauthorized, (await BankHub(sepay, "40532", $"{gift.Code} mung cuoi", 500_000, key: "Apikey wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await BankHub(sepay, "40532", $"{gift.Code} mung cuoi", 500_000, key: null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await BankHub(sepay, "", $"{gift.Code} mung cuoi", 500_000)).StatusCode);
        // Same number as a SePay webhook id: Bank Hub ids are kept apart.
        Assert.Equal(HttpStatusCode.OK, (await Webhook(sepay, 40532, null, 100_000, content: "khong phai qua")).StatusCode);
        var ok = await BankHub(sepay, "40532", $"{gift.Code} mung cuoi", 500_000);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True(JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(Gift.Paid, (await guest.GetFromJsonAsync<GuestGiftDto>($"{an}/{gift.Id}"))!.Status);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "40532", $"{gift.Code} mung cuoi", 500_000, key: BankHubKey)).StatusCode); // retry, bare key
        Assert.Equal(1, await db.Set<GiftTransaction>().CountAsync(x => x.Provider == GiftTransaction.SePayBankHub && x.ProviderTransactionId == 40532));

        // The couple's own account: money without a gift code (salary, a friend paying back) and money going out are not kept.
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "b1293181-f086-11f0-b16e-52c7e9b4f41b", "chuyen tien", 300_000)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BankHub(sepay, "c0000000-0000-0000-0000-000000000001", "rut tien", 100_000, transferType: "debit")).StatusCode);
        var review = (await owner.GetFromJsonAsync<List<GiftTransactionDto>>(path + "/transactions"))!;
        Assert.Equal(new[] { GiftTransaction.Unmatched }, review.Select(x => x.Status).ToArray()); // only SePay's own webhook
        var gift2 = await Read<GuestGiftDto>(await Send(guest, an, new CreateGuestGift(200_000), "bh2"), HttpStatusCode.Created);
        var simulated = await Read<GiftWebhookResult>(await owner.PostAsJsonAsync(path + "/dev/simulate-bankhub",
            new SimulateSePayTransfer(200_000, gift2.Code + " mung cuoi")), HttpStatusCode.OK);
        Assert.Equal((GiftTransaction.Matched, true), (simulated.Status, simulated.Paid));
        Assert.Equal(2, await db.Set<GiftTransaction>().CountAsync(x => x.Provider == GiftTransaction.SePayBankHub));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CoupleLinksAnAccountThroughBankHubAndItBecomesAReceivingAccount() => WithApi(async (db, factory, owner, ownerId) =>
    {
        var w = await Wedding(db, ownerId, "gift-bankhub-link");
        var path = $"/api/weddings/{w}/gifts";
        Hub.Reset();
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "BANK_HUB_NOT_LINKED",
            await owner.PostAsync($"{path}/accounts/{Guid.NewGuid()}/bank-hub/unlink", null));

        // The company is created once; every link page is new.
        var link = await Read<BankHubLinkDto>(await owner.PostAsync(path + "/bank-hub/link", null), HttpStatusCode.OK);
        Assert.StartsWith("https://bankhub.sepay.vn/link/", link.HostedLinkUrl);
        await Read<BankHubLinkDto>(await owner.PostAsync(path + "/bank-hub/link", null), HttpStatusCode.OK);
        Assert.Equal(1, Hub.Companies);
        Assert.Equal("company-1", await db.Set<GiftBankHub>().Where(x => x.WeddingId == w).Select(x => x.CompanyXid).SingleAsync());

        // The couple finished in Bank Hub: the account becomes a receiving account confirmed by the bank.
        Hub.Linked = [new("acc-1", "970422", "MBBank", "0123456789", "NGUYEN VAN A", true), new("acc-x", null, "Unknown bank", "555", null, true)];
        var sync = await Read<BankHubSyncDto>(await owner.PostAsync(path + "/bank-hub/sync", null), HttpStatusCode.OK);
        var linked = Assert.Single(sync.Accounts);
        Assert.Equal(("MBBank", "0123456789", "NGUYEN VAN A", true), (linked.BankName, linked.AccountNumber, linked.AccountName, linked.BankHubLinked));
        Assert.Equal(["555"], sync.NotAdded);
        Assert.Single((await owner.GetFromJsonAsync<List<GiftBankAccountDto>>(path + "/accounts"))!, x => x.BankHubLinked);

        // Unlink page for that account, then SePay no longer lists it: it stays a receiving account, not auto-confirmed.
        await Read<BankHubLinkDto>(await owner.PostAsync($"{path}/accounts/{linked.Id}/bank-hub/unlink", null), HttpStatusCode.OK);
        Assert.Equal("acc-1", Hub.LastUnlink);
        Hub.Linked = [];
        var after = await Read<BankHubSyncDto>(await owner.PostAsync(path + "/bank-hub/sync", null), HttpStatusCode.OK);
        Assert.False(Assert.Single(after.Accounts).BankHubLinked);

        // Only the wedding owner links accounts.
        using var outsider = await SignIn(factory, "gift-bankhub-outsider");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsync(path + "/bank-hub/link", null)).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OnlyTheOwnerSeesMoneyAndAccountRulesHold() => WithApi(async (db, factory, owner, ownerId) =>
    {
        var w = await Wedding(db, ownerId, "gift-rules");
        var path = $"/api/weddings/{w}/gifts";
        var guests = await Import(db, owner, w, "An");
        using var guest = Client(factory);
        var an = "/api/gifts/" + guests["An"].Token;
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_ACCOUNT_NOT_SET", await Send(guest, an, new CreateGuestGift(200_000), "x"));
        await AssertProblem(HttpStatusCode.NotFound, "INVITATION_UNAVAILABLE", await guest.GetAsync("/api/gifts/" + new string('a', 64)));

        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_BANK_INVALID",
            await owner.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("123456", "0001", "A")));
        var groom = await Read<GiftBankAccountDto>(await owner.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("970422", "0000000001", "Kiệt", "Nhà trai")), HttpStatusCode.Created);
        await AssertProblem(HttpStatusCode.Conflict, "GIFT_ACCOUNT_EXISTS", await owner.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("970422", "0000000001", "Kiệt")));
        await Read<GiftBankAccountDto>(await owner.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("970436", "0123456789", "Hạnh", "Nhà gái")), HttpStatusCode.Created);
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_ACCOUNT_LIMIT", await owner.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("970407", "99999", "X")));
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(guest, an, new CreateGuestGift(200_000), "two-accounts")).StatusCode); // must choose
        var toGroom = await Read<GuestGiftDto>(await Send(guest, an, new CreateGuestGift(200_000, AccountId: groom.Id), "groom"), HttpStatusCode.Created);

        // Development helper: the same webhook body SePay sends, without a SePay account.
        var simulated = await Read<GiftWebhookResult>(await owner.PostAsJsonAsync(path + "/dev/simulate-sepay",
            new SimulateSePayTransfer(200_000, toGroom.Code + " mung cuoi", groom.Id)), HttpStatusCode.OK);
        Assert.Equal((GiftTransaction.Matched, true), (simulated.Status, simulated.Paid));

        // Money stays with the wedding owner: co-hosts cannot be given gift permissions, and others get 403.
        using var viewer = await SignIn(factory, "gift-viewer"); using var outsider = await SignIn(factory, "gift-outsider");
        var viewerEmail = (await viewer.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Email;
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"/api/weddings/{w}/co-host-invitations",
            new CreateCoHostInvitationInput(viewerEmail, [new("GIFT_VIEW", [], true)]))).StatusCode);
        await CoHostPermissionTests.AddCoHostAsync(owner, viewer, w, "RSVP_VIEW");
        foreach (var client in new[] { viewer, outsider })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path + "/summary")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("970422", "1", "X"))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"{path}/accounts/{groom.Id}")).StatusCode);
        Assert.Equal(Gift.Paid, (await db.Set<Gift>().AsNoTracking().SingleAsync(x => x.Id == toGroom.Id)).Status); // gift kept
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PresentsAndCashAreRecordedAtTheWeddingByTheOwnerOrAGiftRecorder() => WithApi(async (db, factory, owner, ownerId) =>
    {
        var w = await Wedding(db, ownerId, "gift-items");
        var path = $"/api/weddings/{w}/gifts";

        // A present handed over at the wedding is received when recorded; it has no amount.
        var present = await Read<GiftDto>(await Send(owner, path, new RecordGift(Gift.Item, GiverName: "Cô Lan",
            ItemName: "Nồi chiên không dầu", Quantity: 1, EstimatedValue: 1_500_000), "item-1"), HttpStatusCode.Created);
        Assert.Equal((Gift.Item, Gift.Paid, (long?)null, "Nồi chiên không dầu", (int?)1, (long?)1_500_000),
            (present.Method, present.Status, present.AmountReceived, present.ItemName, present.ItemQuantity, present.ItemValue));
        Assert.Equal(present.Id, (await Read<GiftDto>(await Send(owner, path, new RecordGift(Gift.Item, GiverName: "Cô Lan",
            ItemName: "Nồi chiên không dầu", Quantity: 1, EstimatedValue: 1_500_000), "item-1"), HttpStatusCode.Created)).Id);
        foreach (var invalid in new[]
                 {
                     new RecordGift(Gift.Item, 500_000, GiverName: "A", ItemName: "Bộ ấm chén"), // a present has no amount
                     new RecordGift(Gift.Item, GiverName: "A"),                                  // name required
                     new RecordGift(Gift.Cash, 500_000, GiverName: "A", ItemName: "x"),         // item fields only for ITEM
                     new RecordGift(Gift.Item, GiverName: "A", ItemName: "Ly", Quantity: 0)
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(owner, path, invalid, Guid.NewGuid().ToString())).StatusCode);
        await Read<GiftDto>(await Send(owner, path, new RecordGift(Gift.Cash, 1_000_000, GiverName: "Bác Ba"), "cash-1"), HttpStatusCode.Created);

        // Presents are listed and exported, never added to money totals.
        var summary = (await owner.GetFromJsonAsync<GiftSummaryDto>(path + "/summary"))!;
        Assert.Equal((1_000_000L, 2, 1, 1), (summary.TotalReceived, summary.ReceivedCount, summary.ItemCount, summary.ItemQuantity));
        Assert.Equal(present.Id, (await owner.GetFromJsonAsync<PagedResult<GiftDto>>(path + "?method=ITEM"))!.Items.Single().Id);
        Assert.Single((await owner.GetFromJsonAsync<PagedResult<GiftDto>>(path + "?search=nồi chiên"))!.Items);
        Assert.Contains("Nồi chiên không dầu", Encoding.UTF8.GetString((await (await owner.GetAsync(path + "/export")).Content.ReadAsByteArrayAsync())[3..]));

        // A co-host with GIFT_RECORD (wedding-wide only) records sealed envelopes and presents at the reception, sees no totals.
        using var desk = await SignIn(factory, "gift-desk");
        var deskEmail = (await desk.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Email;
        var guests = await Import(db, owner, w, "Lan");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync($"/api/weddings/{w}/co-host-invitations",
            new CreateCoHostInvitationInput(deskEmail, [new("GIFT_RECORD", [GuestGroupKind.RELATIVES], false)]))).StatusCode);
        await CoHostPermissionTests.AddCoHostAsync(owner, desk, w, "GIFT_RECORD");
        var deskPresent = await Read<GiftDto>(await Send(desk, path, new RecordGift(Gift.Item, GiverName: "Nhóm bạn đại học", ItemName: "Tranh cưới"), "desk-2"),
            HttpStatusCode.Created);
        Assert.Equal(Gift.Paid, deskPresent.Status);
        // The desk writes down no money: no amount on an envelope, no value on a present, no transfers (they come through the
        // invitation's gift code), the owner on the desk screen included.
        foreach (var (who, money, key) in new[]
                 {
                     (desk, new RecordGift(Gift.Cash, 500_000, guests["Lan"].Id), "desk-1"),
                     (desk, new RecordGift(Gift.Transfer, 250_000, GiverName: "Anh Tín"), "desk-3"),
                     (owner, new RecordGift(Gift.Transfer, 400_000, GiverName: "Chị Mai", FromDesk: true), "owner-desk-1"),
                     (owner, new RecordGift(Gift.Cash, 400_000, GiverName: "Chị Mai", FromDesk: true), "owner-desk-2"),
                     (desk, new RecordGift(Gift.Item, GiverName: "Anh Tín", ItemName: "Bộ ly", EstimatedValue: 800_000), "desk-4")
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(who, path, money, key)).StatusCode);
        // Recorded in the gift book (not the desk), the owner's transfer is money already seen in the bank app.
        var seen = await Read<GiftDto>(await Send(owner, path, new RecordGift(Gift.Transfer, 600_000, GiverName: "Anh Quang"), "owner-book-1"),
            HttpStatusCode.Created);
        Assert.Equal(Gift.Paid, seen.Status);
        // The gift book can keep a photo of the transfer screen with it; one photo, one gift.
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadProof(owner, path + "/proofs", Encoding.UTF8.GetBytes("not an image"))).StatusCode);
        var proof = await Read<GiftProofDto>(await UploadProof(owner, path + "/proofs", Png), HttpStatusCode.Created);
        var withPhoto = await Read<GiftDto>(await Send(owner, path, new RecordGift(Gift.Transfer, 300_000, GiverName: "Anh Tú", ProofId: proof.Id),
            "owner-book-2"), HttpStatusCode.Created);
        Assert.Equal((Gift.Paid, true), (withPhoto.Status, withPhoto.HasProof));
        Assert.Equal("image/png", (await owner.GetAsync($"{path}/{withPhoto.Id}/proof")).Content.Headers.ContentType!.MediaType);
        await AssertProblem(HttpStatusCode.NotFound, "GIFT_PROOF_NOT_FOUND", await Send(owner, path,
            new RecordGift(Gift.Transfer, 200_000, GiverName: "Lại ảnh cũ", ProofId: proof.Id), "owner-book-3"));
        // A sealed envelope in the gift box: only who gave it, here Lan's companion; the couple counts the money later.
        var hoa = new InvitationSlot { Id = Guid.NewGuid(), InvitationId = guests["Lan"].Id, Position = 99, FullName = "Chị Hoa", Role = "COMPANION" };
        db.Add(hoa); await db.SaveChangesAsync();
        var sealedEnvelope = await Read<GiftDto>(await Send(desk, path, new RecordGift(Gift.Cash, GuestId: guests["Lan"].Id,
            ParticipantId: hoa.Id), "desk-5"), HttpStatusCode.Created);
        Assert.Equal(("Chị Hoa", (Guid?)hoa.Id, guests["Lan"].Id, Gift.Claimed, (long?)null),
            (sealedEnvelope.GiverName, sealedEnvelope.ParticipantId, sealedEnvelope.GuestId!.Value, sealedEnvelope.Status, sealedEnvelope.AmountReceived));
        await AssertProblem(HttpStatusCode.NotFound, "PARTICIPANT_NOT_FOUND", await Send(desk, path,
            new RecordGift(Gift.Cash, GuestId: guests["Lan"].Id, ParticipantId: Guid.NewGuid()), "desk-6"));
        Assert.Equal(1, (await owner.GetFromJsonAsync<GiftSummaryDto>(path + "/summary"))!.EnvelopesToCount);
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_AMOUNT_REQUIRED",
            await owner.PostAsJsonAsync($"{path}/{sealedEnvelope.Id}/confirm", new ConfirmGift()));
        Assert.Equal(HttpStatusCode.Forbidden, (await desk.PostAsJsonAsync($"{path}/{sealedEnvelope.Id}/confirm", new ConfirmGift(700_000))).StatusCode);
        var counted = await Read<GiftDto>(await owner.PostAsJsonAsync($"{path}/{sealedEnvelope.Id}/confirm", new ConfirmGift(700_000)), HttpStatusCode.OK);
        Assert.Equal((Gift.Paid, (long?)700_000), (counted.Status, counted.AmountReceived));

        var reception = (await desk.GetFromJsonAsync<List<GiftDto>>(path + "/reception"))!;
        Assert.Equal(5, reception.Count); // owner: present + cash + transfer with a photo; desk: present + sealed envelope
        Assert.DoesNotContain(reception, g => g.Id == seen.Id); // the gift book's own transfers are not desk records
        Assert.All(reception, g => Assert.True(g.Method is Gift.Cash or Gift.Item || g.HasProof || g.ClaimedAt is not null));
        Assert.All(reception, g => Assert.Null(g.Message)); // wishes stay with the couple
        Assert.Contains(reception, g => g.ItemName == "Nồi chiên không dầu");
        Assert.Contains(1_000_000L, (await owner.GetFromJsonAsync<List<GiftDto>>(path + "/reception"))!.Select(g => g.AmountReceived ?? 0));
        foreach (var hidden in new[] { path, path + "/summary", path + "/export", path + "/transactions" })
            Assert.Equal(HttpStatusCode.Forbidden, (await desk.GetAsync(hidden)).StatusCode);
        var deskId = (await desk.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        Assert.Equal(deskId, (await db.Set<Gift>().AsNoTracking().SingleAsync(x => x.Id == deskPresent.Id)).RecordedBy);

        // Without GIFT_RECORD a co-host records nothing.
        using var helper = await SignIn(factory, "gift-helper");
        await CoHostPermissionTests.AddCoHostAsync(owner, helper, w, "RSVP_VIEW");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(helper, path, new RecordGift(Gift.Cash, 500_000, GiverName: "Y"), "h-1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await helper.GetAsync(path + "/reception")).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GuestSendsTheBankReceiptAndTheCoupleChecksItBeforeConfirming() => WithApi(async (db, factory, owner, ownerId) =>
    {
        var w = await Wedding(db, ownerId, "gift-receipt");
        var path = $"/api/weddings/{w}/gifts";
        await Read<GiftBankAccountDto>(await owner.PostAsJsonAsync(path + "/accounts", new SaveGiftAccount("970422", "0000000001", "Kiệt")), HttpStatusCode.Created);
        var guests = await Import(db, owner, w, "An", "Bình");
        using var guest = Client(factory);
        var an = "/api/gifts/" + guests["An"].Token;
        var gift = await Read<GuestGiftDto>(await Send(guest, an, new CreateGuestGift(500_000), "r1"), HttpStatusCode.Created);

        var sent = await Read<GuestGiftDto>(await UploadProof(guest, $"{an}/{gift.Id}/proof", Png), HttpStatusCode.OK);
        Assert.Equal(Gift.Claimed, sent.Status);
        await AssertProblem(HttpStatusCode.Conflict, "GIFT_PROOF_EXISTS", await UploadProof(guest, $"{an}/{gift.Id}/proof", Png));
        Assert.Equal(HttpStatusCode.NotFound, (await UploadProof(guest, $"/api/gifts/{guests["Bình"].Token}/{gift.Id}/proof", Png)).StatusCode); // not Bình's gift

        var listed = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>(path))!.Items.Single();
        Assert.Equal((Gift.Claimed, true), (listed.Status, listed.HasProof));
        Assert.Equal(Png, await (await owner.GetAsync($"{path}/{gift.Id}/proof")).Content.ReadAsByteArrayAsync());

        // Receipts sent online are for the couple: a reception co-host neither lists the QR gift nor opens its receipt.
        using var desk = await SignIn(factory, "receipt-desk");
        await CoHostPermissionTests.AddCoHostAsync(owner, desk, w, "GIFT_RECORD");
        Assert.Empty((await desk.GetFromJsonAsync<List<GiftDto>>(path + "/reception"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await desk.GetAsync($"{path}/{gift.Id}/proof")).StatusCode);
        var envelope = await Read<GiftDto>(await Send(desk, path, new RecordGift(Gift.Cash, GiverName: "Chị Mai"), "d1"), HttpStatusCode.Created);
        using var otherDesk = await SignIn(factory, "receipt-desk-2");
        await CoHostPermissionTests.AddCoHostAsync(owner, otherDesk, w, "GIFT_RECORD");
        Assert.Equal(envelope.Id, Assert.Single((await otherDesk.GetFromJsonAsync<List<GiftDto>>(path + "/reception"))!).Id);
        Assert.Equal(Gift.Paid, (await Read<GiftDto>(await owner.PostAsJsonAsync($"{path}/{gift.Id}/confirm", new ConfirmGift()), HttpStatusCode.OK)).Status);
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_CLOSED", await UploadProof(guest, $"{an}/{gift.Id}/proof", Png)); // money confirmed
        var stored = await db.Set<GiftProof>().AsNoTracking().SingleAsync(x => x.GuestId == guests["An"].Id);
        Assert.Matches(@"^[0-9a-f]{48}\.png$", stored.StorageKey); // the database keeps the key, the image is in private storage
        Assert.Equal(Png.Length, stored.Size);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GuestDeclaresAPresentAndTheCoupleOrTheDeskReceivesIt() => WithApi(async (db, factory, owner, ownerId) =>
    {
        // No receiving account needed: a present does not go through the bank.
        var w = await Wedding(db, ownerId, "gift-declared");
        var path = $"/api/weddings/{w}/gifts";
        var guests = await Import(db, owner, w, "An", "Bình");
        using var guest = Client(factory);
        var an = "/api/gifts/" + guests["An"].Token;

        var blanket = await Read<GuestGiftDto>(await Send(guest, an + "/items",
            new DeclareGuestItem(" Bộ chăn ga ", 2, "Chúc hai bạn hạnh phúc", true, "Gửi Grab ngày 10/11"), "i1"), HttpStatusCode.Created);
        Assert.Equal((Gift.Item, Gift.Pending, "Bộ chăn ga", (int?)2, "Gửi Grab ngày 10/11", (long?)null, (string?)null, (string?)null),
            (blanket.Method, blanket.Status, blanket.ItemName, blanket.ItemQuantity, blanket.Note, blanket.Amount, blanket.Code, blanket.QrImageUrl));
        // Same key, same present: replayed; same key, another present: refused.
        var replay = await Send(guest, an + "/items", new DeclareGuestItem("Bộ chăn ga", 2, "Chúc hai bạn hạnh phúc", true, "Gửi Grab ngày 10/11"), "i1");
        Assert.Equal((HttpStatusCode.OK, blanket.Id), (replay.StatusCode, (await Read<GuestGiftDto>(replay, HttpStatusCode.OK)).Id));
        await AssertProblem(HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED", await Send(guest, an + "/items", new DeclareGuestItem("Nồi cơm"), "i1"));
        foreach (var invalid in new[] { new DeclareGuestItem(" "), new DeclareGuestItem("Ly", 0), new DeclareGuestItem("Ly", Note: new string('x', 201)) })
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(guest, an + "/items", invalid, Guid.NewGuid().ToString())).StatusCode);
        using (var noKey = new HttpRequestMessage(HttpMethod.Post, an + "/items") { Content = JsonContent.Create(new DeclareGuestItem("Ly")) })
            Assert.Equal(HttpStatusCode.BadRequest, (await guest.SendAsync(noKey)).StatusCode);

        // The couple hears about it; the guest sees it next to their transfer codes and cannot say "đã chuyển" for it.
        var notice = await db.Notifications.AsNoTracking().SingleAsync(x => x.WeddingId == w && x.NotificationType == "GIFT_ITEM_DECLARED");
        Assert.Equal(ownerId, notice.RecipientUserId);
        Assert.Equal("Bộ chăn ga", JsonDocument.Parse(notice.Content).RootElement.GetProperty("itemName").GetString());
        Assert.Equal(blanket.Id, Assert.Single((await guest.GetFromJsonAsync<GuestGiftPageDto>(an))!.MyGifts).Id);
        await AssertProblem(HttpStatusCode.NotFound, "GIFT_NOT_FOUND", await guest.PostAsync($"{an}/{blanket.Id}/claim", null));

        // In the gift book it waits for the couple, outside the received totals.
        var listed = (await owner.GetFromJsonAsync<PagedResult<GiftDto>>(path))!.Items.Single();
        Assert.Equal((Gift.Pending, true, "Gửi Grab ngày 10/11"), (listed.Status, listed.DeclaredByGuest, listed.Note));
        var summary = (await owner.GetFromJsonAsync<GiftSummaryDto>(path + "/summary"))!;
        Assert.Equal((0, 0, 1), (summary.ReceivedCount, summary.ItemCount, summary.Waiting));

        // The guest may withdraw a waiting present (twice is harmless); nobody else may.
        var pot = await Read<GuestGiftDto>(await Send(guest, an + "/items", new DeclareGuestItem("Nồi cơm điện"), "i2"), HttpStatusCode.Created);
        await AssertProblem(HttpStatusCode.NotFound, "GIFT_NOT_FOUND", await guest.PostAsync($"/api/gifts/{guests["Bình"].Token}/{pot.Id}/cancel", null));
        Assert.Equal(Gift.Cancelled, (await Read<GuestGiftDto>(await guest.PostAsync($"{an}/{pot.Id}/cancel", null), HttpStatusCode.OK)).Status);
        Assert.Equal(Gift.Cancelled, (await Read<GuestGiftDto>(await guest.PostAsync($"{an}/{pot.Id}/cancel", null), HttpStatusCode.OK)).Status);

        // At the reception desk the waiting present shows up for An; a co-host marks it received, no confirmation needed.
        using var desk = await SignIn(factory, "declared-desk");
        await CoHostPermissionTests.AddCoHostAsync(owner, desk, w, "GIFT_RECORD");
        var atDesk = Assert.Single((await desk.GetFromJsonAsync<List<GiftDto>>(path + "/reception"))!); // the withdrawn one is not there
        Assert.Equal((blanket.Id, guests["An"].Id, Gift.Pending, true, (string?)null),
            (atDesk.Id, atDesk.GuestId!.Value, atDesk.Status, atDesk.DeclaredByGuest, atDesk.Message));
        var received = await Read<GiftDto>(await desk.PostAsync($"{path}/{blanket.Id}/receive", null), HttpStatusCode.OK);
        Assert.Equal((Gift.Paid, (string?)null), (received.Status, received.Message));
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_CLOSED", await desk.PostAsync($"{path}/{blanket.Id}/receive", null)); // second desk
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_CLOSED", await guest.PostAsync($"{an}/{blanket.Id}/cancel", null));
        var deskId = (await desk.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        Assert.Equal(deskId, (await db.Set<Gift>().AsNoTracking().SingleAsync(x => x.Id == blanket.Id)).RecordedBy);
        Assert.Equal(Gift.Paid, (await guest.GetFromJsonAsync<GuestGiftDto>($"{an}/{blanket.Id}"))!.Status);
        summary = (await owner.GetFromJsonAsync<GiftSummaryDto>(path + "/summary"))!;
        Assert.Equal((0L, 1, 2), (summary.TotalReceived, summary.ItemCount, summary.ItemQuantity));
        // Only declared presents are received this way; a desk without GIFT_RECORD receives nothing.
        var envelope = await Read<GiftDto>(await Send(desk, path, new RecordGift(Gift.Cash, GiverName: "Chị Mai"), "d1"), HttpStatusCode.Created);
        await AssertProblem(HttpStatusCode.NotFound, "GIFT_NOT_FOUND", await desk.PostAsync($"{path}/{envelope.Id}/receive", null));
        using var helper = await SignIn(factory, "declared-helper");
        await CoHostPermissionTests.AddCoHostAsync(owner, helper, w, "RSVP_VIEW");
        var vase = await Read<GuestGiftDto>(await Send(guest, an + "/items", new DeclareGuestItem("Bình hoa"), "i3"), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Forbidden, (await helper.PostAsync($"{path}/{vase.Id}/receive", null)).StatusCode);

        // A present sent ahead: the couple confirms it in the gift book, without any amount.
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_ITEM_NO_AMOUNT",
            await owner.PostAsJsonAsync($"{path}/{vase.Id}/confirm", new ConfirmGift(500_000)));
        var confirmed = await Read<GiftDto>(await owner.PostAsJsonAsync($"{path}/{vase.Id}/confirm", new ConfirmGift()), HttpStatusCode.OK);
        Assert.Equal((Gift.Paid, (long?)null), (confirmed.Status, confirmed.AmountReceived));

        // At most 20 waiting presents per guest (seeded directly: the guest API is rate-limited).
        for (var i = 0; i < Gift.MaxDeclaredPerGuest; i++)
            db.Add(Gift.DeclaredItem(w, guests["An"].Id, "An", $"Món {i}", 1, null, false, null, $"G:seed-{i}", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "GIFT_ITEM_LIMIT", await Send(guest, an + "/items", new DeclareGuestItem("Thêm nữa"), "bulk-x"));
    });

    // ---------------- helpers ----------------

    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];

    private static async Task<HttpResponseMessage> UploadProof(HttpClient client, string url, byte[] content)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "image", "receipt.png");
        return await client.PostAsync(url, form);
    }

    private static async Task<HttpResponseMessage> Webhook(HttpClient sepay, long id, string? code, long amount, string key = WebhookKey,
        string? content = null, string transferType = "in")
    {
        var body = JsonSerializer.Serialize(new
        {
            gateway = "MBBank", transactionDate = "2026-10-22 12:24:06", accountNumber = "0000000001", subAccount = "", code,
            content = content ?? $"{code} mung cuoi", transferType, description = content ?? $"{code} mung cuoi", transferAmount = amount,
            referenceCode = "SBAB9851BD8274", accumulated = 0, id
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/sepay") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Authorization", "Apikey " + key);
        return await sepay.SendAsync(request);
    }

    private static readonly FakeBankHub Hub = new();

    private sealed class FakeBankHub : IBankHubClient
    {
        public int Companies;
        public string? LastUnlink;
        public IReadOnlyList<BankHubAccount> Linked = [];
        public bool Configured => true;
        public void Reset() { Companies = 0; LastUnlink = null; Linked = []; }
        public Task<string> CreateCompanyAsync(string fullName, CancellationToken ct) => Task.FromResult($"company-{++Companies}");
        public Task<BankHubLinkDto> CreateLinkAsync(string companyXid, BankHubPurpose purpose, string? bankAccountXid, CancellationToken ct)
        {
            if (purpose == BankHubPurpose.Unlink) LastUnlink = bankAccountXid;
            return Task.FromResult(new BankHubLinkDto($"https://bankhub.sepay.vn/link/{Guid.NewGuid()}", "2026-10-29 20:00:00"));
        }
        public Task<IReadOnlyList<BankHubAccount>> AccountsAsync(string companyXid, CancellationToken ct) => Task.FromResult(Linked);
    }

    private static async Task<HttpResponseMessage> BankHub(HttpClient sepay, string transactionId, string content, long amount,
        string? key = "Apikey " + BankHubKey, string transferType = "credit", string account = "0000000001",
        string gateway = "MBBank", DateTimeOffset? at = null)
    {
        var body = JsonSerializer.Serialize(new
        {
            gateway, transaction_date = (at ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd HH:mm:ss"),
            account_number = account, bank_account_xid = "587eabfb-f086-11f0",
            va = (string?)null, payment_code = (string?)null, content, transfer_type = transferType, amount, reference_code = "FT26302123",
            accumulated = 0, transaction_id = transactionId
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/sepay-bankhub") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (key is not null) request.Headers.TryAddWithoutValidation("Authorization", key);
        return await sepay.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> Send<T>(HttpClient client, string url, T body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<Guid> Wedding(InviteMeDbContext db, Guid ownerId, string slug)
    {
        var wedding = Domain.Weddings.Wedding.Create(ownerId, "Tuấn & Hạnh", slug, 100);
        db.Weddings.Add(wedding); await db.SaveChangesAsync(); return wedding.Id;
    }

    private static async Task<Dictionary<string, (Guid Id, string Token)>> Import(InviteMeDbContext db, HttpClient owner, Guid weddingId, params string[] names)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/guest-planning/imports")
        { Content = JsonContent.Create(new PlanningImport(names.Select((n, i) => new PlanningRow(i + 2, n)).ToArray())) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var ids = (await Read<PlanningImportResult>(await owner.SendCheckedImportAsync(request), HttpStatusCode.Created)).Items.Select(x => x.GuestId).ToList();
        return await db.Set<ReceptionInvitation>().AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.RecipientName, x => (x.Id, x.InvitationToken!));
    }

    private static Task WithApi(Func<InviteMeDbContext, WebApplicationFactory<Program>, HttpClient, Guid, Task> test) =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            db.Add(BankDirectoryCache.Create("""[{"bin":"970422","name":"MBBank"},{"bin":"970436","name":"Vietcombank"},{"bin":"970407","name":"Techcombank"}]""", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            await using var baseFactory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
            await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                foreach (var registration in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                    (x.ImplementationType == typeof(InviteMe.Infrastructure.Rsvps.RsvpReminderWorker) ||
                     x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker) ||
                     x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.ThankYouDeliveryWorker))).ToArray())
                    services.Remove(registration);
                services.RemoveAll<GiftWebhookOptions>();
                services.AddSingleton(new GiftWebhookOptions(WebhookKey));
                services.RemoveAll<BankHubWebhookOptions>();
                services.AddSingleton(new BankHubWebhookOptions(BankHubKey));
                services.RemoveAll<IBankHubClient>();
                services.AddSingleton<IBankHubClient>(Hub);
            }));
            using var owner = await SignIn(factory, "gift-owner");
            var ownerId = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
            await test(db, factory, owner, ownerId);
        });

    private static HttpClient Client(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });

    private static async Task<HttpClient> SignIn(WebApplicationFactory<Program> factory, string name)
    {
        var c = Client(factory);
        await Read<AccountDto>(await c.PostAsJsonAsync("/api/auth/register", new RegisterAccount(name + "@example.test", Password, name)), HttpStatusCode.Created);
        var token = await Read<TokenDto>(await c.PostAsJsonAsync("/api/auth/login", new LoginAccount(name + "@example.test", Password)), HttpStatusCode.OK);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken); return c;
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static async Task AssertProblem(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode}: {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }
}

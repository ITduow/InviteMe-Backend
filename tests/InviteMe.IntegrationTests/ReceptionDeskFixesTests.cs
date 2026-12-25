using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

// Mistakes that cost the couple something on the wedding day: lost or misnumbered envelopes, presents that cannot be
// corrected, guests the gift desk cannot find, and walk-ins locked out by one early check-in.
public sealed class ReceptionDeskFixesTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ReusedKeyNeverSwallowsTheNextGuestsEnvelope() => WithReception(async (db, owner, staff, _, wedding, root) =>
    {
        foreach (var gifts in new[] { root + "/gifts", $"/api/weddings/{wedding.Id}/gifts" })
        {
            var key = Guid.NewGuid().ToString();
            var first = await Json(await Send(staff, gifts, new RecordGift(Gift.Cash, GiverName: "Cô Lan", FromDesk: true), key));
            var retry = await Json(await Send(staff, gifts, new RecordGift(Gift.Cash, GiverName: " Cô Lan ", FromDesk: true), key));
            Assert.Equal(first.GetProperty("id").GetGuid(), retry.GetProperty("id").GetGuid());
            await Rejected(await Send(staff, gifts, new RecordGift(Gift.Cash, GiverName: "Chú Bảy", FromDesk: true), key),
                HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED");
            var guest = await Guest(owner, root, "Khách " + Guid.NewGuid().ToString("N")[..6]);
            await Rejected(await Send(staff, gifts, new RecordGift(Gift.Cash, GuestId: guest.Id, FromDesk: true), key),
                HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED");
        }
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task EnvelopeNumbersAreGivenOnceAndNeverMove() => WithReception(async (db, owner, staff, _, wedding, root) =>
    {
        var gifts = root + "/gifts";
        async Task<JsonElement> Record(HttpClient who, string name) =>
            await Json(await Send(who, gifts, new RecordGift(Gift.Cash, GiverName: name), Guid.NewGuid().ToString()));

        // Two desks write at the same moment: every envelope still has its own number.
        var together = await Task.WhenAll(Record(owner, "A"), Record(staff, "B"), Record(owner, "C"), Record(staff, "D"));
        Assert.Equal([1, 2, 3, 4], together.Select(Number).Order());

        // Cancelling #2 leaves the numbers already written on paper alone and #2 is not handed out again.
        var second = together.Single(g => Number(g) == 2).GetProperty("id").GetGuid();
        Assert.True((await owner.PostAsync($"/api/weddings/{wedding.Id}/gifts/{second}/cancel", null)).IsSuccessStatusCode);
        Assert.Equal(5, Number(await Record(staff, "E")));
        var listed = (await staff.GetFromJsonAsync<List<JsonElement>>(gifts + "/reception"))!;
        Assert.Equal([1, 2, 3, 4, 5], listed.Select(Number).Order());
        foreach (var gift in together)
            Assert.Equal(Number(gift), Number(listed.Single(x => x.GetProperty("id").GetGuid() == gift.GetProperty("id").GetGuid())));

        // Each reception has its own gift box and starts at 1; money typed into the gift book takes no desk number.
        var other = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 10 }));
        var elsewhere = await Json(await Send(owner, $"/api/weddings/{wedding.Id}/receptions/{other.Id}/gifts", new RecordGift(Gift.Cash, GiverName: "F"), "other-1"));
        Assert.Equal(1, Number(elsewhere));
        var book = await Json(await Send(owner, $"/api/weddings/{wedding.Id}/gifts", new RecordGift(Gift.Cash, 500_000, GiverName: "G"), "book-1"));
        Assert.Equal(JsonValueKind.Null, book.GetProperty("deskNumber").ValueKind);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WronglyRecordedPresentCanBeCancelledByTheCoupleOnly() => WithReception(async (db, owner, staff, stranger, wedding, root) =>
    {
        var book = $"/api/weddings/{wedding.Id}/gifts";
        var present = (await Json(await Send(staff, root + "/gifts", new RecordGift(Gift.Item, GiverName: "Cô Lan", ItemName: "Bộ ấm trà"), "item-1"))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsync($"{book}/{present}/cancel", null)).StatusCode);
        Assert.False((await stranger.PostAsync($"{book}/{present}/cancel", null)).IsSuccessStatusCode);
        var cancelled = await Read<GiftDto>(await owner.PostAsync($"{book}/{present}/cancel", null));
        Assert.Equal((Gift.Cancelled, (DateTimeOffset?)null), (cancelled.Status, cancelled.PaidAt));
        Assert.Equal(0, (await owner.GetFromJsonAsync<GiftSummaryDto>(book + "/summary"))!.ItemCount);
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.EntityId == present && a.Action == "GIFT_CANCELLED"));

        // A present the guest declared goes back to waiting: it may still be handed over.
        var guest = await Guest(owner, root, "Phạm Minh Đức");
        using var anon = new HttpRequestMessage(HttpMethod.Post, "/api/gifts/" + guest.InvitationPath!.Split('/').Last() + "/items")
        { Content = JsonContent.Create(new DeclareGuestItem("Tranh cưới")) };
        anon.Headers.Add("Idempotency-Key", "declare-1");
        var declared = await Read<GuestGiftDto>(await owner.SendAsync(anon));
        await Read<GiftDto>(await staff.PostAsync($"{root}/gifts/{declared.Id}/receive", null));
        var waiting = await Read<GiftDto>(await owner.PostAsync($"{book}/{declared.Id}/cancel", null));
        Assert.Equal((Gift.Pending, (DateTimeOffset?)null), (waiting.Status, waiting.PaidAt));
        Assert.Equal(Gift.Paid, (await Read<GiftDto>(await staff.PostAsync($"{root}/gifts/{declared.Id}/receive", null))).Status);

        // Money that was counted still cannot be cancelled.
        var money = await Read<GiftDto>(await Send(owner, book, new RecordGift(Gift.Cash, 500_000, GiverName: "Bác Ba"), "cash-1"));
        await Rejected(await owner.PostAsync($"{book}/{money.Id}/cancel", null), HttpStatusCode.UnprocessableEntity, "GIFT_ALREADY_PAID");
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GiftDeskFindsGuestsWithoutAccentsOrByPhone() => WithReception(async (db, owner, staff, stranger, wedding, root) =>
    {
        var duc = await Guest(owner, root, "Phạm Minh Đức", "0901234567");
        await Guest(owner, root, "Trần Thị Hoa", "0912888999");
        foreach (var gifts in new[] { root + "/gifts/guests/search?q=" })
        {
            async Task<string[]> Find(string q) => (await staff.GetFromJsonAsync<List<GiftDeskGuestSearchDto>>(gifts + Uri.EscapeDataString(q)))!
                .Select(x => x.RecipientName).ToArray();
            foreach (var q in new[] { "minh duc", "MINH  ĐỨC", "Đức", "4567", "0901 234 567" }) Assert.Equal(["Phạm Minh Đức"], await Find(q));
            Assert.Equal(["Trần Thị Hoa"], await Find("tran thi"));
            Assert.Empty(await Find("567")); // too short to be a phone number
            Assert.Empty(await Find("không có ai"));
            var body = await staff.GetStringAsync(gifts + "4567");
            Assert.DoesNotContain("0901234567", body);
            Assert.Contains(duc.Id.ToString(), body);
            Assert.False((await stranger.GetAsync(gifts + "duc")).IsSuccessStatusCode);
        }
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task EarlyCheckInDoesNotLockWalkInsOut() => WithReception(async (db, owner, _, _, wedding, root) =>
    {
        var settings = root + "/rsvp-settings";
        async Task CheckInEarly(string at)
        {
            var guest = await Guest(owner, at, "Khách Đến Sớm");
            var place = await db.Set<Domain.Guests.Guest>().Where(p => p.ReceptionInvitationId == guest.Id).Select(p => p.Id).SingleAsync();
            await Read<CheckInResultDto>(await owner.PostAsJsonAsync(at + "/guest-planning/check-ins", new CheckInGuests(null, guest.Id, [place])));
        }
        var optional = await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(settings, new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, false)));
        await CheckInEarly(root);

        // Starting the reception can still open walk-ins; the RSVP rule every desk follows stays locked.
        var rec = (await owner.GetFromJsonAsync<List<ReceptionDto>>($"/api/weddings/{wedding.Id}/receptions"))!.Single(r => root.EndsWith(r.Id.ToString()));
        await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/start-reception", new StartReception(rec.Version, EnableWalkIns: true)));
        var now = (await owner.GetFromJsonAsync<RsvpSettingsDto>(settings))!;
        Assert.Equal((true, WeddingRsvpSettings.CheckInOptional), (now.AllowWalkIns, now.RsvpCheckInPolicy));
        await Rejected(await owner.PutAsJsonAsync(settings, new SaveRsvpSettings(now.Version, 0, WeddingRsvpSettings.CheckInRequired, true)),
            HttpStatusCode.UnprocessableEntity, "CHECKIN_POLICY_LOCKED");
        await Rejected(await owner.PutAsJsonAsync(settings, new SaveRsvpSettings(now.Version, 0, WeddingRsvpSettings.CheckInOptional, false)),
            HttpStatusCode.UnprocessableEntity, "CHECKIN_POLICY_LOCKED");

        // Same from the settings screen.
        var other = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà gái", maxCapacity = 10 }));
        var otherRoot = $"/api/weddings/{wedding.Id}/receptions/{other.Id}";
        var saved = await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(otherRoot + "/rsvp-settings", new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, false)));
        await CheckInEarly(otherRoot);
        Assert.True((await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync(otherRoot + "/rsvp-settings",
            new SaveRsvpSettings(saved.Version, 0, WeddingRsvpSettings.CheckInOptional, true)))).AllowWalkIns);
    });

    private static Task WithReception(Func<InviteMeDbContext, HttpClient, HttpClient, HttpClient, Wedding, string, Task> test) =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "desk-owner");
            using var staff = await CoHostPermissionTests.SignIn(factory, "desk-staff");
            using var stranger = await CoHostPermissionTests.SignIn(factory, "desk-stranger");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "desk-main");
            await CoHostPermissionTests.CreateWedding(db, stranger, "desk-foreign");
            var free = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Free);
            free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 40, SeatingTables = 5, Checkin = true, GiftQr = true, Receptions = 3, CoHosts = 5 }).ToJson(), free.Status);
            db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            await CoHostPermissionTests.AddCoHostAsync(owner, staff, wedding.Id, "GIFT_RECORD");
            var rec = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { name = "Tiệc nhà trai", maxCapacity = 20 }));
            await test(db, owner, staff, stranger, wedding, $"/api/weddings/{wedding.Id}/receptions/{rec.Id}");
        });

    private static int Number(JsonElement gift) => gift.GetProperty("deskNumber").GetInt32();

    private static async Task<PlanningGuestDto> Guest(HttpClient owner, string root, string name, string? phone = null) =>
        await Read<PlanningGuestDto>(await Send(owner, root + "/guest-planning/guests",
            new CreatePlanningGuest(name, ExpectedPeople: 1, Phone: phone, ConfirmDuplicate: true), Guid.NewGuid().ToString()));

    private static async Task<HttpResponseMessage> Send<T>(HttpClient client, string url, T body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static Task<JsonElement> Json(HttpResponseMessage response) => Read<JsonElement>(response);

    private static async Task Rejected(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"HTTP {(int)response.StatusCode}: {body}");
        Assert.Contains(code, body);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

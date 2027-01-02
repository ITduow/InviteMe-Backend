using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.PrintDesigns;
using InviteMe.Application.Features.Invitations.PrintedCards;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Weddings;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InviteMe.IntegrationTests;

public sealed class PrintDesignApiTests
{
    private static JsonObject Item(string id, string type, double x, double y, double w, double h) =>
        new() { ["id"] = id, ["type"] = type, ["x"] = x, ["y"] = y, ["width"] = w, ["height"] = h };

    private static JsonElement Card(bool gift, string nameColour = "#222222", string? image = null)
    {
        var name = Item("name", "guestName", 10, 10, 100, 15);
        name["color"] = nameColour;
        var personal = new JsonArray(name, Item("qr", "checkInQr", 10, 100, 30, 36));
        if (gift) { var qr = Item("gift", "giftQr", 60, 100, 30, 43); qr["role"] = "GROOM"; personal.Add(qr); }
        var shared = new JsonArray();
        if (image is not null) { var picture = Item("pic", "image", 0, 0, 120, 100); picture["src"] = image; shared.Add(picture); }
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["version"] = 1, ["cardType"] = "FLAT", ["size"] = "120x170",
            ["sides"] = new JsonObject
            {
                ["shared"] = new JsonObject { ["background"] = new JsonObject { ["color"] = "#ffffff" }, ["items"] = shared },
                ["personal"] = new JsonObject { ["background"] = new JsonObject { ["color"] = "#ffffff" }, ["items"] = personal }
            }
        });
    }

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CoupleDesignsFinalisesAndPrintsCardsWithTheirGuestsOwnCodes() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration: new Dictionary<string, string?>
        {
            ["MultiReception:Enabled"] = "true", ["SePay:WebhookApiKey"] = Sprint8GiftsThankYouPlanLifecycleTests.WebhookKey
        });
        await using var factory = Sprint8GiftsThankYouPlanLifecycleTests.CreateTestFactory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-design-owner");
        using var stranger = await CoHostPermissionTests.SignIn(factory, "print-design-stranger");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-design");
        await Sprint8GiftsThankYouPlanLifecycleTests.EnablePremiumAsync(db, wedding);
        var root = $"/api/weddings/{wedding.Id}";
        var party = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception("Tiệc nhà trai", MaxCapacity: 60)));
        var other = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception("Tiệc nhà gái", MaxCapacity: 60)));
        var design = $"{root}/receptions/{party.Id}/print-design";
        var cards = $"{root}/receptions/{party.Id}/invitations/print-cards";
        var ids = new List<Guid>();
        // Same name twice: each card must still carry its own link and transfer code.
        foreach (var (name, phone) in new[] { ("Nguyễn Văn An", "0901000001"), ("Nguyễn Văn An", "0901000002") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/receptions/{party.Id}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest(name, "Bác", "GROOM", GuestGroupKind.RELATIVES, phone, ConfirmDuplicate: true, AdditionalGuestLimitOverride: 1)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            ids.Add((await Read<PlanningGuestDto>(await owner.SendAsync(request))).Id);
        }
        var account = await Read<GiftBankAccountDto>(await owner.PostAsJsonAsync($"{root}/gifts/accounts", new SaveGiftAccount("970422", "0900112233", "Nguyễn Văn Minh", "Nhà trai")));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.gift_bank_accounts SET bank_hub_account_xid = 'bh_print' WHERE id = {account.Id}");

        // Drafts: strict document, ownership of pictures, optimistic concurrency, no access for strangers.
        Assert.NotEqual(HttpStatusCode.OK, (await stranger.GetAsync(design)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(design, new SavePrintDesign(JsonSerializer.SerializeToElement(new { version = 1 }), 0))).StatusCode);
        Assert.Equal("INVITATION_MEDIA_NOT_OWNED", await Code(await owner.PutAsJsonAsync(design, new SavePrintDesign(Card(true, image: "https://example.test/a.png"), 0)), HttpStatusCode.BadRequest));
        var saved = await Read<PrintDesignDto>(await owner.PutAsJsonAsync(design, new SavePrintDesign(Card(true), 0)));
        Assert.Equal((1, false, true), (saved.Version, saved.IsActive, saved.HasUnfinalizedChanges));
        Assert.Equal("PRINT_DESIGN_CONFLICT", await Code(await owner.PutAsJsonAsync(design, new SavePrintDesign(Card(true), 0)), HttpStatusCode.Conflict));

        // Finalising needs a published invitation and the reception's time and venue.
        var finalize = new FinalizePrintDesign("FLAT", "120x170", 1);
        Assert.Equal("INVITATION_NOT_PUBLISHED", await Code(await owner.PostAsJsonAsync(design + "/finalize", finalize), HttpStatusCode.UnprocessableEntity));
        var online = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(root + "/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp"))));
        await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(root + "/invitation-design/publish", new PublishInvitationDesign(online.Version, 0)));
        Assert.Equal("RECEPTION_DETAILS_REQUIRED", await Code(await owner.PostAsJsonAsync(design + "/finalize", finalize), HttpStatusCode.UnprocessableEntity));
        var startsAt = new DateTimeOffset(2027, 6, 18, 11, 30, 0, TimeSpan.Zero);
        async Task<HttpResponseMessage> Configure(DateTimeOffset starts, bool? confirm = null)
        {
            var now = (await owner.GetFromJsonAsync<ReceptionDto>($"{root}/receptions/{party.Id}"))!;
            return await owner.PutAsJsonAsync($"{root}/receptions/{party.Id}", new UpdateReception(now.Version, now.Name, starts, null, "Asia/Ho_Chi_Minh",
                "White Palace", "194 Hoàng Văn Thụ", null, 60, ConfirmInvitationImpact: confirm));
        }
        await Read<ReceptionDto>(await Configure(startsAt, true));
        Assert.Equal("PRINT_DESIGN_NOT_FINALIZED", await Code(await owner.PostAsJsonAsync(cards, new ExportPrintedInvitationCards(UsePrintDesign: true)), HttpStatusCode.UnprocessableEntity));
        var final = await Read<PrintDesignDto>(await owner.PostAsJsonAsync(design + "/finalize", finalize));
        Assert.Equal((true, 1, false, false), (final.IsActive, final.FinalizedVersion, final.HasUnfinalizedChanges, final.Outdated));

        // Editing afterwards does not change what is printed.
        await Read<PrintDesignDto>(await owner.PutAsJsonAsync(design, new SavePrintDesign(Card(true, "#ff0000"), final.Version)));
        var batch = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(cards, new ExportPrintedInvitationCards(UsePrintDesign: true)));
        Assert.Contains("#222222", batch.PrintDesign!.Document.GetRawText());
        Assert.Equal(2, batch.Cards.Count);
        Assert.Equal(2, batch.Cards.Select(c => c.InvitationUrl).Distinct().Count());
        var codes = batch.Cards.Select(c => Assert.Single(c.GiftQrs!)).ToArray();
        Assert.Equal(2, codes.Select(c => c.Code).Distinct().Count());
        Assert.All(codes, c => { Assert.StartsWith("MG", c.Code); Assert.StartsWith("<svg", c.QrSvg); Assert.Equal("0900112233", c.AccountNumber); });

        // Codes stay the same on a second print, and a transfer with a printed code is matched to that guest.
        var again = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(cards, new ExportPrintedInvitationCards(UsePrintDesign: true, MarkAsExported: false)));
        Assert.Equal(batch.Cards.Select(c => c.GiftQrs![0].Code), again.Cards.Select(c => c.GiftQrs![0].Code));
        using var bank = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.Equal(HttpStatusCode.OK, (await Sprint8GiftsThankYouPlanLifecycleTests.PostSePayWebhookAsync(bank, 91001, codes[1].Code, 500_000, "0900112233")).StatusCode);
        Assert.Equal(batch.Cards[1].GuestId, (await db.Set<Gift>().AsNoTracking().SingleAsync(g => g.WeddingId == wedding.Id)).ReceptionInvitationId);

        // The old export keeps its behaviour.
        var plain = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(cards, new ExportPrintedInvitationCards(MarkAsExported: false)));
        Assert.Null(plain.PrintDesign);
        Assert.Null(plain.Cards[0].GiftQrs);

        // A renamed guest must be printed again.
        Assert.Empty((await owner.GetFromJsonAsync<PrintDesignWorkspaceDto>(design))!.ReprintGuestIds);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.printed_card_records SET \"RecipientName\" = 'Tên cũ' WHERE \"ReceptionInvitationId\" = {ids[0]}");
        var workspace = (await owner.GetFromJsonAsync<PrintDesignWorkspaceDto>(design))!;
        Assert.Equal([ids[0]], workspace.ReprintGuestIds);
        Assert.Equal(2, workspace.Guests.Count);
        Assert.True(Assert.Single(workspace.GiftOptions).Available);

        // A new time asks first, then blocks the outdated print until it is finalised again.
        Assert.Equal("RECEPTION_UPDATE_IMPACT_CONFIRMATION_REQUIRED", await Code(await Configure(startsAt.AddHours(2)), HttpStatusCode.Conflict));
        await Read<ReceptionDto>(await Configure(startsAt.AddHours(2), true));
        Assert.Equal("PRINT_DESIGN_OUTDATED", await Code(await owner.PostAsJsonAsync(cards, new ExportPrintedInvitationCards(UsePrintDesign: true)), HttpStatusCode.Conflict));
        var current = Assert.Single((await owner.GetFromJsonAsync<PrintDesignWorkspaceDto>(design))!.Designs);
        Assert.True(current.Outdated);
        final = await Read<PrintDesignDto>(await owner.PostAsJsonAsync(design + "/finalize", finalize with { ExpectedVersion = current.Version }));
        await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(cards, new ExportPrintedInvitationCards(UsePrintDesign: true)));

        // An unlinked account never reaches the printer.
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.gift_bank_accounts SET bank_hub_account_xid = NULL WHERE id = {account.Id}");
        Assert.Equal("PRINT_DESIGN_OUTDATED", await Code(await owner.PostAsJsonAsync(cards, new ExportPrintedInvitationCards(UsePrintDesign: true)), HttpStatusCode.Conflict));
        Assert.Equal("GIFT_QR_UNAVAILABLE", await Code(await owner.PostAsJsonAsync(design + "/finalize", finalize with { ExpectedVersion = final.Version }), HttpStatusCode.UnprocessableEntity));

        // Copying gives the other reception its own draft.
        var copy = await Read<PrintDesignDto>(await owner.PostAsJsonAsync($"{root}/receptions/{other.Id}/print-design/copy", new CopyPrintDesign(party.Id, "FLAT", "120x170", 0)));
        Assert.Equal((1, false, 0), (copy.Version, copy.IsActive, copy.FinalizedVersion));
        Assert.Equal(2, await db.Set<ReceptionPrintDesign>().AsNoTracking().CountAsync());
        Assert.Equal(2, await db.Set<PrintedCardRecord>().AsNoTracking().CountAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CoHostOnlySeesPublicAccountsAndReprintsOfTheirOwnGuestGroups() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        await using var factory = Sprint8GiftsThankYouPlanLifecycleTests.CreateTestFactory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-scope-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "print-scope-cohost");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-scope");
        await Sprint8GiftsThankYouPlanLifecycleTests.EnablePremiumAsync(db, wedding);
        var root = $"/api/weddings/{wedding.Id}";
        var party = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception("Tiệc nhà trai", new DateTimeOffset(2027, 6, 18, 11, 30, 0, TimeSpan.Zero),
            VenueName: "White Palace", MaxCapacity: 60)));
        var design = $"{root}/receptions/{party.Id}/print-design";
        async Task<Guid> Guest(string name, GuestGroupKind group, string phone)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/receptions/{party.Id}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest(name, Group: group, Phone: phone)) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return (await Read<PlanningGuestDto>(await owner.SendAsync(request))).Id;
        }
        var friend = await Guest("Bạn Thân", GuestGroupKind.FRIENDS, "0904000001");
        var relative = await Guest("Họ Hàng", GuestGroupKind.RELATIVES, "0904000002");
        var account = await Read<GiftBankAccountDto>(await owner.PostAsJsonAsync($"{root}/gifts/accounts", new SaveGiftAccount("970422", "0900112233", "Nguyễn Văn Minh", "Nhà trai")));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.gift_bank_accounts SET bank_hub_account_xid = 'bh_scope' WHERE id = {account.Id}");

        var member = await CoHostPermissionTests.AddCoHostAsync(owner, cohost, wedding.Id, "GUEST_VIEW");
        async Task Grant(params CoHostGrant[] grants)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ICoHostStore>().UpdateScopesAsync(wedding.Id, member.UserId, grants, wedding.OwnerUserId, CancellationToken.None);
        }
        async Task<PrintDesignWorkspaceDto> See(HttpClient client) => await Read<PrintDesignWorkspaceDto>(await client.GetAsync(design));
        var send = new CoHostGrant(WeddingPermission.INVITATION_SEND, true, [], party.Id);
        await Grant(send, new CoHostGrant(WeddingPermission.GUEST_VIEW, false, [GuestGroupKind.FRIENDS], party.Id));

        // Not published yet: only the owner may read the account; the co-host still gets a sample picture for the layout.
        Assert.Equal("0900112233", Assert.Single((await See(owner)).GiftOptions).AccountNumber);
        var hidden = Assert.Single((await See(cohost)).GiftOptions);
        Assert.Equal((true, null, null), (hidden.Available, hidden.AccountNumber, hidden.AccountName));
        var placeholder = (await See(cohost)).SampleQrSvg;
        Assert.Equal(placeholder, hidden.SampleQrSvg);

        var online = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(root + "/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp"))));
        await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(root + "/invitation-design/publish", new PublishInvitationDesign(online.Version, 0)));
        // Published: every guest can read it, so the co-host can too.
        Assert.Equal("0900112233", Assert.Single((await See(cohost)).GiftOptions).AccountNumber);

        await Read<PrintDesignDto>(await owner.PutAsJsonAsync(design, new SavePrintDesign(Card(true), 0)));
        await Read<PrintDesignDto>(await owner.PostAsJsonAsync(design + "/finalize", new FinalizePrintDesign("FLAT", "120x170", 1)));
        await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync($"{root}/receptions/{party.Id}/invitations/print-cards", new ExportPrintedInvitationCards(UsePrintDesign: true)));
        await db.Database.ExecuteSqlRawAsync("UPDATE inviteme.printed_card_records SET \"RecipientName\" = 'Tên cũ'");
        Assert.Equal(new[] { friend, relative }.Order(), (await See(owner)).ReprintGuestIds.Order());
        Assert.Equal([friend], (await See(cohost)).ReprintGuestIds);
        await Grant(send);
        Assert.Empty((await See(cohost)).ReprintGuestIds);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PaperCardsAndTheReplyPageNameGuestsLikeTheOnlineInvitation() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        await using var factory = Sprint8GiftsThankYouPlanLifecycleTests.CreateTestFactory(baseline);
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-names-owner");
        using var anyone = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-names");
        await Sprint8GiftsThankYouPlanLifecycleTests.EnablePremiumAsync(db, wedding);
        var root = $"/api/weddings/{wedding.Id}";
        var party = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception("Tiệc", new DateTimeOffset(2027, 6, 18, 11, 30, 0, TimeSpan.Zero),
            VenueName: "White Palace", MaxCapacity: 60)));
        var planning = $"{root}/receptions/{party.Id}/guest-planning";
        var design = $"{root}/receptions/{party.Id}/print-design";
        async Task<PlanningGuestDto> Invite(params (string? Honorific, string Name)[] people)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, planning + "/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(people[0].Name, people[0].Honorific, "GROOM",
                    Companions: people[1..].Select(p => p.Name).ToArray(),
                    MemberDetails: people[1..].Select(p => new GuestContactInput(p.Name, p.Honorific)).ToArray()))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request));
        }
        async Task Rename(PlanningGuestDto guest, string name, int? version = null) =>
            Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync($"{planning}/wedding-guests/{guest.Id}/name", new RenameParty(version ?? guest.Version, name))).StatusCode);

        var couple = await Invite(("Cô", "Cao Thị Tuyết"), ("Chú", "Dương Văn Bình"));
        var household = await Invite(("Bác", "Bùi Thị Liên"), (null, "Nguyễn Hữu Nghĩa"));
        await Rename(household, "Gia đình bác Liên");
        var labelled = await Invite(("Anh", "Nguyễn Văn An"), ("Chị", "Trần Thị Hoa"));
        await Rename(labelled, "Nhóm đòi nợ");
        var crowd = await Invite([.. Enumerable.Range(1, 6).Select(i => ((string?)"Chú", $"Trần Nguyễn Hoàng Phương Số {i}"))]);
        var untitled = await Invite(("Anh", "Phan Quốc Bảo"), (null, "Lý Mỹ Duyên"));
        var expected = new Dictionary<Guid, string>
        {
            [couple.Id] = "cô Cao Thị Tuyết & chú Dương Văn Bình", [household.Id] = "Gia đình bác Liên",
            [labelled.Id] = "anh Nguyễn Văn An & chị Trần Thị Hoa", [crowd.Id] = "chú Trần Nguyễn Hoàng Phương Số 1 & người thân",
            [untitled.Id] = "anh Phan Quốc Bảo & Lý Mỹ Duyên"
        };

        var online = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(root + "/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp"))));
        await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(root + "/invitation-design/publish", new PublishInvitationDesign(online.Version, 0)));
        await Read<PrintDesignDto>(await owner.PutAsJsonAsync(design, new SavePrintDesign(Card(false), 0)));
        await Read<PrintDesignDto>(await owner.PostAsJsonAsync(design + "/finalize", new FinalizePrintDesign("FLAT", "120x170", 1)));
        var batch = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync($"{root}/receptions/{party.Id}/invitations/print-cards", new ExportPrintedInvitationCards(UsePrintDesign: true)));

        // What the couple previews, what comes out of the printer, the online cover and the reply page all agree.
        var workspace = await Read<PrintDesignWorkspaceDto>(await owner.GetAsync(design));
        Assert.Equal(expected, batch.Cards.ToDictionary(c => c.GuestId, c => c.RecipientLabel));
        Assert.Equal(expected, workspace.Guests.ToDictionary(g => g.Id, g => g.RecipientLabel));
        foreach (var card in batch.Cards)
        {
            var token = card.InvitationUrl.Split('/')[^1];
            Assert.Contains(card.RecipientLabel, card.WordingContent);
            Assert.Equal(card.RecipientLabel, (await Read<PublicInvitationDto>(await anyone.GetAsync($"/api/guest-invitations/{token}"))).RecipientLabel);
            var hub = await Read<RsvpHubDto>(await anyone.GetAsync($"/api/rsvp/{token}/hub"));
            Assert.Equal((card.RecipientName, card.Honorific), (hub.RecipientName, hub.Honorific));
        }
        // Only a card that really shows a bare name asks for the missing honorific.
        Assert.Equal([untitled.Id], workspace.Guests.Where(g => g.MissingHonorific).Select(g => g.Id));

        // A private label never reaches the paper, so changing it needs no reprint; a household name does.
        Assert.Empty(workspace.ReprintGuestIds);
        var versions = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Version);
        await Rename(labelled, "Đám bạn hay trễ", versions[labelled.Id]);
        await Rename(couple, "Gia đình cô Tuyết", versions[couple.Id]);
        Assert.Equal([couple.Id], (await Read<PrintDesignWorkspaceDto>(await owner.GetAsync(design))).ReprintGuestIds);
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<string?> Code(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"HTTP {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("code").GetString();
    }
}

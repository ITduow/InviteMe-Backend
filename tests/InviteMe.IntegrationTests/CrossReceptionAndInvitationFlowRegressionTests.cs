using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class CrossReceptionAndInvitationFlowRegressionTests
{
    [PostgreSqlFact]
    public Task CrossReceptionGuestAddAndImportSucceedEvenAfterFirstReceptionOpensRsvp() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "cross-rec-guest-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "cross-rec-guests");
        var basePath = $"/api/weddings/{wedding.Id}";

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions",
            new CreateReception("Tiệc nhà trai", MaxCapacity: 30, DefaultPartySlots: 2)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions",
            new CreateReception("Tiệc nhà gái", MaxCapacity: 30, DefaultPartySlots: 2)));
        var joint = await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions",
            new CreateReception("Tiệc chung", MaxCapacity: 30, DefaultPartySlots: 1)));

        async Task<HttpResponseMessage> ManualAddResponse(Guid receptionId, CreatePlanningGuest input)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{receptionId}/guest-planning/guests")
            {
                Content = JsonContent.Create(input)
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await owner.SendAsync(request);
        }

        // 1. Add 2 guests to Groom reception first
        var anGroom = await Read<PlanningGuestDto>(await ManualAddResponse(groom.Id,
            new CreatePlanningGuest("Nguyễn Văn An", ExpectedPeople: 2, Side: "GROOM", Group: GuestGroupKind.FRIENDS, Phone: "0901234567", Email: "an@example.test")));
        var binhGroom = await Read<PlanningGuestDto>(await ManualAddResponse(groom.Id,
            new CreatePlanningGuest("Trần Văn Bình", ExpectedPeople: 2, Side: "GROOM", Group: GuestGroupKind.FRIENDS, Phone: "0902345678", Email: "binh@example.test")));

        // 2. Open RSVP on Groom reception (marks both parties as Published = true)
        groom = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{groom.Id}/rsvp-window",
            new SetReceptionRsvp(groom.Version, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(5), false)));
        Assert.Equal("OPEN", groom.RsvpPhase);

        // 3. InviteMe A+ behavioral contract (Sprint 3–5):
        // Each reception owns an independent Party roster (Party.ReceptionId), so adding Nguyễn Văn An to Bride
        // while Groom RSVP is OPEN creates an isolated Bride Party without cross-reception coupling or PARTY_IDENTITY_LOCKED.
        var anBride = await Read<PlanningGuestDto>(await ManualAddResponse(bride.Id,
            new CreatePlanningGuest("Nguyễn Văn An", ExpectedPeople: 3, Side: "BRIDE", Group: GuestGroupKind.FRIENDS, Phone: "+84 901 234 567")));
        Assert.NotEqual(anGroom.PartyId, anBride.PartyId);
        Assert.NotEqual(anGroom.Id, anBride.Id);

        // Adding Nguyễn Văn An AGAIN to the SAME Bride reception requires local duplicate confirmation (409 LOCAL_DUPLICATE_CONFIRMATION_REQUIRED)
        var duplicateSameRec = await ManualAddResponse(bride.Id,
            new CreatePlanningGuest("Nguyễn Văn An", ExpectedPeople: 1, Phone: "0901234567"));
        Assert.Equal(HttpStatusCode.Conflict, duplicateSameRec.StatusCode);
        Assert.Contains("LOCAL_DUPLICATE_CONFIRMATION_REQUIRED", await duplicateSameRec.Content.ReadAsStringAsync());

        // Different name sharing An's phone on Joint reception is allowed in A+ without GUEST_CONTACT_IN_USE blocking
        var sharedPhoneDifferentPerson = await ManualAddResponse(joint.Id,
            new CreatePlanningGuest("Lê Thị Khác", ExpectedPeople: 1, Phone: "0901234567"));
        Assert.Equal(HttpStatusCode.Created, sharedPhoneDifferentPerson.StatusCode);

        // 4. Reception-scoped Excel import in A+:
        // Importing Trần Văn Bình into Bride reception has ZERO cross-reception duplicate coupling with Groom reception,
        // whereas importing Trần Văn Bình into Groom reception flags EXACT_DUPLICATE_IN_WEDDING locally.
        var brideImportPath = $"{basePath}/receptions/{bride.Id}/guest-planning/imports";
        var groomImportPath = $"{basePath}/receptions/{groom.Id}/guest-planning/imports";
        var identicalCrossRecCheck = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(brideImportPath + "/check",
            new PlanningImport(
                [new(2, "Trần Văn Bình", ExpectedPeople: 2, Side: "GROOM", Group: GuestGroupKind.FRIENDS, Phone: "0902345678", Email: "binh@example.test")])));
        var identicalRowCheck = Assert.Single(identicalCrossRecCheck.Rows);
        Assert.Equal("NEW", identicalRowCheck.Status);
        Assert.Empty(identicalRowCheck.Matches);

        var sameRecExactCheck = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(groomImportPath + "/check",
            new PlanningImport(
                [new(2, "Trần Văn Bình", ExpectedPeople: 2, Side: "GROOM", Group: GuestGroupKind.FRIENDS, Phone: "0902345678", Email: "binh@example.test")])));
        Assert.Contains("EXACT_DUPLICATE_IN_WEDDING", Assert.Single(sameRecExactCheck.Rows).Reasons);

        var importInput = new PlanningImport(
            [new(2, "Trần Văn Bình", ExpectedPeople: 2, Side: "BRIDE", Group: GuestGroupKind.FRIENDS, Phone: "0902345678", Email: "binh@example.test")]);
        var preview = await Read<PlanningImportPreview>(await owner.PostAsJsonAsync(brideImportPath + "/check", importInput));
        Assert.Empty(preview.Errors);

        using var commitReq = new HttpRequestMessage(HttpMethod.Post, brideImportPath)
        {
            Content = JsonContent.Create(importInput with { PreviewToken = preview.PreviewToken, Decisions = [new(2, "CREATE_SEPARATE")] })
        };
        commitReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await Read<PlanningImportResult>(await owner.SendAsync(commitReq));
        Assert.Equal(1, imported.CreatedGuestCount);

        // 5 independent Party rows & 5 ReceptionInvitation rows total (2 Groom + 2 Bride + 1 Joint)
        Assert.Equal(5, await db.Set<Party>().CountAsync(p => p.WeddingId == wedding.Id && p.ArchivedAt == null));
        Assert.Equal(5, await db.Set<ReceptionInvitation>().IgnoreQueryFilters().CountAsync(g => g.WeddingId == wedding.Id && g.ArchivedAt == null));

        // 5. Groom party remains PARTY_IDENTITY_LOCKED if trying to remove its open Groom invitation
        var partyPath = $"{basePath}/receptions/{groom.Id}/guest-planning/wedding-guests/{anGroom.PartyId}";
        var partyRow = await Read<WeddingGuestRowDto>(await owner.GetAsync(partyPath));
        var removePublished = await owner.PutAsJsonAsync(partyPath + "/receptions",
            new SetWeddingGuestReceptions([], partyRow.Version));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, removePublished.StatusCode);
        Assert.Contains("PARTY_IDENTITY_LOCKED", await removePublished.Content.ReadAsStringAsync());

        // 6. Reception-restricted co-host on Groom is isolated from Bride & unscoped endpoints, but CAN import & create locally in Groom!
        using var cohost = await CoHostPermissionTests.SignIn(factory, "cross-rec-restricted-cohost");
        var cohostMe = await cohost.GetFromJsonAsync<JsonElement>("/api/auth/me");
        var cohostEmail = cohostMe.GetProperty("email").GetString()!;
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(basePath + "/co-host-invitations",
            new CreateCoHostInvitationInput(cohostEmail,
            [
                new("GUEST_VIEW", [], true, groom.Id),
                new("GUEST_EDIT", [], true, groom.Id)
            ]))).StatusCode);
        var inviteToken = DatabaseApiFactory.GetInvitationToken(cohostEmail);
        Assert.Equal(HttpStatusCode.NoContent, (await cohost.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = inviteToken })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync($"{basePath}/guest-planning/wedding-guests?receptionId={bride.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await cohost.PostAsJsonAsync($"{basePath}/guest-planning/imports/check", importInput)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await cohost.PostAsJsonAsync($"{groomImportPath}/check", importInput)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cohost.GetAsync($"{basePath}/receptions/{bride.Id}/guest-planning/guests")).StatusCode);

        // 7. Co-host on Groom reception creates Lê Văn Cường locally in Groom with independent PartyId & Groom attributes
        var cuongBride = await Read<PlanningGuestDto>(await ManualAddResponse(bride.Id,
            new CreatePlanningGuest("Lê Văn Cường", Honorific: "Anh", ExpectedPeople: 1, Side: "BRIDE", Group: GuestGroupKind.FRIENDS, Phone: "0903456789")));
        using var cohostAddReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{groom.Id}/guest-planning/guests")
        {
            Content = JsonContent.Create(new CreatePlanningGuest("Lê Văn Cường", Honorific: "Chú", ExpectedPeople: 2, Side: "GROOM", Group: GuestGroupKind.FRIENDS, Phone: "0903456789"))
        };
        cohostAddReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var cuongGroom = await Read<PlanningGuestDto>(await cohost.SendAsync(cohostAddReq));
        Assert.NotEqual(cuongBride.PartyId, cuongGroom.PartyId);
        Assert.Equal("GROOM", cuongGroom.Side);
        Assert.Equal("Chú", cuongGroom.Honorific);
        Assert.Equal(2, cuongGroom.ExpectedPeople);
    });

    [PostgreSqlFact]
    public Task MigratedPartyTokenUnifiedDesignSendSeatsCheckInAndArchiveSlotReuseWorkEndToEnd() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseFactory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true", ["InvitationMessaging:WorkerEnabled"] = "false" });
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            foreach (var row in services.Where(x => x.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker)).ToArray()) services.Remove(row);
            services.RemoveAll<InvitationMessagingLinks>();
            services.AddSingleton(new InvitationMessagingLinks("http://localhost:3000", "https://api.example.test"));
        }));

        using var owner = await CoHostPermissionTests.SignIn(factory, "unified-flow-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "unified-flow");
        var basePath = $"/api/weddings/{wedding.Id}";

        var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, 0, (PlanLimits.Unlimited with { BrandingBadge = true }).ToJson(), Plan.Active);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions", new { name = "Tiệc nhà trai", maxCapacity = 100 }));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions", new { name = "Tiệc nhà gái", maxCapacity = 100 }));
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{groom.Id}/rsvp-settings", new SaveRsvpSettings(0, 0, "OPTIONAL", true)));

        using var createReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{groom.Id}/guest-planning/guests")
        {
            Content = JsonContent.Create(new CreatePlanningGuest("Phạm Minh Quân", ExpectedPeople: 2, Side: "GROOM", Email: "quan@example.test", Phone: "0911222333"))
        };
        createReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var created = await Read<PlanningGuestDto>(await owner.SendAsync(createReq));
        var partyId = created.PartyId!.Value;

        // 1. Update party leader name before RSVP opens -> leader Guest.FullName must stay synchronized
        var partyRow = await Read<WeddingGuestRowDto>(await owner.GetAsync($"{basePath}/guest-planning/wedding-guests/{partyId}"));
        partyRow = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync($"{basePath}/guest-planning/wedding-guests/{partyId}",
            new UpdateParty(partyRow.Version, "Phạm Minh Quân Mới", "Anh", partyRow.Side, partyRow.Group, partyRow.Phone, partyRow.Email, partyRow.Note, partyRow.LeaderGuestId)));
        var leaderGuest = await db.Set<Guest>().AsNoTracking().SingleAsync(g => g.Id == partyRow.LeaderGuestId);
        Assert.Equal("Phạm Minh Quân Mới", leaderGuest.FullName);

        // 2. A+ (Sprint 7): New messaging requires explicit reception scope and never mints new Party.InvitationToken;
        // pre-existing legacy Party.InvitationToken values created before migration remain compatible for public card, QR, seats, and check-in.
        var preMigrationLegacyPartyToken = InviteMe.Infrastructure.Authentication.InvitationToken.Generate();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE inviteme.parties SET \"InvitationToken\" = {preMigrationLegacyPartyToken} WHERE \"Id\" = {partyId}");

        // Publish ONLY wedding-level invitation design (no reception-specific design)
        var savedDesign = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync($"{basePath}/invitation-design",
            new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Unified wedding card"))));
        var publishedDesign = await Read<InvitationDesignDto>(await owner.PostAsJsonAsync($"{basePath}/invitation-design/publish",
            new PublishInvitationDesign(savedDesign.Version, 0)));
        Assert.Equal("PUBLISHED", publishedDesign.Status);

        // Unscoped wedding-level messaging write is rejected in A+ with 422 RECEPTION_SCOPE_REQUIRED
        var unscopedDraftRes = await owner.PutAsJsonAsync($"{basePath}/invitation-messages/draft",
            new SaveInvitationDraft("Thiệp mời đám cưới", InvitationMessageTemplate.Default(), 0));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unscopedDraftRes.StatusCode);

        // 3. Save reception-scoped message draft, then preview & queue using ReceptionInvitation.Id -> issues single-reception link
        var groomMsgPath = $"{basePath}/receptions/{groom.Id}/invitation-messages";
        await Read<InvitationDraftDto>(await owner.PutAsJsonAsync($"{groomMsgPath}/draft",
            new SaveInvitationDraft("Thiệp mời đám cưới", InvitationMessageTemplate.Default(), 0)));
        var previewMsg = await Read<InvitationPreviewDto>(await owner.PostAsync($"{groomMsgPath}/preview/{created.Id}", null));
        Assert.Contains("/invite/", previewMsg.RsvpLink);

        using var sendReq = new HttpRequestMessage(HttpMethod.Post, $"{groomMsgPath}/send")
        {
            Content = JsonContent.Create(new QueueInvitationBatch([created.Id], null, ["EMAIL"]))
        };
        sendReq.Headers.Add("Idempotency-Key", "unified-send-1");
        var batch = await Read<InvitationSendBatchDto>(await owner.SendAsync(sendReq));
        Assert.Equal(1, batch.TotalCount);

        // Claim & mark job SENT via store -> durable InvitationDeliveryConsumption recorded, InvitationSent = true, and Invited = true on reception RSVP reminders
        await using (var workerScope = factory.Services.CreateAsyncScope())
        {
            var msgStore = workerScope.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
            var lease = Guid.NewGuid();
            var claimed = await msgStore.ClaimDueAsync(lease, 10, default);
            var job = Assert.Single(claimed);
            await msgStore.MarkSentAsync(job.JobId, lease, "synthetic-provider-id", default);
        }
        Assert.True(await db.Set<InvitationDeliveryConsumption>().AsNoTracking().AnyAsync(c => c.WeddingId == wedding.Id && c.Channel == "EMAIL"));

        var listAfterSend = await Read<WeddingGuestListPage>(await owner.GetAsync($"{basePath}/guest-planning/wedding-guests"));
        var listedParty = Assert.Single(listAfterSend.Items);
        Assert.NotNull(listedParty.InvitationPath);
        Assert.True(listedParty.Receptions.Single(r => r.ReceptionId == groom.Id).InvitationSent);

        await using (var reminderScope = factory.Services.CreateAsyncScope())
        {
            reminderScope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(wedding.Id, groom.Id);
            var reminderCtx = await reminderScope.ServiceProvider.GetRequiredService<InviteMe.Application.Ports.Rsvps.IRsvpReminderStore>()
                .ContextAsync(wedding.Id, default);
            Assert.True(Assert.Single(reminderCtx.Guests).InvitationEmailSent);
        }

        // 4. Both legacy Party.InvitationToken AND ReceptionInvitation.InvitationToken open public card, QR, BrandingBadge, seats, and counter check-in
        var partyToken = await db.Set<Party>().AsNoTracking().Where(p => p.Id == partyId).Select(p => p.InvitationToken).SingleAsync();
        var groomToken = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(g => g.Id == created.Id).Select(g => g.InvitationToken).SingleAsync();
        Assert.Equal(preMigrationLegacyPartyToken, partyToken);
        Assert.NotEqual(partyToken, groomToken);

        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var publicByPartyToken = await Read<PublicInvitationDto>(await anonymous.GetAsync($"/api/guest-invitations/{partyToken}"));
        var publicByRecToken = await Read<PublicInvitationDto>(await anonymous.GetAsync($"/api/guest-invitations/{groomToken}"));
        Assert.True(publicByPartyToken.BrandingBadge);
        Assert.True(publicByRecToken.BrandingBadge);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{partyToken}/qr")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{groomToken}/qr")).StatusCode);

        // Seat in Groom reception and publish Groom seating plan -> Party.InvitationToken /seats sees published table
        var groomSlot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .OrderBy(s => s.Position).FirstAsync(s => s.InvitationId == created.Id);
        var table = new SeatingTable { Id = Guid.NewGuid(), WeddingId = wedding.Id, Name = "Bàn VIP 1", Capacity = 10 };
        db.Add(table);
        db.Entry(table).Property("ReceptionId").CurrentValue = groom.Id;
        db.Add(new SeatAssignment { TableId = table.Id, PlaceId = groomSlot.Id, SeatNumber = 1 });
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsync($"{basePath}/receptions/{groom.Id}/guest-planning/seating-plan/publish", null)).StatusCode);

        var publicSeats = await Read<GuestSeatsDto>(await anonymous.GetAsync($"/api/guest-invitations/{partyToken}/seats"));
        Assert.True(publicSeats.Published);
        Assert.Contains(publicSeats.Seats, s => s.Table == "Bàn VIP 1" && s.SeatNumber == 1);

        // Counter scan with Party.InvitationToken resolves Groom ReceptionInvitation on Groom counter, and returns 409 WRONG_RECEPTION on Bride counter
        var wrongLookup = await owner.GetAsync($"{basePath}/receptions/{bride.Id}/guest-planning/seat-lookup?code={partyToken}");
        Assert.Equal(HttpStatusCode.Conflict, wrongLookup.StatusCode);
        Assert.Equal("WRONG_RECEPTION", (await wrongLookup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var groomLookup = await Read<SeatLookupDto>(await owner.GetAsync($"{basePath}/receptions/{groom.Id}/guest-planning/seat-lookup?code={partyToken}"));
        Assert.Equal(created.Id, groomLookup.GuestId);

        using var checkInReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{groom.Id}/guest-planning/check-ins")
        {
            Content = JsonContent.Create(new CheckInGuests(partyToken, null, [groomSlot.Id]))
        };
        checkInReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var checkedIn = await Read<CheckInResultDto>(await owner.SendAsync(checkInReq));
        Assert.Equal(created.Id, checkedIn.GuestId);

        // Void check-in, archive Groom invitation, and re-invite same leader to Groom reception -> no 23505 unique slot violation!
        using var voidReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{groom.Id}/guest-planning/check-ins/{groomSlot.Id}/void")
        {
            Content = JsonContent.Create(new VoidCheckIn("Test archive slot reuse"))
        };
        voidReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(voidReq)).StatusCode);

        var currentInvVersion = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.Id == created.Id).Select(g => g.Version).SingleAsync();
        Assert.Equal(HttpStatusCode.OK, (await owner.DeleteAsync(
            $"{basePath}/receptions/{groom.Id}/guest-planning/guests/{created.Id}?expectedVersion={currentInvVersion}")).StatusCode);
        Assert.All(await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking().Where(s => s.InvitationId == created.Id).ToListAsync(),
            s => Assert.NotNull(s.ArchivedAt));

        var reInvited = await Read<WeddingGuestRowDto>(await owner.PutAsJsonAsync(
            $"{basePath}/guest-planning/wedding-guests/{partyId}/member-reception",
            new ToggleMemberReception(partyRow.LeaderGuestId!.Value.ToString(), groom.Id, true)));
        Assert.NotNull(reInvited.Receptions.Single(r => r.ReceptionId == groom.Id).ReceptionInvitationId);

        // Restoring the old archived ReceptionInvitation after re-inviting the same Party returns 409 Conflict instead of 500!
        var archivedRow = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == created.Id);
        var conflictRestore = await owner.PostAsync(
            $"{basePath}/receptions/{groom.Id}/guest-planning/guests/{created.Id}/restore?expectedVersion={archivedRow.Version}", null);
        Assert.Equal(HttpStatusCode.Conflict, conflictRestore.StatusCode);
    });

    [PostgreSqlFact]
    public Task RsvpTokenIsolationDeclinedSlotsWalkInVoidCounterGiftsThankYouDedupAndCoverQuotaHoldEndToEnd() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "full-audit-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "full-audit-flow");
        var basePath = $"/api/weddings/{wedding.Id}";

        var free = await db.Plans.SingleAsync(p => p.Code == Plan.Free);
        free.Update(free.Name, 0, (PlanLimits.Unlimited with { MediaImages = 0 }).ToJson(), Plan.Active);
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, free.Id, wedding.Id, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        // 1. Cover image upload enforces PlanQuota.MediaImages ("tính chung") -> 403 PLAN_LIMIT_REACHED when MediaImages == 0
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        using (var coverForm = new MultipartFormDataContent())
        {
            var fileContent = new ByteArrayContent(pngBytes);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            coverForm.Add(fileContent, "image", "cover.png");
            coverForm.Add(new StringContent("1"), "expectedVersion");
            var coverRes = await owner.PostAsync($"{basePath}/cover-image", coverForm);
            Assert.Equal(HttpStatusCode.Forbidden, coverRes.StatusCode);
            Assert.Contains(PlanRules.LimitReached, await coverRes.Content.ReadAsStringAsync());
        }

        // 2. Create Groom (AllowExtraSlotRequests: false) & Bride receptions, open RSVP on both, and invite 1 shared Party to both
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions",
            new CreateReception("Tiệc nhà trai", MaxCapacity: 20, DefaultPartySlots: 2, AllowExtraSlotRequests: false)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(basePath + "/receptions",
            new CreateReception("Tiệc nhà gái", MaxCapacity: 20, DefaultPartySlots: 2, AllowExtraSlotRequests: false)));
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{groom.Id}/rsvp-settings", new SaveRsvpSettings(0, 0, "OPTIONAL", true)));

        async Task<PlanningGuestDto> AddGuest(Guid recId, CreatePlanningGuest input)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{recId}/guest-planning/guests")
            { Content = JsonContent.Create(input) };
            req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(req));
        }

        var groomGuest = await AddGuest(groom.Id, new CreatePlanningGuest("Lê Hoàng Nam", ExpectedPeople: 2, Side: "GROOM", Phone: "0933444555", Email: "nam@example.test"));
        var brideGuest = await AddGuest(bride.Id, new CreatePlanningGuest("Lê Hoàng Nam", ExpectedPeople: 2, Side: "BRIDE", Phone: "0933444555", Email: "nam@example.test"));
        // A+ (Sprint 3–5): Each reception creates an independent local Party (no automatic cross-reception Party merge).
        Assert.NotEqual(groomGuest.PartyId, brideGuest.PartyId);
        var partyId = groomGuest.PartyId!.Value;
        var bridePartyId = brideGuest.PartyId!.Value;

        // Add 2 companions so the 3-member Groom family has 2 reserved slots in Groom
        await Read<PartyMemberDto>(await owner.PostAsJsonAsync($"{basePath}/receptions/{groom.Id}/guest-planning/wedding-guests/{partyId}/members",
            new CreatePartyMember(Guid.NewGuid(), "Vợ Nam")));
        await Read<PartyMemberDto>(await owner.PostAsJsonAsync($"{basePath}/receptions/{groom.Id}/guest-planning/wedding-guests/{partyId}/members",
            new CreatePartyMember(Guid.NewGuid(), "Con Nam")));

        groom = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{groom.Id}/rsvp-window",
            new SetReceptionRsvp(groom.Version, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(5), false)));
        bride = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"{basePath}/receptions/{bride.Id}/rsvp-window",
            new SetReceptionRsvp(bride.Version, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(5), false)));

        // Seed LegacyPartyInvitationLink to verify pre-migration shared multi-reception links continue working alongside A+ single-reception tokens
        var partyToken = InviteMe.Infrastructure.Authentication.InvitationToken.Generate();
        var groomLeaderId = await db.Set<Party>().AsNoTracking().Where(p => p.Id == partyId).Select(p => p.LeaderGuestId!.Value).SingleAsync();
        var brideLeaderId = await db.Set<Party>().AsNoTracking().Where(p => p.Id == bridePartyId).Select(p => p.LeaderGuestId!.Value).SingleAsync();
        db.AddRange(
            new LegacyPartyInvitationLink
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                Token = partyToken,
                OriginalPartyId = partyId,
                LocalPartyId = partyId,
                ReceptionInvitationId = groomGuest.Id,
                GuestIdMapJson = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [groomLeaderId] = groomLeaderId }),
                CreatedAt = DateTimeOffset.UtcNow
            },
            new LegacyPartyInvitationLink
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                Token = partyToken,
                OriginalPartyId = partyId,
                LocalPartyId = bridePartyId,
                ReceptionInvitationId = brideGuest.Id,
                GuestIdMapJson = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [groomLeaderId] = brideLeaderId }),
                CreatedAt = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();
        var groomToken = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().Where(g => g.Id == groomGuest.Id).Select(g => g.InvitationToken!).SingleAsync();

        // 3. Single-reception token isolation on /hub and /receptions/{id}, while partyToken sees both
        using var anon = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var groomOnlyHub = await Read<RsvpHubDto>(await anon.GetAsync($"/api/rsvp/{groomToken}/hub"));
        Assert.Single(groomOnlyHub.Receptions);
        Assert.Equal(groomGuest.Id, groomOnlyHub.Receptions[0].ReceptionInvitationId);

        var crossSubmitAttempt = await anon.PostAsJsonAsync($"/api/rsvp/{groomToken}/receptions/{brideGuest.Id}",
            new SubmitRsvp(0, "ATTENDING", 2));
        Assert.Equal(HttpStatusCode.NotFound, crossSubmitAttempt.StatusCode);

        var fullHub = await Read<RsvpHubDto>(await anon.GetAsync($"/api/rsvp/{partyToken}/hub"));
        Assert.Equal(2, fullHub.Receptions.Count);
        var singleEndpointMultiParty = await anon.GetAsync($"/api/rsvp/{partyToken}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, singleEndpointMultiParty.StatusCode);
        Assert.Contains("MULTI_RECEPTION_HUB_REQUIRED", await singleEndpointMultiParty.Content.ReadAsStringAsync());

        // 4. Detailed RSVP with 2 ATTENDING companions + 1 DECLINED pre-bound leader on 2-slot invitation (AllowExtraSlotRequests: false) succeeds without EXTRA_REQUESTS_DISABLED or RSVP_EXTRA_PEOPLE!
        var familyMembers = await db.Set<Guest>().AsNoTracking()
            .Where(g => g.PartyId == partyId && g.ArchivedAt == null)
            .OrderBy(g => g.Id == fullHub.LeaderGuestId ? 1 : 0)
            .ThenBy(g => g.FullName)
            .ToListAsync();
        Assert.Equal(3, familyMembers.Count);
        var detailedRes = await anon.PostAsJsonAsync($"/api/rsvp/{groomToken}/receptions/{groomGuest.Id}",
            new SubmitRsvp(0, "ATTENDING", Attendees:
            [
                new RsvpAttendee(null, familyMembers[0].FullName, "ATTENDING", familyMembers[0].Id),
                new RsvpAttendee(null, familyMembers[1].FullName, "ATTENDING", familyMembers[1].Id),
                new RsvpAttendee(null, familyMembers[2].FullName, "DECLINED", familyMembers[2].Id)
            ]));
        Assert.Equal(HttpStatusCode.Created, detailedRes.StatusCode);
        Assert.Equal(2, await db.Set<InvitationSlot>().IgnoreQueryFilters().CountAsync(s => s.InvitationId == groomGuest.Id && s.ArchivedAt == null));

        // 5. Scoped Co-Host with GUEST_VIEW on Groom and ONLY SEATING_VIEW on Bride cannot read Bride guests via Groom route
        using var cohost = await CoHostPermissionTests.SignIn(factory, "scoped-priv-cohost");
        var cohostEmail = (await cohost.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("email").GetString()!;
        Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(basePath + "/co-host-invitations",
            new CreateCoHostInvitationInput(cohostEmail,
            [
                new("GUEST_VIEW", [], true, groom.Id),
                new("SEATING_VIEW", [], true, bride.Id)
            ]))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await cohost.PostAsJsonAsync("/api/co-host-invitations/accept",
            new { token = DatabaseApiFactory.GetInvitationToken(cohostEmail) })).StatusCode);

        await AddGuest(bride.Id, new CreatePlanningGuest("Khách Riêng Nhà Gái", ExpectedPeople: 1, Side: "BRIDE", Phone: "0944555666"));

        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync($"{basePath}/guest-planning/wedding-guests?receptionId={bride.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync($"{basePath}/receptions/{bride.Id}/guest-planning/wedding-guests")).StatusCode);
        var groomScopedPage = await Read<WeddingGuestListPage>(
            await cohost.GetAsync($"{basePath}/receptions/{groom.Id}/guest-planning/wedding-guests"));
        var visibleRow = Assert.Single(groomScopedPage.Items);
        Assert.Equal("Lê Hoàng Nam", visibleRow.RecipientName);
        Assert.Equal(groom.Id, Assert.Single(visibleRow.Receptions).ReceptionId);

        // 6. Walk-in check-in + VoidAsync archives slots, archives walk-in Party, revokes token, and restores GuestPlaces usage!
        var placesBeforeWalkIn = (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces;
        using var walkInReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{groom.Id}/guest-planning/walk-ins")
        { Content = JsonContent.Create(new AddWalkIn(null, "Khách Vãng Lai Quầy", 1)) };
        walkInReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var walkIn = await Read<WalkInResultDto>(await owner.SendAsync(walkInReq));
        Assert.Equal(placesBeforeWalkIn + 1, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);

        var walkInPartyId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.Id == walkIn.GuestId).Select(g => g.PartyId).SingleAsync();
        var walkInPlaceId = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.InvitationId == walkIn.GuestId).Select(s => s.Id).SingleAsync();

        using var voidWalkInReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{groom.Id}/guest-planning/check-ins/{walkInPlaceId}/void")
        { Content = JsonContent.Create(new VoidCheckIn("Nhập nhầm khách vãng lai")) };
        voidWalkInReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, (await owner.SendAsync(voidWalkInReq)).StatusCode);

        Assert.Equal(placesBeforeWalkIn, (await owner.GetFromJsonAsync<WeddingPlanDto>($"{basePath}/plan"))!.Usage.GuestPlaces);
        var voidedWalkInParty = await db.Set<Party>().AsNoTracking().SingleAsync(p => p.Id == walkInPartyId);
        Assert.NotNull(voidedWalkInParty.ArchivedAt);
        Assert.Null(voidedWalkInParty.InvitationToken);
        Assert.Equal(0, await db.Set<InvitationSlot>().IgnoreQueryFilters().CountAsync(s => s.InvitationId == walkIn.GuestId && s.ArchivedAt == null));

        // 7. Walk-in sealed cash envelope at reception counter (GuestId == null, Amount == null) succeeds + multi-reception Thank-You deduplicates Party & sums PAID gifts across Groom + Bride!
        using (var walkInGiftReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/receptions/{groom.Id}/gifts")
        { Content = JsonContent.Create(new InviteMe.Application.Features.Gifts.RecordGift("CASH", Amount: null, GuestId: null, GiverName: "Bác Vãng Lai")) })
        {
            walkInGiftReq.Headers.Add("Idempotency-Key", "walkin-gift-1");
            var walkInGiftRes = await owner.SendAsync(walkInGiftReq);
            Assert.Equal(HttpStatusCode.Created, walkInGiftRes.StatusCode);
        }

        // Record 1,000,000 PAID cash gift on Groom invitation AND 2,000,000 PAID cash gift on Bride invitation for the same Party in the owner's gift book
        foreach (var (invId, amt, key) in new[] { (groomGuest.Id, 1_000_000L, "g-gift"), (brideGuest.Id, 2_000_000L, "b-gift") })
        {
            using var gReq = new HttpRequestMessage(HttpMethod.Post, $"{basePath}/gifts")
            { Content = JsonContent.Create(new InviteMe.Application.Features.Gifts.RecordGift("CASH", amt, GuestId: invId)) };
            gReq.Headers.Add("Idempotency-Key", key);
            Assert.Equal(HttpStatusCode.Created, (await owner.SendAsync(gReq)).StatusCode);
        }

        // 7b. Per-reception Gift Desk isolation: Groom desk sees only Groom walk-in ("Bác Vãng Lai") + Groom cash gift (1,000,000),
        // while Bride desk sees only Bride cash gift (2,000,000) and zero walk-in leakage from Groom!
        var groomDeskGifts = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDto>>(
            await owner.GetAsync($"{basePath}/receptions/{groom.Id}/gifts/reception"));
        var brideDeskGifts = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDto>>(
            await owner.GetAsync($"{basePath}/receptions/{bride.Id}/gifts/reception"));
        Assert.Equal(2, groomDeskGifts.Count);
        Assert.Contains(groomDeskGifts, g => g.GiverName == "Bác Vãng Lai" && g.Method == "CASH");
        Assert.Contains(groomDeskGifts, g => g.GuestId == groomGuest.Id && g.AmountReceived == 1_000_000L);
        Assert.Single(brideDeskGifts);
        Assert.Equal(brideGuest.Id, brideDeskGifts[0].GuestId);
        Assert.Equal(2_000_000L, brideDeskGifts[0].AmountReceived);

        // 7b-search. Reception Gift Desk guest search (/receptions/{receptionId}/gifts/guests/search) scopes strictly to that reception
        // and enforces GIFT_RECORD permission.
        var shortDeskSearch = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDeskGuestSearchDto>>(
            await owner.GetAsync($"{basePath}/receptions/{groom.Id}/gifts/guests/search?q=N"));
        Assert.Empty(shortDeskSearch);

        var groomDeskSearch = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDeskGuestSearchDto>>(
            await owner.GetAsync($"{basePath}/receptions/{groom.Id}/gifts/guests/search?q=nam"));
        Assert.Equal([groomGuest.Id], groomDeskSearch.Select(x => x.GuestId));
        var groomSearchBrideOnly = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDeskGuestSearchDto>>(
            await owner.GetAsync($"{basePath}/receptions/{groom.Id}/gifts/guests/search?q=Khách Riêng"));
        Assert.Empty(groomSearchBrideOnly);

        var brideDeskSearch = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDeskGuestSearchDto>>(
            await owner.GetAsync($"{basePath}/receptions/{bride.Id}/gifts/guests/search?q=Khách Riêng"));
        Assert.Single(brideDeskSearch, x => x.RecipientName == "Khách Riêng Nhà Gái");

        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync($"{basePath}/receptions/{groom.Id}/gifts/guests/search?q=nam")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await cohost.GetAsync($"{basePath}/receptions/{bride.Id}/gifts/guests/search?q=nam")).StatusCode);

        // 7c. Multi-reception guest pre-declares a physical gift item on shared partyToken: visible on BOTH desks while PENDING,
        // and once Bride desk clicks /receive, it belongs ONLY to Bride desk (removed from Groom desk)!
        using (var declareReq = new HttpRequestMessage(HttpMethod.Post, $"/api/gifts/{partyToken}/items")
        { Content = JsonContent.Create(new InviteMe.Application.Features.Gifts.DeclareGuestItem("Bộ ấm trà sứ", 1, "Chúc mừng hạnh phúc", true, "Mang đến tiệc")) })
        {
            declareReq.Headers.Add("Idempotency-Key", "decl-item-1");
            var declareRes = await anon.SendAsync(declareReq);
            Assert.Equal(HttpStatusCode.Created, declareRes.StatusCode);
            var declared = (await declareRes.Content.ReadFromJsonAsync<InviteMe.Application.Features.Gifts.GuestGiftDto>())!;

            var groomBeforeReceive = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDto>>(
                await owner.GetAsync($"{basePath}/receptions/{groom.Id}/gifts/reception"));
            var brideBeforeReceive = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDto>>(
                await owner.GetAsync($"{basePath}/receptions/{bride.Id}/gifts/reception"));
            Assert.Contains(groomBeforeReceive, g => g.Id == declared.Id && g.Status == "PENDING");
            Assert.Contains(brideBeforeReceive, g => g.Id == declared.Id && g.Status == "PENDING");

            var receiveRes = await owner.PostAsync($"{basePath}/receptions/{bride.Id}/gifts/{declared.Id}/receive", null);
            Assert.Equal(HttpStatusCode.OK, receiveRes.StatusCode);

            var groomAfterReceive = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDto>>(
                await owner.GetAsync($"{basePath}/receptions/{groom.Id}/gifts/reception"));
            var brideAfterReceive = await Read<IReadOnlyList<InviteMe.Application.Features.Gifts.GiftDto>>(
                await owner.GetAsync($"{basePath}/receptions/{bride.Id}/gifts/reception"));
            Assert.DoesNotContain(groomAfterReceive, g => g.Id == declared.Id);
            Assert.Contains(brideAfterReceive, g => g.Id == declared.Id && g.Status == "PAID");
        }

        // 8. Locked reception unchanged-RSVP no-op: locking Groom reception and re-submitting identical attendees returns 200 OK without queuing a bogus change request,
        // while submitting an actual change queues 202 Accepted!
        var savedGroomRsvp = await Read<RsvpDto>(await owner.GetAsync($"{basePath}/receptions/{groom.Id}/rsvps/{groomGuest.Id}"));
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync($"{basePath}/receptions/{groom.Id}/rsvps/locks",
            new LockRsvps(true, [groomGuest.Id]))).StatusCode);

        var unchangedAttendees = savedGroomRsvp.Response!.Attendees!
            .Select(a => a with { FullName = null }) // mirrors FE persisted-member payload where fullName is omitted
            .ToArray();
        var noopLockedRes = await anon.PutAsJsonAsync($"/api/rsvp/{partyToken}/receptions/{groomGuest.Id}",
            new SubmitRsvp(savedGroomRsvp.Version, savedGroomRsvp.Status, savedGroomRsvp.PartySize, Attendees: unchangedAttendees));
        Assert.Equal(HttpStatusCode.OK, noopLockedRes.StatusCode);
        var groomRequestsAfterNoop = await Read<InviteMe.Application.Common.Models.PagedResult<RsvpRequestDto>>(
            await owner.GetAsync($"{basePath}/receptions/{groom.Id}/rsvps/requests"));
        Assert.Empty(groomRequestsAfterNoop.Items);

        var realLockedChangeRes = await anon.PutAsJsonAsync($"/api/rsvp/{partyToken}/receptions/{groomGuest.Id}",
            new SubmitRsvp(savedGroomRsvp.Version, "DECLINED", null, Attendees:
            [
                unchangedAttendees[0] with { Decision = "DECLINED" }
            ]));
        Assert.Equal(HttpStatusCode.Accepted, realLockedChangeRes.StatusCode);
        var groomRequestsAfterChange = await Read<InviteMe.Application.Common.Models.PagedResult<RsvpRequestDto>>(
            await owner.GetAsync($"{basePath}/receptions/{groom.Id}/rsvps/requests"));
        Assert.Single(groomRequestsAfterChange.Items);

        // A+ (Sprint 7/8): Separate parties across receptions are NOT auto-merged; explicit link-duplicates links ThankYouIdentityId
        var thankYouBeforeLink = await Read<PlanningGuestPage>(await owner.GetAsync($"{basePath}/ai/thank-you-messages/recipients"));
        Assert.Equal(3, thankYouBeforeLink.Items.Count);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync($"{basePath}/ai/thank-you-messages/recipients/link-duplicates",
            new { guestIds = new[] { groomGuest.Id, brideGuest.Id } })).StatusCode);

        var thankYouRecipients = await Read<PlanningGuestPage>(await owner.GetAsync($"{basePath}/ai/thank-you-messages/recipients"));
        Assert.Equal(2, thankYouRecipients.Items.Count); // Linked ThankYouIdentityId deduplicates Nam x2 + Khách Riêng x1 -> 2!

        await using (var previewScope = factory.Services.CreateAsyncScope())
        {
            var reader = previewScope.ServiceProvider.GetRequiredService<InviteMe.Application.Ports.AI.IThankYouGuestReader>();
            var preview = await reader.PreviewAsync(wedding.Id, groomGuest.Id, null, default);
            Assert.NotNull(preview);
            Assert.Equal(3_000_000L, preview!.PaidGiftAmount); // 1,000,000 (Groom) + 2,000,000 (Bride) combined!
        }
    });

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.PrintedCards;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.Weddings;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InviteMe.IntegrationTests;

public sealed class PrintedInvitationCardApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GuestListExposesHandDeliveryAndFiltersByDeliveryMode() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(
            db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "hand-delivery-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "hand-delivery-filter-test");

        var root = $"/api/weddings/{wedding.Id}";
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
            root + "/receptions",
            new CreateReception(WeddingReceptionType.GROOM, MaxCapacity: 60)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
            root + "/receptions",
            new CreateReception(WeddingReceptionType.BRIDE, MaxCapacity: 60)));

        async Task<PlanningGuestDto> CreateGuest(Guid receptionId, CreatePlanningGuest input)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{root}/receptions/{receptionId}/guest-planning/guests")
            {
                Content = JsonContent.Create(input)
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request), HttpStatusCode.Created);
        }

        var handAttending = await CreateGuest(
            groom.Id,
            new("Nguyễn Văn Tận Tay", "Anh", 2, "GROOM", GuestGroupKind.FRIENDS, "0901000001", Email: "hand-attending@example.test"));
        var handPending = await CreateGuest(
            groom.Id,
            new("Trần Thị Thiệp Giấy", "Chị", 2, "GROOM", GuestGroupKind.RELATIVES, "0901000002", Email: "hand-pending@example.test"));
        var onlineSent = await CreateGuest(
            groom.Id,
            new("Lê Minh Online", "Anh", 2, "GROOM", GuestGroupKind.COLLEAGUES, "0901000003", Email: "online@example.test"));
        // Invite onlineSent to Bride reception as well (where no card or online message has been sent yet)
        var onlineBride = await CreateGuest(
            bride.Id,
            new("Lê Minh Online", "Anh", 2, "GROOM", GuestGroupKind.COLLEAGUES, "0901000003", Email: "online@example.test"));
        Assert.Equal(onlineSent.PartyId, onlineBride.PartyId);

        var undelivered = await CreateGuest(
            groom.Id,
            new("Phạm Hoàng Chưa Giao", "Bạn", 2, "GROOM", GuestGroupKind.OTHER, "0901000004", Email: "none@example.test"));

        var handDeliveredAt = new DateTimeOffset(2026, 12, 8, 9, 30, 0, TimeSpan.Zero);
        await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == handAttending.Id || x.Id == handPending.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.HandDeliveredAt, handDeliveredAt)
                .SetProperty(x => x.HandDeliveredBy, wedding.OwnerUserId));

        // Mark handAttending as ATTENDING so combined status + delivery filtering can distinguish it from handPending
        var now = DateTimeOffset.UtcNow;
        var primarySlot = await db.Set<InvitationSlot>()
            .IgnoreQueryFilters()
            .Where(s => s.InvitationId == handAttending.Id && s.ArchivedAt == null)
            .OrderBy(s => s.Position)
            .FirstAsync();
        primarySlot.AttendanceStatus = RsvpResponse.Attending;
        var rsvp = RsvpResponse.Create(wedding.Id, handAttending.Id, now);
        rsvp.Submit(RsvpResponse.Attending, 1, 0, now);
        db.Set<RsvpResponse>().Add(rsvp);
        db.Entry(rsvp).Property("ReceptionId").CurrentValue = groom.Id;

        // Record an online SENT job for onlineSent on the Groom reception only
        var batch = new InvitationSendBatch
        {
            Id = Guid.NewGuid(),
            WeddingId = wedding.Id,
            RequestedBy = wedding.OwnerUserId,
            IdempotencyKey = Guid.NewGuid().ToString(),
            RequestHash = "test-online-hash",
            Subject = "Thiệp mời",
            ContentTemplate = "{{GuestName}}",
            Channels = "EMAIL",
            CreatedAt = now
        };
        db.InvitationSendBatches.Add(batch);
        db.Entry(batch).Property("ReceptionId").CurrentValue = groom.Id;
        var job = new InvitationSendJob
        {
            Id = Guid.NewGuid(),
            BatchId = batch.Id,
            WeddingId = wedding.Id,
            ReceptionInvitationId = onlineSent.Id,
            Channel = "EMAIL",
            Recipient = "online@example.test",
            Subject = "Thiệp mời",
            Content = "Mời bạn",
            RsvpLink = "https://localhost/rsvp",
            QrLink = "https://localhost/qr",
            Status = "SENT",
            AttemptCount = 1,
            NextAttemptAt = now,
            SentAt = now,
            CreatedAt = now
        };
        db.InvitationSendJobs.Add(job);
        db.Entry(job).Property("ReceptionId").CurrentValue = groom.Id;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var planning = $"{root}/guest-planning";

        // 1. WeddingGuestReceptionStatusDto payload exposes HandDelivered & HandDeliveredAt accurately
        var allGuests = (await owner.GetFromJsonAsync<WeddingGuestListPage>($"{planning}/wedding-guests"))!;
        Assert.Equal(4, allGuests.TotalItems);

        var handRow = allGuests.Items.Single(x => x.Id == handAttending.PartyId);
        var handGroomStatus = handRow.Receptions.Single(r => r.ReceptionId == groom.Id);
        Assert.True(handGroomStatus.HandDelivered);
        Assert.Equal(handDeliveredAt, handGroomStatus.HandDeliveredAt);
        Assert.False(handGroomStatus.InvitationSent);
        var handBrideStatus = handRow.Receptions.Single(r => r.ReceptionId == bride.Id);
        Assert.Null(handBrideStatus.ReceptionInvitationId);
        Assert.False(handBrideStatus.HandDelivered);
        Assert.Null(handBrideStatus.HandDeliveredAt);

        var onlineRow = allGuests.Items.Single(x => x.Id == onlineSent.PartyId);
        var onlineGroomStatus = onlineRow.Receptions.Single(r => r.ReceptionId == groom.Id);
        Assert.True(onlineGroomStatus.InvitationSent);
        Assert.False(onlineGroomStatus.HandDelivered);
        Assert.Null(onlineGroomStatus.HandDeliveredAt);

        // 2. Reception-scoped ListAsync & DetailAsync PlanningGuestDto also expose HandDelivered / HandDeliveredAt / InvitationSent
        var groomScopedPage = (await owner.GetFromJsonAsync<PlanningGuestPage>(
            $"{root}/receptions/{groom.Id}/guest-planning/guests"))!;
        var handGuestDto = groomScopedPage.Items.Single(x => x.Id == handAttending.Id);
        Assert.True(handGuestDto.HandDelivered);
        Assert.Equal(handDeliveredAt, handGuestDto.HandDeliveredAt);
        Assert.False(handGuestDto.InvitationSent);
        var onlineGuestDto = groomScopedPage.Items.Single(x => x.Id == onlineSent.Id);
        Assert.True(onlineGuestDto.InvitationSent);
        Assert.False(onlineGuestDto.HandDelivered);
        var handDetailDto = (await owner.GetFromJsonAsync<PlanningGuestDto>(
            $"{root}/receptions/{groom.Id}/guest-planning/guests/{handAttending.Id}"))!;
        Assert.True(handDetailDto.HandDelivered);
        Assert.Equal(handDeliveredAt, handDetailDto.HandDeliveredAt);

        // 3. Filter by DELIVERY_HAND, DELIVERY_ONLINE, DELIVERY_NONE (wedding-wide and reception-scoped)
        var handFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planning}/wedding-guests?delivery=DELIVERY_HAND"))!;
        Assert.Equal(
            new[] { handAttending.PartyId!.Value, handPending.PartyId!.Value }.Order(),
            handFiltered.Items.Select(x => x.Id).Order());

        var onlineFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planning}/wedding-guests?delivery=DELIVERY_ONLINE"))!;
        Assert.Equal([onlineSent.PartyId!.Value], onlineFiltered.Items.Select(x => x.Id));

        var groomNoneFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planning}/wedding-guests?receptionId={groom.Id}&delivery=DELIVERY_NONE"))!;
        Assert.Equal([undelivered.PartyId!.Value], groomNoneFiltered.Items.Select(x => x.Id));

        // On Bride reception, onlineSent has an invitation with neither online send nor hand delivery -> DELIVERY_NONE matches ONLY onlineSent (uninvited parties excluded)
        var brideNoneFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planning}/wedding-guests?receptionId={bride.Id}&delivery=DELIVERY_NONE"))!;
        Assert.Equal([onlineSent.PartyId!.Value], brideNoneFiltered.Items.Select(x => x.Id));
        var brideOnlineFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planning}/wedding-guests?receptionId={bride.Id}&delivery=DELIVERY_ONLINE"))!;
        Assert.Empty(brideOnlineFiltered.Items);

        // 4. Combined status + delivery filter
        var handAttendingFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planning}/wedding-guests?receptionId={groom.Id}&status=ATTENDING&delivery=DELIVERY_HAND"))!;
        Assert.Equal([handAttending.PartyId!.Value], handAttendingFiltered.Items.Select(x => x.Id));

        var handPendingFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planning}/wedding-guests?receptionId={groom.Id}&status=PENDING&delivery=DELIVERY_HAND"))!;
        Assert.Equal([handPending.PartyId!.Value], handPendingFiltered.Items.Select(x => x.Id));

        // 5. Unknown delivery filter returns 400 BadRequest INVALID_DELIVERY_FILTER
        var invalidFilter = await owner.GetAsync($"{planning}/wedding-guests?delivery=UNKNOWN_MODE");
        Assert.Equal(HttpStatusCode.BadRequest, invalidFilter.StatusCode);
        var invalidBody = await invalidFilter.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVALID_DELIVERY_FILTER", invalidBody.GetProperty("code").GetString());

        // 6. Re-import CheckImport warns INVITATION_CONTENT when changing RecipientName or Honorific of a hand-delivered guest
        var currentVersion = await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == handPending.Id)
            .Select(x => x.Version)
            .SingleAsync();
        var reimportInput = new PlanningImport(
            Rows:
            [
                new PlanningRow(
                    2,
                    "Trần Thị Đổi Tên Sau Khi Giao Thiệp",
                    "Cô",
                    2,
                    "GROOM",
                    GuestGroupKind.RELATIVES,
                    "0901000002",
                    Email: "hand-pending@example.test")
            ],
            Decisions:
            [
                new PlanningImportDecision(
                    2,
                    "UPDATE",
                    TargetGuestId: handPending.Id,
                    ExpectedVersion: currentVersion,
                    SelectedFields: ["recipientName", "honorific"])
            ]);
        var previewResponse = await owner.PostAsJsonAsync(
            $"{root}/receptions/{groom.Id}/guest-planning/imports/check",
            reimportInput);
        var preview = await Read<PlanningImportPreview>(previewResponse);
        Assert.Empty(preview.Errors);
        var updateCheck = Assert.Single(preview.Updates!);
        Assert.Contains(updateCheck.Warnings, w => w.Code == "INVITATION_CONTENT" && w.Field == "recipientName");

        // 7. Changing HandDeliveredAt after CheckImport invalidates PreviewToken (proving g.HandDeliveredAt is in RelatedHash)
        var undeliveredVersion = await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == undelivered.Id)
            .Select(x => x.Version)
            .SingleAsync();
        var staleInput = new PlanningImport(
            Rows:
            [
                new PlanningRow(
                    2,
                    "Phạm Hoàng Đổi Tên",
                    "Bạn",
                    2,
                    "GROOM",
                    GuestGroupKind.OTHER,
                    "0901000004",
                    Email: "none@example.test")
            ],
            Decisions:
            [
                new PlanningImportDecision(
                    2,
                    "UPDATE",
                    TargetGuestId: undelivered.Id,
                    ExpectedVersion: undeliveredVersion,
                    SelectedFields: ["recipientName"])
            ]);
        var beforeHandDeliveryPreview = await Read<PlanningImportPreview>(
            await owner.PostAsJsonAsync($"{root}/receptions/{groom.Id}/guest-planning/imports/check", staleInput));
        Assert.DoesNotContain(
            Assert.Single(beforeHandDeliveryPreview.Updates!).Warnings,
            w => w.Code == "INVITATION_CONTENT");

        await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == undelivered.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.HandDeliveredAt, handDeliveredAt.AddHours(1))
                .SetProperty(x => x.HandDeliveredBy, wedding.OwnerUserId));

        using var confirmStale = new HttpRequestMessage(
            HttpMethod.Post,
            $"{root}/receptions/{groom.Id}/guest-planning/imports")
        {
            Content = JsonContent.Create(staleInput with { PreviewToken = beforeHandDeliveryPreview.PreviewToken })
        };
        confirmStale.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var staleResponse = await owner.SendAsync(confirmStale);
        Assert.Equal(HttpStatusCode.Conflict, staleResponse.StatusCode);
        var staleBody = await staleResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PREVIEW_STALE", staleBody.GetProperty("code").GetString());

        // 8. Deleting the actor referenced by hand_delivered_by sets hand_delivered_by to NULL while preserving hand_delivered_at
        var tempDelivererId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO inviteme.users(id, email, full_name) VALUES ({tempDelivererId}, 'temp-deliverer@example.test', 'Temp Deliverer')");
        await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == handPending.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.HandDeliveredBy, tempDelivererId));
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM inviteme.users WHERE id = {tempDelivererId}");
        var afterUserDelete = await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Id == handPending.Id)
            .Select(x => new { x.HandDeliveredAt, x.HandDeliveredBy })
            .SingleAsync();
        Assert.Equal(handDeliveredAt, afterUserDelete.HandDeliveredAt);
        Assert.Null(afterUserDelete.HandDeliveredBy);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PrintCardsExportEnforcesPublicationMintsMissingTokensAuditsAndResolvesPublicAndCheckInScans() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(
            db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-cards-owner");
        using var anonymous = factory.CreateHttpsClient();
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-cards-export-test");
        wedding.UpdateSetup("Minh & Lan", wedding.Slug, 600, null);
        await db.SaveChangesAsync();

        var root = $"/api/weddings/{wedding.Id}";
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
            root + "/receptions",
            new CreateReception(WeddingReceptionType.GROOM, MaxCapacity: 600)));
        var startsAt = new DateTimeOffset(2027, 6, 18, 11, 30, 0, TimeSpan.Zero);
        var endsAt = new DateTimeOffset(2027, 6, 18, 14, 30, 0, TimeSpan.Zero);
        groom = await Read<ReceptionDto>(await owner.PutAsJsonAsync(
            $"{root}/receptions/{groom.Id}",
            new UpdateReception(groom.Version, startsAt, endsAt, "Asia/Ho_Chi_Minh", "Trung tâm White Palace", "194 Hoàng Văn Thụ", null, 600)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(
            root + "/receptions",
            new CreateReception(WeddingReceptionType.BRIDE, MaxCapacity: 100)));

        async Task<PlanningGuestDto> CreateGuest(Guid receptionId, CreatePlanningGuest input)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"{root}/receptions/{receptionId}/guest-planning/guests")
            {
                Content = JsonContent.Create(input)
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request), HttpStatusCode.Created);
        }

        var tokenlessGuest = await CreateGuest(
            groom.Id,
            new("An Nguyễn", "Anh", 3, "GROOM", GuestGroupKind.FRIENDS, "0902000001", Email: "an@example.test"));
        var onlineGuest = await CreateGuest(
            groom.Id,
            new("Bình Trần", "Chị", 2, "GROOM", GuestGroupKind.RELATIVES, "0902000002", Email: "binh@example.test"));
        var handGuest = await CreateGuest(
            groom.Id,
            new("Châu Lê", null, 1, "GROOM", GuestGroupKind.COLLEAGUES, "0902000003", Email: "chau@example.test"));
        var brideOnlyGuest = await CreateGuest(
            bride.Id,
            new("Dung Phạm", "Cô", 2, "BRIDE", GuestGroupKind.FRIENDS, "0902000004", Email: "dung@example.test"));

        // Clear BOTH ReceptionInvitation.InvitationToken and Party.InvitationToken on tokenlessGuest to verify lazy token generation
        await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == tokenlessGuest.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InvitationToken, (string?)null));
        await db.Set<Party>()
            .Where(x => x.Id == tokenlessGuest.PartyId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InvitationToken, (string?)null));

        // Seed online SENT job for onlineGuest and HandDeliveredAt for handGuest
        var deliveredAt = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == handGuest.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.HandDeliveredAt, deliveredAt)
                .SetProperty(x => x.HandDeliveredBy, wedding.OwnerUserId));
        var now = DateTimeOffset.UtcNow;
        var batch = new InvitationSendBatch
        {
            Id = Guid.NewGuid(),
            WeddingId = wedding.Id,
            RequestedBy = wedding.OwnerUserId,
            IdempotencyKey = Guid.NewGuid().ToString(),
            RequestHash = "print-online-hash",
            Subject = "Thiệp mời",
            ContentTemplate = "{{GuestName}}",
            Channels = "EMAIL",
            CreatedAt = now
        };
        db.InvitationSendBatches.Add(batch);
        db.Entry(batch).Property("ReceptionId").CurrentValue = groom.Id;
        var job = new InvitationSendJob
        {
            Id = Guid.NewGuid(),
            BatchId = batch.Id,
            WeddingId = wedding.Id,
            ReceptionInvitationId = onlineGuest.Id,
            Channel = "EMAIL",
            Recipient = "binh@example.test",
            Subject = "Thiệp mời",
            Content = "Mời bạn",
            RsvpLink = "https://localhost/rsvp",
            QrLink = "https://localhost/qr",
            Status = "SENT",
            AttemptCount = 1,
            NextAttemptAt = now,
            SentAt = now,
            CreatedAt = now
        };
        db.InvitationSendJobs.Add(job);
        db.Entry(job).Property("ReceptionId").CurrentValue = groom.Id;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var groomInvitationsPath = $"{root}/receptions/{groom.Id}/invitations";

        // 1. Unpublished reception returns 422 INVITATION_NOT_PUBLISHED
        var unpublishedResp = await owner.PostAsJsonAsync($"{groomInvitationsPath}/print-cards", new ExportPrintedInvitationCards());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unpublishedResp.StatusCode);
        var unpublishedBody = await unpublishedResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVITATION_NOT_PUBLISHED", unpublishedBody.GetProperty("code").GetString());
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync(a =>
            a.WeddingId == wedding.Id && a.Action == "INVITATION_PRINT_CARDS_EXPORTED"));

        // 2. Publish groom reception invitation design
        var groomDesignPath = $"{root}/receptions/{groom.Id}/invitation-design";
        var savedDesign = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync(groomDesignPath, new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp Nhà Trai"))));
        await Read<InvitationDesignDto>(
            await owner.PostAsJsonAsync(groomDesignPath + "/publish", new PublishInvitationDesign(savedDesign.Version, 0)));

        // 3. Export all groom cards
        var exportResp = await owner.PostAsJsonAsync($"{groomInvitationsPath}/print-cards", new ExportPrintedInvitationCards());
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
        Assert.True(exportResp.Headers.CacheControl?.NoStore == true, "Expected Cache-Control: no-store on print-cards response.");
        var exported = await Read<PrintedInvitationCardBatchDto>(exportResp);

        Assert.Equal(wedding.Id, exported.WeddingId);
        Assert.Equal("Minh & Lan", exported.WeddingTitle);
        Assert.Equal(groom.Id, exported.ReceptionId);
        Assert.Equal(WeddingReceptionType.GROOM, exported.ReceptionType);
        Assert.Equal(startsAt, exported.StartsAt);
        Assert.Equal(endsAt, exported.EndsAt);
        Assert.Equal("Asia/Ho_Chi_Minh", exported.Timezone);
        Assert.Equal("Trung tâm White Palace", exported.VenueName);
        Assert.Equal("194 Hoàng Văn Thụ", exported.VenueAddress);
        Assert.Equal([tokenlessGuest.Id, onlineGuest.Id, handGuest.Id], exported.Cards.Select(c => c.GuestId).ToArray());

        var mintedCard = exported.Cards.Single(c => c.GuestId == tokenlessGuest.Id);
        Assert.Equal("Anh", mintedCard.Honorific);
        Assert.Equal("An Nguyễn", mintedCard.RecipientName);
        Assert.Equal(GuestGroupKind.FRIENDS, mintedCard.Group);
        Assert.Equal(3, mintedCard.ExpectedPeople);
        Assert.False(mintedCard.OnlineSent);
        Assert.Null(mintedCard.HandDeliveredAt);
        Assert.Contains("/invite/", mintedCard.InvitationUrl, StringComparison.Ordinal);
        Assert.StartsWith("<svg", mintedCard.QrSvg, StringComparison.Ordinal);
        Assert.Contains("</svg>", mintedCard.QrSvg, StringComparison.Ordinal);

        var onlineCard = exported.Cards.Single(c => c.GuestId == onlineGuest.Id);
        Assert.True(onlineCard.OnlineSent);
        Assert.Null(onlineCard.HandDeliveredAt);

        var handCard = exported.Cards.Single(c => c.GuestId == handGuest.Id);
        Assert.False(handCard.OnlineSent);
        Assert.Equal(deliveredAt, handCard.HandDeliveredAt);

        // Verify token was persisted on DB when both tokens were null
        var persistedInvitationToken = await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Id == tokenlessGuest.Id)
            .Select(x => x.InvitationToken)
            .SingleAsync();
        Assert.False(string.IsNullOrWhiteSpace(persistedInvitationToken));
        Assert.Equal(64, persistedInvitationToken!.Length);
        Assert.EndsWith("/invite/" + persistedInvitationToken, mintedCard.InvitationUrl, StringComparison.Ordinal);

        // Verify audit log INVITATION_PRINT_CARDS_EXPORTED
        var auditLog = await db.AuditLogs.AsNoTracking()
            .SingleAsync(a => a.WeddingId == wedding.Id && a.Action == "INVITATION_PRINT_CARDS_EXPORTED");
        Assert.Equal("wedding_receptions", auditLog.EntityType);
        Assert.Equal(groom.Id, auditLog.EntityId);
        Assert.Equal(wedding.OwnerUserId, auditLog.ActorUserId);
        using (var metaDoc = JsonDocument.Parse(auditLog.Metadata!))
            Assert.Equal(3, metaDoc.RootElement.GetProperty("count").GetInt32());

        // Verify exported InvitationUrl resolves 200 OK on public guest invitation AND entrance check-in seat-lookup
        foreach (var card in exported.Cards)
        {
            Assert.True(GuestAccessHandler.TryReadToken(card.InvitationUrl, out var cardToken));
            var publicResp = await anonymous.GetAsync($"/api/guest-invitations/{cardToken}");
            Assert.Equal(HttpStatusCode.OK, publicResp.StatusCode);

            var lookupResp = await owner.GetAsync(
                $"{root}/receptions/{groom.Id}/guest-planning/seat-lookup?code={Uri.EscapeDataString(card.InvitationUrl)}");
            var lookup = await Read<SeatLookupDto>(lookupResp, HttpStatusCode.OK);
            Assert.Equal(card.GuestId, lookup.GuestId);
            Assert.Equal(card.ExpectedPeople, lookup.Seats.Count);
        }

        // 4. DeliveryFilter modes and foreign reception GuestId 404
        var notDeliveredBatch = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(
            $"{groomInvitationsPath}/print-cards",
            new ExportPrintedInvitationCards(DeliveryFilter: "NOT_DELIVERED")));
        Assert.Equal([tokenlessGuest.Id, onlineGuest.Id], notDeliveredBatch.Cards.Select(c => c.GuestId).ToArray());

        var handDeliveredBatch = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(
            $"{groomInvitationsPath}/print-cards",
            new ExportPrintedInvitationCards(DeliveryFilter: "HAND_DELIVERED")));
        Assert.Equal([handGuest.Id], handDeliveredBatch.Cards.Select(c => c.GuestId).ToArray());

        var notSentAnyBatch = await Read<PrintedInvitationCardBatchDto>(await owner.PostAsJsonAsync(
            $"{groomInvitationsPath}/print-cards",
            new ExportPrintedInvitationCards(DeliveryFilter: "NOT_SENT_ANY")));
        Assert.Equal([tokenlessGuest.Id], notSentAnyBatch.Cards.Select(c => c.GuestId).ToArray());

        var foreignGuestResp = await owner.PostAsJsonAsync(
            $"{groomInvitationsPath}/print-cards",
            new ExportPrintedInvitationCards(GuestIds: [brideOnlyGuest.Id]));
        Assert.Equal(HttpStatusCode.NotFound, foreignGuestResp.StatusCode);
        Assert.Equal("GUEST_NOT_FOUND", (await foreignGuestResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // 5. Over 500 matching cards on unpaginated export returns 422 TOO_MANY_PRINT_CARDS
        for (var i = 0; i < 498; i++)
        {
            var extraParty = new Party
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                RecipientName = $"Khách Phụ {i:D3}",
                Side = "GROOM",
                Group = GuestGroupKind.OTHER
            };
            var extraInv = new ReceptionInvitation
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                PartyId = extraParty.Id,
                Party = extraParty
            };
            db.Add(extraParty);
            db.Add(extraInv);
            db.Entry(extraInv).Property("ReceptionId").CurrentValue = groom.Id;
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var tooManyResp = await owner.PostAsJsonAsync($"{groomInvitationsPath}/print-cards", new ExportPrintedInvitationCards());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooManyResp.StatusCode);
        Assert.Equal("TOO_MANY_PRINT_CARDS", (await tooManyResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task MultiReceptionDesignOverrideMatchesPublicGuestInvitationAvailability() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(
            db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-override-owner");
        using var anonymous = factory.CreateHttpsClient();
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-override-test");
        var root = $"/api/weddings/{wedding.Id}";

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.GROOM)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.BRIDE)));

        async Task<PlanningGuestDto> CreateGuest(Guid receptionId, string name, string phone)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/receptions/{receptionId}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(name, Phone: phone))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request), HttpStatusCode.Created);
        }

        var groomGuest = await CreateGuest(groom.Id, "Khách Nhà Trai", "0903000001");
        var brideGuest = await CreateGuest(bride.Id, "Khách Nhà Gái", "0903000002");

        var tokens = await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.WeddingId == wedding.Id)
            .ToDictionaryAsync(x => x.Id, x => x.InvitationToken!);

        // 0. Before publishing, both root and reception designs report EffectivePublished == false
        var initialRootDesign = await Read<InvitationDesignDto>(await owner.GetAsync($"{root}/invitation-design"));
        Assert.False(initialRootDesign.EffectivePublished);
        var initialGroomDesign = await Read<InvitationDesignDto>(await owner.GetAsync($"{root}/receptions/{groom.Id}/invitation-design"));
        Assert.False(initialGroomDesign.EffectivePublished);

        // 1. Publish wedding-level design: both receptions inherit it when no reception-specific draft exists
        var weddingDesign = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp Chung"))));
        Assert.False(weddingDesign.EffectivePublished);
        var publishedWeddingDesign = await Read<InvitationDesignDto>(
            await owner.PostAsJsonAsync($"{root}/invitation-design/publish", new PublishInvitationDesign(weddingDesign.Version, 0)));
        Assert.True(publishedWeddingDesign.EffectivePublished);

        var inheritedGroomDesign = await Read<InvitationDesignDto>(await owner.GetAsync($"{root}/receptions/{groom.Id}/invitation-design"));
        Assert.Equal("DRAFT", inheritedGroomDesign.Status);
        Assert.Null(inheritedGroomDesign.Document);
        Assert.True(inheritedGroomDesign.EffectivePublished);

        var inheritedBrideDesign = await Read<InvitationDesignDto>(await owner.GetAsync($"{root}/receptions/{bride.Id}/invitation-design"));
        Assert.Equal("DRAFT", inheritedBrideDesign.Status);
        Assert.Null(inheritedBrideDesign.Document);
        Assert.True(inheritedBrideDesign.EffectivePublished);

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[groomGuest.Id]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[brideGuest.Id]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync($"{root}/receptions/{groom.Id}/invitations/print-cards", new ExportPrintedInvitationCards())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync($"{root}/receptions/{bride.Id}/invitations/print-cards", new ExportPrintedInvitationCards())).StatusCode);

        // 2. Save an UNPUBLISHED reception-specific draft on Bride reception:
        //    Public /api/guest-invitations/{brideToken} becomes 404, so Bride print-cards MUST reject with 422 INVITATION_NOT_PUBLISHED,
        //    while Groom still inherits the published wedding design (200 OK on both).
        var brideDraft = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/receptions/{bride.Id}/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Nháp Riêng Nhà Gái"))));
        Assert.Equal("DRAFT", brideDraft.Status);
        Assert.NotNull(brideDraft.Document);
        Assert.False(brideDraft.EffectivePublished);

        var brideDesignAfterDraft = await Read<InvitationDesignDto>(await owner.GetAsync($"{root}/receptions/{bride.Id}/invitation-design"));
        Assert.Equal("DRAFT", brideDesignAfterDraft.Status);
        Assert.NotNull(brideDesignAfterDraft.Document);
        Assert.False(brideDesignAfterDraft.EffectivePublished);

        var groomDesignStillInherited = await Read<InvitationDesignDto>(await owner.GetAsync($"{root}/receptions/{groom.Id}/invitation-design"));
        Assert.True(groomDesignStillInherited.EffectivePublished);

        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[brideGuest.Id]}")).StatusCode);
        var brideExportBlocked = await owner.PostAsJsonAsync($"{root}/receptions/{bride.Id}/invitations/print-cards", new ExportPrintedInvitationCards());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, brideExportBlocked.StatusCode);
        Assert.Equal("INVITATION_NOT_PUBLISHED", (await brideExportBlocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[groomGuest.Id]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync($"{root}/receptions/{groom.Id}/invitations/print-cards", new ExportPrintedInvitationCards())).StatusCode);

        // 3. Publish Bride's reception-specific design: both public invitation and print-cards succeed (200 OK)
        var publishedBrideDesign = await Read<InvitationDesignDto>(
            await owner.PostAsJsonAsync($"{root}/receptions/{bride.Id}/invitation-design/publish", new PublishInvitationDesign(brideDraft.Version, 0)));
        Assert.Equal("PUBLISHED", publishedBrideDesign.Status);
        Assert.True(publishedBrideDesign.EffectivePublished);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[brideGuest.Id]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync($"{root}/receptions/{bride.Id}/invitations/print-cards", new ExportPrintedInvitationCards())).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ReceptionScopedCoHostReadsInheritedEffectivePublishedAndExportsPrintCardsWithoutRootDesignAccess() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(
            db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-rec-cohost-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "print-rec-cohost-member");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-rec-cohost-inherited");
        var root = $"/api/weddings/{wedding.Id}";

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.GROOM)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.BRIDE)));

        using var guestReq = new HttpRequestMessage(HttpMethod.Post, $"{root}/receptions/{groom.Id}/guest-planning/guests")
        {
            Content = JsonContent.Create(new CreatePlanningGuest("Khách Nhà Trai", Group: GuestGroupKind.FRIENDS, Phone: "0906000001"))
        };
        guestReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var groomGuest = await Read<PlanningGuestDto>(await owner.SendAsync(guestReq), HttpStatusCode.Created);

        // Invite co-host scoped ONLY to groom reception (WeddingMember.ReceptionGrantsJson != null, no unscoped wedding-level grants)
        var cohostAccount = (await cohost.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var inviteResp = await owner.PostAsJsonAsync(
            $"{root}/co-host-invitations",
            new CreateCoHostInvitationInput(
                cohostAccount.Email,
                [new CoHostPermissionScopeInput("GUEST_VIEW", [], WeddingWide: true, ReceptionId: groom.Id)]));
        Assert.Equal(HttpStatusCode.Accepted, inviteResp.StatusCode);
        var inviteToken = DatabaseApiFactory.GetInvitationToken(cohostAccount.Email);
        Assert.Equal(HttpStatusCode.NoContent, (await cohost.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = inviteToken })).StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var cohostStore = scope.ServiceProvider.GetRequiredService<ICoHostStore>();
            await cohostStore.UpdateScopesAsync(
                wedding.Id,
                cohostAccount.Id,
                [
                    new CoHostGrant(WeddingPermission.GUEST_VIEW, WeddingWide: true, [], groom.Id),
                    new CoHostGrant(WeddingPermission.INVITATION_SEND, WeddingWide: true, [], groom.Id)
                ],
                wedding.OwnerUserId,
                CancellationToken.None);
        }

        var member = await db.WeddingMembers.AsNoTracking()
            .SingleAsync(m => m.WeddingId == wedding.Id && m.UserId == cohostAccount.Id);
        Assert.NotNull(member.ReceptionGrantsJson);

        // Unscoped root invitation-design returns 403 Forbidden for reception-scoped co-host
        var rootDesignBefore = await cohost.GetAsync($"{root}/invitation-design");
        Assert.Equal(HttpStatusCode.Forbidden, rootDesignBefore.StatusCode);

        // Before publishing wedding-level design, groom reception design returns 200 OK with EffectivePublished == false
        var groomDesignBefore = await Read<InvitationDesignDto>(
            await cohost.GetAsync($"{root}/receptions/{groom.Id}/invitation-design"),
            HttpStatusCode.OK);
        Assert.Equal("DRAFT", groomDesignBefore.Status);
        Assert.Null(groomDesignBefore.Document);
        Assert.False(groomDesignBefore.EffectivePublished);

        // Publish wedding-level design (groom has no custom draft, so groom inherits wedding publication)
        var savedWeddingDesign = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp Chung Đã Xuất Bản"))));
        await Read<InvitationDesignDto>(
            await owner.PostAsJsonAsync($"{root}/invitation-design/publish", new PublishInvitationDesign(savedWeddingDesign.Version, 0)));

        // Unscoped root invitation-design is STILL 403 Forbidden, while reception-scoped invitation-design exposes EffectivePublished == true
        var rootDesignAfter = await cohost.GetAsync($"{root}/invitation-design");
        Assert.Equal(HttpStatusCode.Forbidden, rootDesignAfter.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cohost.GetAsync($"{root}/receptions/{bride.Id}/invitation-design")).StatusCode);

        var groomDesignAfter = await Read<InvitationDesignDto>(
            await cohost.GetAsync($"{root}/receptions/{groom.Id}/invitation-design"),
            HttpStatusCode.OK);
        Assert.Equal("DRAFT", groomDesignAfter.Status);
        Assert.Null(groomDesignAfter.Document);
        Assert.True(groomDesignAfter.EffectivePublished);

        // Co-host exports printed QR cards for groom reception without needing root design access
        var exported = await Read<PrintedInvitationCardBatchDto>(
            await cohost.PostAsJsonAsync($"{root}/receptions/{groom.Id}/invitations/print-cards", new ExportPrintedInvitationCards()),
            HttpStatusCode.OK);
        Assert.Equal([groomGuest.Id], exported.Cards.Select(c => c.GuestId).ToArray());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GroupScopedCoHostEnforcesFriendsScopeOnPrintCardsAndHandDelivery() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(
            db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-cohost-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "print-cohost-friends");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-cohost-scope");
        var root = $"/api/weddings/{wedding.Id}";

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.GROOM)));
        var groomDesign = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp Nhà Trai"))));
        await Read<InvitationDesignDto>(
            await owner.PostAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-design/publish", new PublishInvitationDesign(groomDesign.Version, 0)));

        async Task<PlanningGuestDto> CreateGuest(string name, GuestGroupKind group, string phone)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/receptions/{groom.Id}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(name, Group: group, Phone: phone))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request), HttpStatusCode.Created);
        }

        var friendGuest = await CreateGuest("Bạn Thân", GuestGroupKind.FRIENDS, "0904000001");
        var relativeGuest = await CreateGuest("Họ Hàng", GuestGroupKind.RELATIVES, "0904000002");

        // Invite co-host initially with GUEST_EDIT scoped to FRIENDS on groom reception
        var cohostAccount = (await cohost.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var inviteResp = await owner.PostAsJsonAsync(
            $"{root}/co-host-invitations",
            new CreateCoHostInvitationInput(
                cohostAccount.Email,
                [new CoHostPermissionScopeInput("GUEST_EDIT", [GuestGroupKind.FRIENDS], WeddingWide: false, ReceptionId: groom.Id)]));
        Assert.Equal(HttpStatusCode.Accepted, inviteResp.StatusCode);
        var inviteToken = DatabaseApiFactory.GetInvitationToken(cohostAccount.Email);
        Assert.Equal(HttpStatusCode.NoContent, (await cohost.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = inviteToken })).StatusCode);

        var invitationsPath = $"{root}/receptions/{groom.Id}/invitations";

        // 1. With GUEST_EDIT only (FRIENDS): hand-delivery succeeds on FRIENDS, 403 on RELATIVES, and print-cards is 403 (requires INVITATION_SEND)
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await cohost.PostAsJsonAsync($"{invitationsPath}/print-cards", new ExportPrintedInvitationCards())).StatusCode);
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await cohost.PutAsJsonAsync($"{invitationsPath}/hand-delivery", new SetInvitationHandDelivery([relativeGuest.Id], true))).StatusCode);
        var editHandOk = await Read<InvitationHandDeliveryResultDto>(
            await cohost.PutAsJsonAsync($"{invitationsPath}/hand-delivery", new SetInvitationHandDelivery([friendGuest.Id], true)),
            HttpStatusCode.OK);
        Assert.Equal(1, editHandOk.UpdatedCount);

        // 2. Grant INVITATION_SEND scoped to FRIENDS on groom reception:
        //    - print-cards with GuestIds: null returns ONLY FRIENDS cards
        //    - print-cards or hand-delivery with RELATIVES GuestId returns 403 Forbidden
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var cohostStore = scope.ServiceProvider.GetRequiredService<ICoHostStore>();
            await cohostStore.UpdateScopesAsync(
                wedding.Id,
                cohostAccount.Id,
                [new CoHostGrant(WeddingPermission.INVITATION_SEND, WeddingWide: false, [GuestGroupKind.FRIENDS], groom.Id)],
                wedding.OwnerUserId,
                CancellationToken.None);
        }

        var forbiddenPrint = await cohost.PostAsJsonAsync(
            $"{invitationsPath}/print-cards",
            new ExportPrintedInvitationCards(GuestIds: [relativeGuest.Id]));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenPrint.StatusCode);

        var forbiddenHand = await cohost.PutAsJsonAsync(
            $"{invitationsPath}/hand-delivery",
            new SetInvitationHandDelivery([relativeGuest.Id], false));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenHand.StatusCode);

        var scopedExport = await Read<PrintedInvitationCardBatchDto>(
            await cohost.PostAsJsonAsync($"{invitationsPath}/print-cards", new ExportPrintedInvitationCards(GuestIds: null)),
            HttpStatusCode.OK);
        Assert.Equal([friendGuest.Id], scopedExport.Cards.Select(c => c.GuestId).ToArray());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task HandDeliveryToggleMarksPreservesTimestampUnmarksAuditsIsolatesReceptionsAndCoexistsWithOnlineDelivery() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(
            db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "hand-toggle-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "hand-toggle-test");
        var root = $"/api/weddings/{wedding.Id}";

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.GROOM)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.BRIDE)));

        async Task<PlanningGuestDto> CreateGuest(Guid receptionId, string name, string phone, string email)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/receptions/{receptionId}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(name, Phone: phone, Email: email))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request), HttpStatusCode.Created);
        }

        var handOnlyGuest = await CreateGuest(groom.Id, "Khách Giao Tận Tay", "0905000001", "hand@example.test");
        var dualGuest = await CreateGuest(groom.Id, "Khách Vừa Online Vừa Thiệp Giấy", "0905000002", "dual@example.test");
        var untouchedGuest = await CreateGuest(groom.Id, "Khách Chưa Giao", "0905000003", "untouched@example.test");
        var brideGuest = await CreateGuest(bride.Id, "Khách Tiệc Nhà Gái", "0905000004", "bride@example.test");

        // Record an online SENT job for dualGuest on Groom reception
        var now = DateTimeOffset.UtcNow;
        var batch = new InvitationSendBatch
        {
            Id = Guid.NewGuid(),
            WeddingId = wedding.Id,
            RequestedBy = wedding.OwnerUserId,
            IdempotencyKey = Guid.NewGuid().ToString(),
            RequestHash = "dual-online-hash",
            Subject = "Thiệp mời",
            ContentTemplate = "{{GuestName}}",
            Channels = "EMAIL",
            CreatedAt = now
        };
        db.InvitationSendBatches.Add(batch);
        db.Entry(batch).Property("ReceptionId").CurrentValue = groom.Id;
        var job = new InvitationSendJob
        {
            Id = Guid.NewGuid(),
            BatchId = batch.Id,
            WeddingId = wedding.Id,
            ReceptionInvitationId = dualGuest.Id,
            Channel = "EMAIL",
            Recipient = "dual@example.test",
            Subject = "Thiệp mời",
            Content = "Mời bạn",
            RsvpLink = "https://localhost/rsvp",
            QrLink = "https://localhost/qr",
            Status = "SENT",
            AttemptCount = 1,
            NextAttemptAt = now,
            SentAt = now,
            CreatedAt = now
        };
        db.InvitationSendJobs.Add(job);
        db.Entry(job).Property("ReceptionId").CurrentValue = groom.Id;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var jobsCountBefore = await db.InvitationSendJobs.IgnoreQueryFilters().CountAsync();
        var planBefore = (await owner.GetFromJsonAsync<WeddingPlanDto>($"{root}/plan"))!;

        var groomHandPath = $"{root}/receptions/{groom.Id}/invitations/hand-delivery";
        var planningPath = $"{root}/guest-planning";

        // 1. Foreign reception GuestId returns 404 GUEST_NOT_FOUND
        var wrongReceptionResp = await owner.PutAsJsonAsync(groomHandPath, new SetInvitationHandDelivery([brideGuest.Id], true));
        Assert.Equal(HttpStatusCode.NotFound, wrongReceptionResp.StatusCode);
        Assert.Equal("GUEST_NOT_FOUND", (await wrongReceptionResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // 2. Mark handOnlyGuest (with duplicate IDs in payload to verify deduplication)
        var firstMark = await Read<InvitationHandDeliveryResultDto>(
            await owner.PutAsJsonAsync(groomHandPath, new SetInvitationHandDelivery([handOnlyGuest.Id, handOnlyGuest.Id], true)),
            HttpStatusCode.OK);
        Assert.Equal(1, firstMark.UpdatedCount);
        Assert.True(firstMark.Delivered);
        Assert.NotNull(firstMark.HandDeliveredAt);

        // 3. Idempotent re-mark preserves original HandDeliveredAt timestamp
        await Task.Delay(25);
        var secondMark = await Read<InvitationHandDeliveryResultDto>(
            await owner.PutAsJsonAsync(groomHandPath, new SetInvitationHandDelivery([handOnlyGuest.Id], true)),
            HttpStatusCode.OK);
        Assert.Equal(1, secondMark.UpdatedCount);
        Assert.True(secondMark.Delivered);
        Assert.Equal(firstMark.HandDeliveredAt, secondMark.HandDeliveredAt);

        // 4. Mark dualGuest (who ALREADY has online SENT) as hand-delivered too:
        //    Verify dualGuest appears in BOTH delivery=DELIVERY_ONLINE and delivery=DELIVERY_HAND, and NOT in delivery=DELIVERY_NONE
        var dualMark = await Read<InvitationHandDeliveryResultDto>(
            await owner.PutAsJsonAsync(groomHandPath, new SetInvitationHandDelivery([dualGuest.Id], true)),
            HttpStatusCode.OK);
        Assert.True(dualMark.Delivered);

        var onlineFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planningPath}/wedding-guests?receptionId={groom.Id}&delivery=DELIVERY_ONLINE"))!;
        Assert.Contains(dualGuest.PartyId!.Value, onlineFiltered.Items.Select(x => x.Id));

        var handFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planningPath}/wedding-guests?receptionId={groom.Id}&delivery=DELIVERY_HAND"))!;
        Assert.Equal(
            new[] { handOnlyGuest.PartyId!.Value, dualGuest.PartyId!.Value }.Order(),
            handFiltered.Items.Select(x => x.Id).Order());
        var handOnlyStatus = handFiltered.Items
            .Single(x => x.Id == handOnlyGuest.PartyId)
            .Receptions.Single(r => r.ReceptionId == groom.Id);
        Assert.True(handOnlyStatus.HandDelivered);
        Assert.Equal(firstMark.HandDeliveredAt, handOnlyStatus.HandDeliveredAt);

        var noneFiltered = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planningPath}/wedding-guests?receptionId={groom.Id}&delivery=DELIVERY_NONE"))!;
        Assert.DoesNotContain(dualGuest.PartyId!.Value, noneFiltered.Items.Select(x => x.Id));
        Assert.Equal([untouchedGuest.PartyId!.Value], noneFiltered.Items.Select(x => x.Id));

        // 5. Unmark handOnlyGuest (Delivered: false)
        var unmark = await Read<InvitationHandDeliveryResultDto>(
            await owner.PutAsJsonAsync(groomHandPath, new SetInvitationHandDelivery([handOnlyGuest.Id], false)),
            HttpStatusCode.OK);
        Assert.Equal(1, unmark.UpdatedCount);
        Assert.False(unmark.Delivered);
        Assert.Null(unmark.HandDeliveredAt);

        var afterUnmarkHand = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planningPath}/wedding-guests?receptionId={groom.Id}&delivery=DELIVERY_HAND"))!;
        Assert.Equal([dualGuest.PartyId!.Value], afterUnmarkHand.Items.Select(x => x.Id));

        var afterUnmarkNone = (await owner.GetFromJsonAsync<WeddingGuestListPage>(
            $"{planningPath}/wedding-guests?receptionId={groom.Id}&delivery=DELIVERY_NONE"))!;
        Assert.Equal(
            new[] { handOnlyGuest.PartyId!.Value, untouchedGuest.PartyId!.Value }.Order(),
            afterUnmarkNone.Items.Select(x => x.Id).Order());

        // 6. Audit logs recorded and zero invitation_send_jobs / email / SMS quotas consumed
        var handAudits = await db.AuditLogs.AsNoTracking()
            .Where(a => a.WeddingId == wedding.Id && a.Action == "INVITATION_HAND_DELIVERY_UPDATED")
            .OrderBy(a => a.CreatedAt)
            .ToListAsync();
        Assert.Equal(4, handAudits.Count);
        Assert.All(handAudits, a =>
        {
            Assert.Equal("wedding_receptions", a.EntityType);
            Assert.Equal(groom.Id, a.EntityId);
            Assert.Equal(wedding.OwnerUserId, a.ActorUserId);
        });
        using (var lastAuditMeta = JsonDocument.Parse(handAudits[^1].Metadata!))
        {
            Assert.False(lastAuditMeta.RootElement.GetProperty("delivered").GetBoolean());
            Assert.Equal(1, lastAuditMeta.RootElement.GetProperty("count").GetInt32());
        }

        Assert.Equal(jobsCountBefore, await db.InvitationSendJobs.IgnoreQueryFilters().CountAsync());
        var planAfter = (await owner.GetFromJsonAsync<WeddingPlanDto>($"{root}/plan"))!;
        Assert.Equal(planBefore.Usage.EmailInvites, planAfter.Usage.EmailInvites);
        Assert.Equal(planBefore.Usage.SmsInvites, planAfter.Usage.SmsInvites);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DesignPreviewAndExportReturnEffectivePublishedSnapshotAndRenderedWordingWithoutLeakingUnpublishedDrafts() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(
            db.Database.GetConnectionString()!,
            additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "print-design-preview-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "print-design-preview-cohost");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "print-design-preview-test");
        var root = $"/api/weddings/{wedding.Id}";

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.GROOM)));
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync(root + "/receptions", new CreateReception(WeddingReceptionType.BRIDE)));

        async Task<PlanningGuestDto> CreateGuest(Guid receptionId, string name, string? honorific, GuestGroupKind group, string phone)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/receptions/{receptionId}/guest-planning/guests")
            {
                Content = JsonContent.Create(new CreatePlanningGuest(name, Honorific: honorific, Group: group, Phone: phone))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request), HttpStatusCode.Created);
        }

        var elderGuest = await CreateGuest(groom.Id, "Nguyễn Văn An", "Bác", GuestGroupKind.RELATIVES, "0907000001");
        var friendGuest = await CreateGuest(groom.Id, "Phạm Hoàng Bình", "Bạn", GuestGroupKind.FRIENDS, "0907000002");
        var brideGuest = await CreateGuest(bride.Id, "Trần Thị Cúc", "Bác", GuestGroupKind.RELATIVES, "0907000003");

        // Clear elderGuest tokens so we can prove design-preview never mints tokens or writes export audit logs.
        await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .Where(x => x.Id == elderGuest.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InvitationToken, (string?)null));
        await db.Set<Party>()
            .Where(x => x.Id == elderGuest.PartyId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.InvitationToken, (string?)null));

        static string ReadDesignTitle(JsonElement doc) =>
            doc.GetProperty("nodes").GetProperty("ROOT").GetProperty("props").GetProperty("title").GetString()!;

        var groomPreviewPath = $"{root}/receptions/{groom.Id}/invitations/print-cards/design-preview";
        var bridePreviewPath = $"{root}/receptions/{bride.Id}/invitations/print-cards/design-preview";
        var groomExportPath = $"{root}/receptions/{groom.Id}/invitations/print-cards";
        var brideExportPath = $"{root}/receptions/{bride.Id}/invitations/print-cards";

        // 1. Before publish: design-preview returns 200 OK with Published == false, Document == null, WordingPresets empty
        var unpublishedResp = await owner.GetAsync(groomPreviewPath);
        Assert.Equal(HttpStatusCode.OK, unpublishedResp.StatusCode);
        Assert.True(unpublishedResp.Headers.CacheControl?.NoStore == true, "Expected Cache-Control: no-store on design-preview response.");
        var unpublishedPreview = await Read<PrintedInvitationDesignPreviewDto>(unpublishedResp);
        Assert.Equal(wedding.Id, unpublishedPreview.WeddingId);
        Assert.Equal(groom.Id, unpublishedPreview.ReceptionId);
        Assert.False(unpublishedPreview.Published);
        Assert.Null(unpublishedPreview.Document);
        Assert.Empty(unpublishedPreview.WordingPresets);

        // 2. Publish wedding-level design with custom wording presets ("Bác" -> "chúng cháu", "Bạn" -> "chúng mình")
        var weddingPresets = InvitationWording.Defaults().ToArray();
        weddingPresets[1] = weddingPresets[1] with
        {
            SenderPronoun = "chúng cháu",
            Content = "Kính mời {{recipientLabel}} tới dự tiệc cưới cùng {{senderPronoun}}."
        };
        weddingPresets[3] = weddingPresets[3] with
        {
            SenderPronoun = "chúng mình",
            Content = "Mời {{recipientLabel}} ghé chung vui với {{senderPronoun}} nhé!"
        };
        var savedWeddingWording = await Read<WordingSettingsDto>(
            await owner.PutAsJsonAsync($"{root}/invitation-wording", new SaveWordingSettings(0, weddingPresets)));
        var savedWeddingDesign = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Thiệp Cưới Chung V1"))));
        var publishedWeddingDesign = await Read<InvitationDesignDto>(
            await owner.PostAsJsonAsync($"{root}/invitation-design/publish", new PublishInvitationDesign(savedWeddingDesign.Version, savedWeddingWording.Version)));

        var groomInheritedPreview = await Read<PrintedInvitationDesignPreviewDto>(await owner.GetAsync(groomPreviewPath), HttpStatusCode.OK);
        Assert.True(groomInheritedPreview.Published);
        Assert.NotNull(groomInheritedPreview.Document);
        Assert.Equal("Thiệp Cưới Chung V1", ReadDesignTitle(groomInheritedPreview.Document!.Value));
        Assert.Contains(groomInheritedPreview.WordingPresets, p => p.SenderPronoun == "chúng cháu" && p.Content.Contains("tới dự tiệc cưới cùng", StringComparison.Ordinal));

        var brideInheritedPreview = await Read<PrintedInvitationDesignPreviewDto>(await owner.GetAsync(bridePreviewPath), HttpStatusCode.OK);
        Assert.True(brideInheritedPreview.Published);
        Assert.NotNull(brideInheritedPreview.Document);
        Assert.Equal("Thiệp Cưới Chung V1", ReadDesignTitle(brideInheritedPreview.Document!.Value));

        // Verify 0 tokens minted and 0 INVITATION_PRINT_CARDS_EXPORTED audit logs written by design-preview
        var elderTokenAfterPreview = await db.Set<ReceptionInvitation>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(x => x.Id == elderGuest.Id)
            .Select(x => x.InvitationToken)
            .SingleAsync();
        Assert.Null(elderTokenAfterPreview);
        Assert.Equal(0, await db.AuditLogs.AsNoTracking().CountAsync(a =>
            a.WeddingId == wedding.Id && a.Action == "INVITATION_PRINT_CARDS_EXPORTED"));

        // 3. Save a new UNPUBLISHED wedding-level draft edit (and unpublished wording edit):
        //    bride (no reception draft) design-preview and POST /print-cards still return the PUBLISHED wedding snapshot!
        await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/invitation-design", new SaveInvitationDesign(publishedWeddingDesign.Version, PublicationLifecycleTests.Design("Nháp Chung Chưa Publish V2"))));
        var unpublishedWeddingPresets = weddingPresets.Select(p => p with { Content = "NHÁP CHƯA PUBLISH {{recipientLabel}}" }).ToArray();
        await Read<WordingSettingsDto>(
            await owner.PutAsJsonAsync($"{root}/invitation-wording", new SaveWordingSettings(savedWeddingWording.Version, unpublishedWeddingPresets)));

        var brideAfterUnpublishedWeddingDraft = await Read<PrintedInvitationDesignPreviewDto>(await owner.GetAsync(bridePreviewPath), HttpStatusCode.OK);
        Assert.True(brideAfterUnpublishedWeddingDraft.Published);
        Assert.Equal("Thiệp Cưới Chung V1", ReadDesignTitle(brideAfterUnpublishedWeddingDraft.Document!.Value));
        Assert.DoesNotContain(brideAfterUnpublishedWeddingDraft.WordingPresets, p => p.Content.Contains("NHÁP CHƯA PUBLISH", StringComparison.Ordinal));

        var brideBatch = await Read<PrintedInvitationCardBatchDto>(
            await owner.PostAsJsonAsync(brideExportPath, new ExportPrintedInvitationCards()),
            HttpStatusCode.OK);
        Assert.Equal("Thiệp Cưới Chung V1", ReadDesignTitle(brideBatch.Document));
        var brideCard = Assert.Single(brideBatch.Cards);
        Assert.Equal(brideGuest.Id, brideCard.GuestId);
        Assert.Equal("bác Trần Thị Cúc", brideCard.RecipientLabel);
        Assert.Equal("Kính mời bác Trần Thị Cúc tới dự tiệc cưới cùng chúng cháu.", brideCard.WordingContent);

        // 4. Save a new UNPUBLISHED reception-level draft on groom (never published custom reception design):
        //    groom design-preview returns Published == false and POST /print-cards returns 422 INVITATION_NOT_PUBLISHED
        var groomDraftV1 = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Nháp Riêng Nhà Trai V1"))));
        var groomUnpublishedPreview = await Read<PrintedInvitationDesignPreviewDto>(await owner.GetAsync(groomPreviewPath), HttpStatusCode.OK);
        Assert.False(groomUnpublishedPreview.Published);
        Assert.Null(groomUnpublishedPreview.Document);
        Assert.Empty(groomUnpublishedPreview.WordingPresets);

        var groomBlockedExport = await owner.PostAsJsonAsync(groomExportPath, new ExportPrintedInvitationCards());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, groomBlockedExport.StatusCode);
        Assert.Equal("INVITATION_NOT_PUBLISHED", (await groomBlockedExport.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // 5. Publish groom's custom reception design & reception wording, then save another UNPUBLISHED edit to groom's draft:
        //    Both groom design-preview and POST /print-cards return groom's PUBLISHED Document and rendered per-guest wording!
        var groomPresets = InvitationWording.Defaults().ToArray();
        groomPresets[1] = groomPresets[1] with
        {
            SenderPronoun = "chúng cháu",
            Content = "Nhà trai trân trọng kính mời {{recipientLabel}} dự tiệc cùng {{senderPronoun}}."
        };
        groomPresets[3] = groomPresets[3] with
        {
            SenderPronoun = "chúng mình",
            Content = "Nhà trai thân mời {{recipientLabel}} đến chung vui cùng {{senderPronoun}}!"
        };
        var savedGroomWording = await Read<WordingSettingsDto>(
            await owner.PutAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-wording", new SaveWordingSettings(0, groomPresets)));
        var groomPublishedTarget = await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-design", new SaveInvitationDesign(groomDraftV1.Version, PublicationLifecycleTests.Design("Thiệp Nhà Trai Đã Publish V1"))));
        var publishedGroomDesign = await Read<InvitationDesignDto>(
            await owner.PostAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-design/publish", new PublishInvitationDesign(groomPublishedTarget.Version, savedGroomWording.Version)));

        // Newer unpublished edits on groom reception draft & wording
        await Read<InvitationDesignDto>(
            await owner.PutAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-design", new SaveInvitationDesign(publishedGroomDesign.Version, PublicationLifecycleTests.Design("Nháp Nhà Trai Chưa Publish V2"))));
        var unpublishedGroomPresets = groomPresets.Select(p => p with { Content = "NHÁP NHÀ TRAI CHƯA PUBLISH {{recipientLabel}}" }).ToArray();
        await Read<WordingSettingsDto>(
            await owner.PutAsJsonAsync($"{root}/receptions/{groom.Id}/invitation-wording", new SaveWordingSettings(savedGroomWording.Version, unpublishedGroomPresets)));

        var groomPublishedPreview = await Read<PrintedInvitationDesignPreviewDto>(await owner.GetAsync(groomPreviewPath), HttpStatusCode.OK);
        Assert.True(groomPublishedPreview.Published);
        Assert.NotNull(groomPublishedPreview.Document);
        Assert.Equal("Thiệp Nhà Trai Đã Publish V1", ReadDesignTitle(groomPublishedPreview.Document!.Value));
        Assert.DoesNotContain(groomPublishedPreview.WordingPresets, p => p.Content.Contains("NHÁP NHÀ TRAI CHƯA PUBLISH", StringComparison.Ordinal));

        var groomBatch = await Read<PrintedInvitationCardBatchDto>(
            await owner.PostAsJsonAsync(groomExportPath, new ExportPrintedInvitationCards()),
            HttpStatusCode.OK);
        Assert.Equal("Thiệp Nhà Trai Đã Publish V1", ReadDesignTitle(groomBatch.Document));
        Assert.Equal(2, groomBatch.Cards.Count);

        var elderCard = groomBatch.Cards.Single(c => c.GuestId == elderGuest.Id);
        Assert.Equal("bác Nguyễn Văn An", elderCard.RecipientLabel);
        Assert.Equal("Nhà trai trân trọng kính mời bác Nguyễn Văn An dự tiệc cùng chúng cháu.", elderCard.WordingContent);

        var friendCard = groomBatch.Cards.Single(c => c.GuestId == friendGuest.Id);
        Assert.Equal("bạn Phạm Hoàng Bình", friendCard.RecipientLabel);
        Assert.Equal("Nhà trai thân mời bạn Phạm Hoàng Bình đến chung vui cùng chúng mình!", friendCard.WordingContent);

        // 6. Reception-scoped co-host with INVITATION_SEND only on groom (and GUEST_VIEW on bride)
        //    gets 200 OK on groom design-preview and 403 WEDDING_ACCESS_DENIED on bride design-preview.
        var cohostAccount = (await cohost.GetFromJsonAsync<AccountDto>("/api/auth/me"))!;
        var inviteResp = await owner.PostAsJsonAsync(
            $"{root}/co-host-invitations",
            new CreateCoHostInvitationInput(
                cohostAccount.Email,
                [new CoHostPermissionScopeInput("GUEST_VIEW", [], WeddingWide: true, ReceptionId: groom.Id)]));
        Assert.Equal(HttpStatusCode.Accepted, inviteResp.StatusCode);
        var inviteToken = DatabaseApiFactory.GetInvitationToken(cohostAccount.Email);
        Assert.Equal(HttpStatusCode.NoContent, (await cohost.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = inviteToken })).StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var cohostStore = scope.ServiceProvider.GetRequiredService<ICoHostStore>();
            await cohostStore.UpdateScopesAsync(
                wedding.Id,
                cohostAccount.Id,
                [
                    new CoHostGrant(WeddingPermission.INVITATION_SEND, WeddingWide: true, [], groom.Id),
                    new CoHostGrant(WeddingPermission.GUEST_VIEW, WeddingWide: true, [], bride.Id)
                ],
                wedding.OwnerUserId,
                CancellationToken.None);
        }

        var cohostGroomPreview = await Read<PrintedInvitationDesignPreviewDto>(await cohost.GetAsync(groomPreviewPath), HttpStatusCode.OK);
        Assert.True(cohostGroomPreview.Published);
        Assert.Equal("Thiệp Nhà Trai Đã Publish V1", ReadDesignTitle(cohostGroomPreview.Document!.Value));

        var cohostBrideResp = await cohost.GetAsync(bridePreviewPath);
        Assert.Equal(HttpStatusCode.Forbidden, cohostBrideResp.StatusCode);
        var cohostBrideError = await cohostBrideResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("WEDDING_ACCESS_DENIED", cohostBrideError.GetProperty("code").GetString());
    });

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode? expected = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (expected.HasValue)
            Assert.True(response.StatusCode == expected.Value, $"Expected {(int)expected.Value} ({expected.Value}), got {(int)response.StatusCode} ({response.StatusCode}): {body}");
        else
            Assert.True(response.IsSuccessStatusCode, $"Expected 2xx success, got {(int)response.StatusCode} ({response.StatusCode}): {body}");
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}

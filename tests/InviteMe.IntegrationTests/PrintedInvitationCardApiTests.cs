using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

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

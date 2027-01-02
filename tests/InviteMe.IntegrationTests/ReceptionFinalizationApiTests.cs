using System.Net;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionFinalizationApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task FinalizeLocksTargetReceptionOnlyAndComputesAccurateSummary() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

        using var owner = await CoHostPermissionTests.SignIn(factory, "reception-finalize-owner");
        using var outsider = await CoHostPermissionTests.SignIn(factory, "reception-finalize-outsider");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "finalize-wedding");

        var basePath = $"/api/weddings/{wedding.Id}/receptions";
        var groomRes = await owner.PostAsJsonAsync(basePath, new CreateReception(
            "Tiệc nhà trai",
            DateTimeOffset.UtcNow.AddDays(5),
            DateTimeOffset.UtcNow.AddDays(5).AddHours(3),
            "Asia/Ho_Chi_Minh",
            "White Palace",
            "194 Hoàng Văn Thụ",
            null,
            200));
        Assert.Equal(HttpStatusCode.Created, groomRes.StatusCode);
        var groom = (await groomRes.Content.ReadFromJsonAsync<ReceptionDto>())!;
        var policy = new ReceptionRsvpPolicy { WeddingId = wedding.Id, ReceptionId = groom.Id };
        policy.Update(ReceptionRsvpPolicy.CheckInOptional, false);
        db.Add(policy);
        await db.SaveChangesAsync();


        var openRsvpRes = await owner.PutAsJsonAsync($"{basePath}/{groom.Id}/rsvp-window",
            new SetReceptionRsvp(groom.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false));
        Assert.Equal(HttpStatusCode.OK, openRsvpRes.StatusCode);
        groom = (await openRsvpRes.Content.ReadFromJsonAsync<ReceptionDto>())!;

        var brideRes = await owner.PostAsJsonAsync(basePath, new CreateReception(
            "Tiệc nhà gái",
            DateTimeOffset.UtcNow.AddDays(10),
            DateTimeOffset.UtcNow.AddDays(10).AddHours(3),
            "Asia/Ho_Chi_Minh",
            "Gem Center",
            "8 Nguyễn Bỉnh Khiêm",
            null,
            180));
        Assert.Equal(HttpStatusCode.Created, brideRes.StatusCode);
        var bride = (await brideRes.Content.ReadFromJsonAsync<ReceptionDto>())!;

        // Seed operational data on Groom reception via real APIs
        var groomPlanningPath = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}/guest-planning";
        var import = new HttpRequestMessage(HttpMethod.Post, groomPlanningPath + "/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new PlanningRow(2, "Nguyễn Văn An", "Anh", "GROOM", Group: GuestGroupKind.FAMILY, Phone: "0901111111").Named(2)]))
        };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, (await owner.SendCheckedImportAsync(import)).StatusCode);

        var inv = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.WeddingId == wedding.Id);
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Created,
            (await anonymous.PostAsJsonAsync($"/api/rsvp/{inv.InvitationToken}", new SubmitRsvp(0, "ATTENDING", 2))).StatusCode);

        var planRes = await owner.PatchAsJsonAsync(groomPlanningPath + "/seating-plan",
            new ChangePlanningSeating(0, "CREATE_TABLE", Name: "VIP 1", Capacity: 10));
        Assert.Equal(HttpStatusCode.OK, planRes.StatusCode);
        var plan = (await planRes.Content.ReadFromJsonAsync<PlanningSeatingDto>())!;
        var anPlaces = plan.Places.Where(x => x.ReceptionInvitationId == inv.Id).OrderBy(x => x.Position).Select(x => x.Id).ToList();

        var moveRes = await owner.PatchAsJsonAsync(groomPlanningPath + "/seating-plan",
            new ChangePlanningSeating(plan.Version, "MOVE_PLACES", plan.Tables.Single().Id, GuestIds: [anPlaces[0]]));
        Assert.Equal(HttpStatusCode.OK, moveRes.StatusCode);

        var checkInRes = await owner.PostAsJsonAsync(groomPlanningPath + "/check-ins",
            new CheckInGuests(inv.InvitationToken, null, [anPlaces[0]]));
        Assert.Equal(HttpStatusCode.OK, checkInRes.StatusCode);

        var officialArrival = new ReceptionArrivalRecord
        {
            Id = Guid.NewGuid(),
            WeddingId = wedding.Id,
            ReceptionId = groom.Id,
            GuestName = "Nguyễn Văn An",
            PeopleCount = 1,
            ArrivedAt = DateTimeOffset.UtcNow,
            RecordedBy = wedding.OwnerUserId,
            Status = ReceptionArrivalRecord.Official,
            LinkedReceptionInvitationId = inv.Id,
            OfficialGuestIds = [anPlaces[0]],
            DecidedBy = wedding.OwnerUserId,
            DecidedAt = DateTimeOffset.UtcNow,
        };
        var exceptionArrival = new ReceptionArrivalRecord
        {
            Id = Guid.NewGuid(),
            WeddingId = wedding.Id,
            ReceptionId = groom.Id,
            GuestName = "Khách phát sinh",
            PeopleCount = 2,
            ArrivedAt = DateTimeOffset.UtcNow,
            RecordedBy = wedding.OwnerUserId,
            Status = ReceptionArrivalRecord.ExceptionEntry,
            Note = "Gia đình xác nhận cho vào",
            DecidedBy = wedding.OwnerUserId,
            DecidedAt = DateTimeOffset.UtcNow,
        };
        var waitingArrival = new ReceptionArrivalRecord
        {
            Id = Guid.NewGuid(),
            WeddingId = wedding.Id,
            ReceptionId = groom.Id,
            GuestName = "Khách chờ quầy",
            PeopleCount = 1,
            ArrivedAt = DateTimeOffset.UtcNow,
            RecordedBy = wedding.OwnerUserId,
            Status = ReceptionArrivalRecord.Waiting,
        };
        var gift = Gift.Recorded(wedding.Id, inv.Id, "Nguyễn Văn An", Gift.Cash, 1_000_000, null,
            wedding.OwnerUserId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow).RecordedAtReception(groom.Id);

        db.AddRange(officialArrival, exceptionArrival, waitingArrival, gift);
        await db.SaveChangesAsync();

        // 1. Preview returns pending arrival
        var preview = await owner.GetFromJsonAsync<ReceptionFinalizationPreviewDto>($"{basePath}/{groom.Id}/finalization-preview");
        Assert.NotNull(preview);
        Assert.Equal((1, 1), (preview.PendingArrivalRecords, preview.PendingArrivalPeople));

        // 2. Non-owner / outsider is forbidden
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync($"{basePath}/{groom.Id}/finalize", new FinalizeReception(groom.Version))).StatusCode);

        // 3. Stale ExpectedVersion returns 409 Conflict
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"{basePath}/{groom.Id}/finalize", new FinalizeReception(groom.Version + 99))).StatusCode);

        // 4. Finalize succeeds
        var finalizeRes = await owner.PostAsJsonAsync($"{basePath}/{groom.Id}/finalize", new FinalizeReception(groom.Version));
        Assert.Equal(HttpStatusCode.OK, finalizeRes.StatusCode);
        var finalized = (await finalizeRes.Content.ReadFromJsonAsync<ReceptionDto>())!;
        Assert.Equal(WeddingReceptionStatus.FINALIZED, finalized.Status);
        Assert.NotNull(finalized.FinalizedAt);
        Assert.Equal(wedding.OwnerUserId, finalized.FinalizedBy);
        Assert.True(await db.AuditLogs.AnyAsync(a => a.WeddingId == wedding.Id && a.Action == "RECEPTION_FINALIZED" && a.EntityId == groom.Id));

        // 5. Re-finalizing returns 422
        Assert.Equal((HttpStatusCode)422, (await owner.PostAsJsonAsync($"{basePath}/{groom.Id}/finalize", new FinalizeReception(finalized.Version))).StatusCode);

        // 6. Mutations on FINALIZED Groom reception are blocked (422 RECEPTION_FINALIZED)
        var updateGroomRes = await owner.PutAsJsonAsync($"{basePath}/{groom.Id}", new UpdateReception(finalized.Version, finalized.Name, null, null, "Asia/Ho_Chi_Minh", "New Hall", null, null, 250));
        Assert.Equal((HttpStatusCode)422, updateGroomRes.StatusCode);

        var addGuestRes = await owner.PostAsJsonAsync($"{groomPlanningPath}/guests", new { recipientName = "Blocked Guest", invitedPlaces = 1 });
        Assert.Equal((HttpStatusCode)422, addGuestRes.StatusCode);

        var seatingRes = await owner.PatchAsJsonAsync($"{groomPlanningPath}/seating-plan", new ChangePlanningSeating(plan.Version + 1, "CREATE_TABLE", Name: "Blocked Table", Capacity: 10));
        Assert.Equal((HttpStatusCode)422, seatingRes.StatusCode);

        // 7. Bride reception remains ACTIVE and editable
        var updateBrideRes = await owner.PutAsJsonAsync($"{basePath}/{bride.Id}", new UpdateReception(bride.Version, bride.Name, bride.StartsAt, bride.EndsAt, "Asia/Ho_Chi_Minh", "Gem Center Updated", bride.VenueAddress, null, 190));
        Assert.Equal(HttpStatusCode.OK, updateBrideRes.StatusCode);

        // 8. Summary endpoint returns accurate, non-double-counted metrics
        var summary = await owner.GetFromJsonAsync<PostReceptionSummaryDto>($"{basePath}/{groom.Id}/summary");
        Assert.NotNull(summary);
        Assert.Equal(WeddingReceptionStatus.FINALIZED, summary.Reception.Status);
        Assert.Equal(2, summary.Overview.InvitedPlaces);
        Assert.Equal(2, summary.Overview.RsvpConfirmedPlaces);
        Assert.Equal(1, summary.Overview.CheckedInTotal);
        Assert.Equal(2, summary.Overview.ExceptionAdmittedPeople);
        Assert.Equal(3, summary.Overview.ActualEnteredTotal); // 1 check-in + 2 exception (OFFICIAL arrival excluded!)
        Assert.Equal(1, summary.CheckInAndArrival.ConvertedOfficialArrivalsExcluded);
        Assert.Equal(1_000_000m, summary.GiftSummary!.ConfirmedAmountVnd);
        Assert.Single(summary.SeatingAndCapacity.Tables);
        Assert.Equal(1, summary.SeatingAndCapacity.CheckedInWithAssignedSeat);
        Assert.Equal(2, summary.SeatingAndCapacity.CheckedInWithoutSeat); // 2 exception people have no seat assignment
        Assert.Equal(summary.Overview.ActualEnteredTotal, summary.SeatingAndCapacity.CheckedInWithAssignedSeat + summary.SeatingAndCapacity.CheckedInWithoutSeat);
        Assert.Equal(1, summary.SeatingAndCapacity.ActiveTablesWithCheckedIn);

        // 9. Desk staff (check-in + gift recording, no GIFT_VIEW) read the summary without any gift figures
        using var desk = await CoHostPermissionTests.SignIn(factory, "reception-finalize-desk");
        await CoHostPermissionTests.AddCoHostAsync(owner, desk, wedding.Id, "CHECKIN_MANAGE", "GIFT_RECORD");
        var deskResponse = await desk.GetAsync($"{basePath}/{groom.Id}/summary");
        Assert.Equal(HttpStatusCode.OK, deskResponse.StatusCode);
        Assert.DoesNotContain("1000000", await deskResponse.Content.ReadAsStringAsync());
        var deskSummary = (await deskResponse.Content.ReadFromJsonAsync<PostReceptionSummaryDto>())!;
        Assert.Null(deskSummary.GiftSummary);
        Assert.Equal(1, deskSummary.Overview.CheckedInTotal);

        // 10. Someone outside the wedding cannot open the summary at all
        Assert.False((await outsider.GetAsync($"{basePath}/{groom.Id}/summary")).IsSuccessStatusCode);
    });
}

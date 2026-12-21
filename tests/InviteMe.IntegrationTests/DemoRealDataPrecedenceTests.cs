using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace InviteMe.IntegrationTests;

public sealed class DemoRealDataPrecedenceTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RealDeskCheckInUpgradesDemoCheckInExcludesFromExceptionsAndLocksPolicy() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "demo-precedence-checkin");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-precedence-checkin");
        await PlanApiTests.UseBasicPlan(db, wedding.Id);

        var groom = await Read<ReceptionDto>(
            await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai")),
            HttpStatusCode.Created);
        var groomRoot = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}";
        await Read<ReceptionDto>(
            await owner.PutAsJsonAsync(groomRoot + "/rsvp-window",
                new SetReceptionRsvp(groom.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
            HttpStatusCode.OK);

        var invited = await CreateGuest(owner, wedding.Id, groom.Id, new("Nguyễn Minh Khang", ExpectedPeople: 1, Side: "GROOM"));
        var invitedToken = invited.InvitationPath!.Split('/')[^1];
        using var anonymous = factory.CreateHttpsClient();
        await Read<RsvpDto>(
            await anonymous.PostAsJsonAsync($"/api/rsvp/{invitedToken}", new SubmitRsvp(0, RsvpResponse.Attending, 1)),
            HttpStatusCode.Created);

        var place = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(s => s.InvitationId == invited.Id && s.ArchivedAt == null);
        await InsertDemoCheckIn(db, wedding.Id, groom.Id, invited.Id, place.Id, place.ParticipantId,
            wedding.OwnerUserId, CheckInMethod.Normal, RsvpResponse.Attending);

        var policyRow = await db.Set<ReceptionRsvpPolicy>().AsNoTracking()
            .SingleOrDefaultAsync(p => p.WeddingId == wedding.Id && p.ReceptionId == groom.Id);
        Assert.False(policyRow?.CheckInPolicyLocked ?? false);

        // 1. Summary counts the demo arrival in CheckedIn (1) but excludes it from CheckedInExceptions (0).
        var summary = await Read<CheckInSummaryDto>(
            await owner.GetAsync(groomRoot + "/guest-planning/check-ins/summary"),
            HttpStatusCode.OK);
        Assert.Equal(1, summary.CheckedIn);
        Assert.Equal(0, summary.CheckedInExceptions);

        // 2. Check-in Excel export succeeds and never leaks "[DEMO_CHECKIN_V1]" into any worksheet cell.
        var exportResponse = await owner.GetAsync(groomRoot + "/guest-planning/check-ins/export.xlsx");
        Assert.Equal(HttpStatusCode.OK, exportResponse.StatusCode);
        var excelBytes = await exportResponse.Content.ReadAsByteArrayAsync();
        using (var workbook = new XLWorkbook(new MemoryStream(excelBytes)))
        {
            foreach (var sheet in workbook.Worksheets)
            {
                foreach (var cell in sheet.CellsUsed())
                {
                    Assert.DoesNotContain(DemoMarkers.CheckIn, cell.GetFormattedString(), StringComparison.Ordinal);
                }
            }
        }

        // 3. Owner can still toggle AllowWalkIns while only demo check-in rows exist.
        var currentSettings = await Read<RsvpSettingsDto>(await owner.GetAsync(groomRoot + "/rsvp-settings"), HttpStatusCode.OK);
        var updatedSettings = await Read<RsvpSettingsDto>(
            await owner.PutAsJsonAsync(groomRoot + "/rsvp-settings",
                new SaveRsvpSettings(currentSettings.Version, currentSettings.PlusOneLimit, currentSettings.RsvpCheckInPolicy, AllowWalkIns: true)),
            HttpStatusCode.OK);
        Assert.True(updatedSettings.AllowWalkIns);

        // 4. Real desk check-in on the same PlaceId upgrades the demo row in place, clears ExceptionReason, audits GUEST_CHECKED_IN, and locks policy.
        var realCheckIn = await Read<CheckInResultDto>(
            await owner.PostAsJsonAsync(groomRoot + "/guest-planning/check-ins", new CheckInGuests(null, invited.Id, [place.Id])),
            HttpStatusCode.OK);
        Assert.Equal(CheckInOutcome.CheckedIn, Assert.Single(realCheckIn.Places).Result);

        var upgradedRow = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.PlaceId == place.Id);
        Assert.Null(upgradedRow.ExceptionReason);
        Assert.True(await db.AuditLogs.AsNoTracking().AnyAsync(x =>
            x.WeddingId == wedding.Id && x.EntityType == "guest_check_ins" && x.EntityId == place.Id && x.Action == "GUEST_CHECKED_IN"));

        // Repeating real desk check-in on the upgraded place reports ALREADY_CHECKED_IN.
        var repeatCheckIn = await Read<CheckInResultDto>(
            await owner.PostAsJsonAsync(groomRoot + "/guest-planning/check-ins", new CheckInGuests(null, invited.Id, [place.Id])),
            HttpStatusCode.OK);
        Assert.Equal(CheckInOutcome.AlreadyCheckedIn, Assert.Single(repeatCheckIn.Places).Result);

        await AssertProblem(HttpStatusCode.UnprocessableEntity, "CHECKIN_POLICY_LOCKED",
            await owner.PutAsJsonAsync(groomRoot + "/rsvp-settings",
                new SaveRsvpSettings(updatedSettings.Version, updatedSettings.PlusOneLimit, WeddingRsvpSettings.CheckInOptional, updatedSettings.AllowWalkIns)));

        // 5. Upgrading a NOT_RESPONDED demo check-in under OPTIONAL policy at MaxCapacity == 1 does NOT double-count capacity.
        var bride = await Read<ReceptionDto>(
            await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                new CreateReception("Tiệc nhà gái", MaxCapacity: 1)),
            HttpStatusCode.Created);
        var brideRoot = $"/api/weddings/{wedding.Id}/receptions/{bride.Id}";
        await Read<RsvpSettingsDto>(
            await owner.PutAsJsonAsync(brideRoot + "/rsvp-settings",
                new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, AllowWalkIns: false)),
            HttpStatusCode.OK);

        var unconfirmed = await CreateGuest(owner, wedding.Id, bride.Id, new("Lê Thu Hà", ExpectedPeople: 1, Side: "BRIDE"));
        var unconfirmedPlace = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(s => s.InvitationId == unconfirmed.Id && s.ArchivedAt == null);
        await InsertDemoCheckIn(db, wedding.Id, bride.Id, unconfirmed.Id, unconfirmedPlace.Id, unconfirmedPlace.ParticipantId,
            wedding.OwnerUserId, CheckInMethod.CounterVerified, "NOT_RESPONDED");

        var upgradedUnconfirmed = await Read<CheckInResultDto>(
            await owner.PostAsJsonAsync(brideRoot + "/guest-planning/check-ins",
                new CheckInGuests(null, unconfirmed.Id, [unconfirmedPlace.Id])),
            HttpStatusCode.OK);
        Assert.Equal(CheckInOutcome.CheckedIn, Assert.Single(upgradedUnconfirmed.Places).Result);
        var upgradedUnconfirmedRow = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.PlaceId == unconfirmedPlace.Id);
        Assert.Null(upgradedUnconfirmedRow.ExceptionReason);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RealGuestRsvpClearsDemoCheckInWithoutAlreadyCheckedInError() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "demo-precedence-rsvp");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-precedence-rsvp");
        await PlanApiTests.UseBasicPlan(db, wedding.Id);

        var reception = await Read<ReceptionDto>(
            await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc chung")),
            HttpStatusCode.Created);
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";
        await Read<ReceptionDto>(
            await owner.PutAsJsonAsync(root + "/rsvp-window",
                new SetReceptionRsvp(reception.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
            HttpStatusCode.OK);

        var guest = await CreateGuest(owner, wedding.Id, reception.Id, new("Phạm Quốc Bảo", ExpectedPeople: 2, Side: "GROOM"));
        var token = guest.InvitationPath!.Split('/')[^1];
        using var anonymous = factory.CreateHttpsClient();
        var initialRsvp = await Read<RsvpDto>(
            await anonymous.PostAsJsonAsync($"/api/rsvp/{token}", new SubmitRsvp(0, RsvpResponse.Attending, 2)),
            HttpStatusCode.Created);

        var places = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.InvitationId == guest.Id && s.ArchivedAt == null)
            .OrderBy(s => s.Position)
            .ToListAsync();
        Assert.Equal(2, places.Count);
        foreach (var place in places)
        {
            await InsertDemoCheckIn(db, wedding.Id, reception.Id, guest.Id, place.Id, place.ParticipantId,
                wedding.OwnerUserId, CheckInMethod.Normal, RsvpResponse.Attending);
        }

        var updated = await Read<RsvpDto>(
            await anonymous.PutAsJsonAsync($"/api/rsvp/{token}",
                new SubmitRsvp(initialRsvp.Version, RsvpResponse.Declined, 0, "Bận công tác")),
            HttpStatusCode.OK);
        Assert.Equal(RsvpResponse.Declined, updated.Status);
        Assert.False(await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.GuestId == guest.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SwitchingPolicyOptionalToRequiredPrunesUnconfirmedDemoCheckInsAndReceptionPurgeDeletesDemoGifts() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseline = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?>
            {
                ["MultiReception:Enabled"] = "true",
                ["MultiReception:DeletionEnabled"] = "true",
                ["MultiReception:DeletionCompatibilityValidated"] = "true"
            });
        await using WebApplicationFactory<Program> factory = baseline.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                foreach (var worker in services.Where(s =>
                    s.ServiceType == typeof(IHostedService) && s.ImplementationType?.Name == "ReceptionDeletionWorker").ToArray())
                    services.Remove(worker);
            }));

        using var owner = await CoHostPermissionTests.SignIn(factory, "demo-precedence-purge");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-precedence-purge");
        await PlanApiTests.UseBasicPlan(db, wedding.Id);

        var groom = await Read<ReceptionDto>(
            await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai")),
            HttpStatusCode.Created);
        var groomRoot = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}";
        await Read<ReceptionDto>(
            await owner.PutAsJsonAsync(groomRoot + "/rsvp-window",
                new SetReceptionRsvp(groom.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
            HttpStatusCode.OK);
        var optionalSettings = await Read<RsvpSettingsDto>(
            await owner.PutAsJsonAsync(groomRoot + "/rsvp-settings",
                new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, AllowWalkIns: false)),
            HttpStatusCode.OK);

        var unconfirmedGuest = await CreateGuest(owner, wedding.Id, groom.Id, new("Đặng Văn Nam", ExpectedPeople: 1, Side: "GROOM"));
        var attendingGuest = await CreateGuest(owner, wedding.Id, groom.Id, new("Hoàng Minh Châu", ExpectedPeople: 1, Side: "GROOM"));
        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var attendingToken = attendingGuest.InvitationPath!.Split('/')[^1];
        await Read<RsvpDto>(
            await anonymous.PostAsJsonAsync($"/api/rsvp/{attendingToken}", new SubmitRsvp(0, RsvpResponse.Attending, 1)),
            HttpStatusCode.Created);

        var unconfirmedPlace = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(s => s.InvitationId == unconfirmedGuest.Id && s.ArchivedAt == null);
        var attendingPlace = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(s => s.InvitationId == attendingGuest.Id && s.ArchivedAt == null);

        await InsertDemoCheckIn(db, wedding.Id, groom.Id, unconfirmedGuest.Id, unconfirmedPlace.Id, unconfirmedPlace.ParticipantId,
            wedding.OwnerUserId, CheckInMethod.CounterVerified, "NOT_RESPONDED");
        await InsertDemoCheckIn(db, wedding.Id, groom.Id, attendingGuest.Id, attendingPlace.Id, attendingPlace.ParticipantId,
            wedding.OwnerUserId, CheckInMethod.Normal, RsvpResponse.Attending);

        var requiredSettings = await Read<RsvpSettingsDto>(
            await owner.PutAsJsonAsync(groomRoot + "/rsvp-settings",
                new SaveRsvpSettings(optionalSettings.Version, 0, WeddingRsvpSettings.CheckInRequired, AllowWalkIns: false)),
            HttpStatusCode.OK);
        Assert.Equal(WeddingRsvpSettings.CheckInRequired, requiredSettings.RsvpCheckInPolicy);
        Assert.False(await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.GuestId == unconfirmedGuest.Id));
        Assert.True(await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(x => x.GuestId == attendingGuest.Id && x.ExceptionReason == DemoMarkers.CheckIn));

        // Second active reception: record one real gift and one demo gift, delete reception, verify real gift retired & demo gift deleted.
        var bride = await Read<ReceptionDto>(
            await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà gái")),
            HttpStatusCode.Created);
        var brideRoot = $"/api/weddings/{wedding.Id}/receptions/{bride.Id}";
        var realGiftGuest = await CreateGuest(owner, wedding.Id, bride.Id, new("Trương Gia Huy", ExpectedPeople: 1, Side: "BRIDE"));
        var demoGiftGuest = await CreateGuest(owner, wedding.Id, bride.Id, new("Vũ Ngọc Lan", ExpectedPeople: 1, Side: "BRIDE"));

        var realGift = await RecordWeddingGift(owner, wedding.Id,
            new RecordGift(Gift.Cash, 1_000_000, realGiftGuest.Id, Message: "Chúc mừng hạnh phúc"));
        var demoGift = await RecordWeddingGift(owner, wedding.Id,
            new RecordGift(Gift.Cash, 500_000, demoGiftGuest.Id, Message: DemoMarkers.Gift));

        Assert.Equal(bride.Id, (await db.Set<Gift>().AsNoTracking().SingleAsync(g => g.Id == realGift.Id)).ReceptionId);
        Assert.Equal(bride.Id, (await db.Set<Gift>().AsNoTracking().SingleAsync(g => g.Id == demoGift.Id)).ReceptionId);

        var preview = await Read<ReceptionDeletionImpact>(await owner.GetAsync(brideRoot + "/deletion-preview"), HttpStatusCode.OK);
        using var deleteReq = new HttpRequestMessage(HttpMethod.Post, brideRoot + "/deletions")
        {
            Content = JsonContent.Create(new DeleteReception(preview.ReceptionVersion, preview.PreviewHash, preview.ReceptionType, true))
        };
        deleteReq.Headers.Add("Idempotency-Key", "delete-bride-demo-gifts");
        var operation = await Read<ReceptionDeletionStatus>(await owner.SendAsync(deleteReq), HttpStatusCode.Accepted);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IReceptionDeletionStore>().ProcessAsync(operation.Id, default);
        }

        var completed = await Read<ReceptionDeletionStatus>(
            await owner.GetAsync($"/api/weddings/{wedding.Id}/receptions/deletion-operations/{operation.Id}"),
            HttpStatusCode.OK);
        Assert.Equal("COMPLETED", completed.Stage);

        var retainedRealGift = await db.Set<Gift>().AsNoTracking().SingleOrDefaultAsync(g => g.Id == realGift.Id);
        Assert.NotNull(retainedRealGift);
        Assert.Null(retainedRealGift!.ReceptionId);
        Assert.Null(retainedRealGift.GuestId);
        Assert.Equal("Chúc mừng hạnh phúc", retainedRealGift.Message);

        Assert.False(await db.Set<Gift>().AsNoTracking().AnyAsync(g => g.Id == demoGift.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task UpgradingUnassignedDemoCheckInAfterGuestPlanningAssignmentSyncsParticipantIdAndDoesNotDoubleCountCapacity() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "demo-precedence-participant-sync");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-precedence-participant-sync");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);

            // Venue MaxCapacity == 3: Guest A gets 2 slots (leader + unassigned companion), Guest B gets 1 unanswered slot.
            var reception = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions",
                    new CreateReception("Tiệc chung", MaxCapacity: 3)),
                HttpStatusCode.Created);
            var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";

            reception = await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-window",
                    new SetReceptionRsvp(reception.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);
            await Read<RsvpSettingsDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-settings",
                    new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, AllowWalkIns: false)),
                HttpStatusCode.OK);

            var guestA = await CreateGuest(owner, wedding.Id, reception.Id,
                new("Trần Minh Quân", ExpectedPeople: 2, Side: "GROOM"));
            var guestASlots = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.InvitationId == guestA.Id && s.ArchivedAt == null)
                .OrderBy(s => s.Position)
                .ToListAsync();
            Assert.Equal(2, guestASlots.Count);
            var leaderSlot = guestASlots[0];
            var companionSlot = guestASlots[1];
            Assert.Equal(leaderSlot.Id, leaderSlot.ParticipantId);
            Assert.Null(companionSlot.ParticipantId);

            // 1. Run real Demo Check-in under OPTIONAL policy while Guest A is NOT_RESPONDED:
            //    companionSlot gets a [DEMO_CHECKIN_V1] row with ParticipantId == null.
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(root + "/demo-check-in", new StartDemoCheckIn(0.0, 1.0))).StatusCode);
            var demoDone = await WaitForDemoCheckInAsync(owner, root + "/demo-check-in");
            Assert.Equal(2, demoDone.CheckedInPlaces);

            var demoCompanionRow = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(x => x.PlaceId == companionSlot.Id);
            Assert.Equal(DemoMarkers.CheckIn, demoCompanionRow.ExceptionReason);
            Assert.Null(demoCompanionRow.ParticipantId);

            // 2. Add unanswered Guest B (1 slot -> total allocated 3/3) before locking RSVP.
            var guestB = await CreateGuest(owner, wedding.Id, reception.Id,
                new("Bùi Thanh Tùng", ExpectedPeople: 1, Side: "GROOM"));
            var guestBSlot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(s => s.InvitationId == guestB.Id && s.ArchivedAt == null);

            // 3. Host locks RSVP and assigns + marks Guest A's companion slot ATTENDING via Guest Planning
            //    (which registers slot.ParticipantId = slot.Id and AttendanceStatus = "ATTENDING" without RsvpStore.Submit).
            await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-window",
                    new SetReceptionRsvp(reception.Version, reception.RsvpOpensAt, null, Locked: true)),
                HttpStatusCode.OK);

            var partyAId = guestA.PartyId
                ?? await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    .Where(g => g.Id == guestA.Id)
                    .Select(g => g.PartyId)
                    .SingleAsync();
            var existingMemberId = await db.Set<Guest>().IgnoreQueryFilters().Where(m => m.PartyId == partyAId && m.ArchivedAt == null).Select(m => m.Id).SingleAsync();
            var companionMember = await Read<PartyMemberDto>(
                await owner.PostAsJsonAsync(
                    $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{partyAId}/members",
                    new CreatePartyMember(Guid.NewGuid(), "Nguyễn Thu Trang")),
                HttpStatusCode.OK);

            await Read<WeddingGuestRowDto>(
                await owner.PutAsJsonAsync(
                    $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{partyAId}/member-reception",
                    new ToggleMemberReception(existingMemberId.ToString(), reception.Id, Invited: true, AttendanceStatus: RsvpResponse.Attending)),
                HttpStatusCode.OK);
            await Read<WeddingGuestRowDto>(
                await owner.PutAsJsonAsync(
                    $"/api/weddings/{wedding.Id}/guest-planning/wedding-guests/{partyAId}/member-reception",
                    new ToggleMemberReception(companionMember.Id.ToString(), reception.Id, Invited: true, AttendanceStatus: RsvpResponse.Attending)),
                HttpStatusCode.OK);

            var assignedCompanionSlot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(s => s.Id == companionSlot.Id);
            Assert.Equal(companionSlot.Id, assignedCompanionSlot.ParticipantId);
            Assert.Equal(RsvpResponse.Attending, assignedCompanionSlot.AttendanceStatus);

            var preUpgradeCompanionCheckIn = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(x => x.PlaceId == companionSlot.Id);
            Assert.Equal(DemoMarkers.CheckIn, preUpgradeCompanionCheckIn.ExceptionReason);
            Assert.Null(preUpgradeCompanionCheckIn.ParticipantId);

            // 4. Real desk check-in on Guest A upgrades both demo rows in place AND syncs companionSlot's ParticipantId.
            var upgradedA = await Read<CheckInResultDto>(
                await owner.PostAsJsonAsync(root + "/guest-planning/check-ins",
                    new CheckInGuests(null, guestA.Id, [leaderSlot.Id, companionSlot.Id])),
                HttpStatusCode.OK);
            Assert.All(upgradedA.Places, p => Assert.Equal(CheckInOutcome.CheckedIn, p.Result));

            var upgradedCompanionRow = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(x => x.PlaceId == companionSlot.Id);
            Assert.Null(upgradedCompanionRow.ExceptionReason);
            Assert.Equal(companionSlot.Id, upgradedCompanionRow.ParticipantId);
            Assert.Equal(CheckInMethod.Normal, upgradedCompanionRow.CheckInMethod);
            Assert.Equal(RsvpResponse.Attending, upgradedCompanionRow.OriginalRsvpStatus);

            var companionAudit = await db.AuditLogs.AsNoTracking()
                .SingleAsync(x => x.WeddingId == wedding.Id
                    && x.EntityType == "guest_check_ins"
                    && x.EntityId == companionSlot.Id
                    && x.Action == "GUEST_CHECKED_IN");
            Assert.Equal(companionSlot.Id,
                JsonDocument.Parse(companionAudit.Metadata!).RootElement.GetProperty("participantId").GetGuid());

            // 5. Checking in unanswered Guest B (1 slot) at exact MaxCapacity == 3 WITHOUT an override reason succeeds,
            //    proving Guest A's upgraded companion slot is counted once (2 committed total), never double-counted as 3.
            var checkedInB = await Read<CheckInResultDto>(
                await owner.PostAsJsonAsync(root + "/guest-planning/check-ins",
                    new CheckInGuests(null, guestB.Id, [guestBSlot.Id])),
                HttpStatusCode.OK);
            Assert.Equal(CheckInOutcome.CheckedIn, Assert.Single(checkedInB.Places).Result);

            var finalSummary = await Read<CheckInSummaryDto>(
                await owner.GetAsync(root + "/guest-planning/check-ins/summary"),
                HttpStatusCode.OK);
            Assert.Equal(3, finalSummary.CheckedIn);
        });

    private static async Task<DemoCheckInProgress> WaitForDemoCheckInAsync(HttpClient owner, string url)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var progress = await Read<DemoCheckInProgress>(await owner.GetAsync(url), HttpStatusCode.OK);
            if (progress.Status == "COMPLETED")
                return progress;
            Assert.NotEqual("FAILED", progress.Status);
            await Task.Delay(25);
        }
        throw new TimeoutException($"Timed out waiting for demo check-in completion at {url}.");
    }

    private static async Task InsertDemoCheckIn(InviteMeDbContext db, Guid weddingId, Guid receptionId, Guid guestId,
        Guid placeId, Guid? participantId, Guid actorId, string method, string originalRsvpStatus)
    {
        var row = new GuestCheckIn
        {
            Id = Guid.NewGuid(),
            WeddingId = weddingId,
            GuestId = guestId,
            PlaceId = placeId,
            ParticipantId = participantId,
            CheckedInAt = DateTimeOffset.UtcNow,
            CheckedInBy = actorId,
            ExceptionReason = DemoMarkers.CheckIn,
            Kind = CheckInKind.Invited,
            CheckInMethod = method,
            OriginalRsvpStatus = originalRsvpStatus
        };
        db.Add(row);
        db.Entry(row).Property("ReceptionId").CurrentValue = receptionId;
        await db.SaveChangesAsync();
        db.Entry(row).State = EntityState.Detached;
    }

    private static async Task<PlanningGuestDto> CreateGuest(HttpClient owner, Guid weddingId, Guid receptionId, CreatePlanningGuest input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/receptions/{receptionId}/guest-planning/guests")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<PlanningGuestDto>(await owner.SendAsync(req), HttpStatusCode.Created);
    }

    private static async Task<GiftDto> RecordWeddingGift(HttpClient owner, Guid weddingId, RecordGift input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/gifts")
        {
            Content = JsonContent.Create(input)
        };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<GiftDto>(await owner.SendAsync(req), HttpStatusCode.Created);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected} ({expected}), got {(int)response.StatusCode} ({response.StatusCode}): {body}");
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static async Task AssertProblem(HttpStatusCode expectedStatus, string expectedCode, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expectedStatus, $"Expected {(int)expectedStatus}, got {(int)response.StatusCode}: {body}");
        Assert.Equal(expectedCode, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }
}

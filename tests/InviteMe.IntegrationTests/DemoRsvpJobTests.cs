using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.CheckIn;
using InviteMe.Domain.Common;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

public sealed class DemoRsvpJobTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NonOwnerCoHostAndOutsiderAreRejectedAcrossAllThreeDemoEndpointGroups() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true", ["DemoRsvp:Enabled"] = "false" });
        using var owner = await CoHostPermissionTests.SignIn(factory, "demo-auth-owner");
        using var cohost = await CoHostPermissionTests.SignIn(factory, "demo-auth-cohost");
        using var outsider = await CoHostPermissionTests.SignIn(factory, "demo-auth-outsider");

        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-auth-wedding");
        await PlanApiTests.UseBasicPlan(db, wedding.Id);
        await CoHostPermissionTests.AddCoHostAsync(owner, cohost, wedding.Id, CoHostPermissionTests.Delegable);

        var reception = await Read<ReceptionDto>(
            await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc chung")),
            HttpStatusCode.Created);
        var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";

        Assert.Equal("NOT_STARTED", (await Read<DemoRsvpProgress>(await owner.GetAsync(root + "/demo-rsvp"), HttpStatusCode.OK)).Status);
        Assert.Equal("NOT_STARTED", (await Read<DemoGiftProgress>(await owner.GetAsync(root + "/demo-gifts"), HttpStatusCode.OK)).Status);
        Assert.Equal("NOT_STARTED", (await Read<DemoCheckInProgress>(await owner.GetAsync(root + "/demo-check-in"), HttpStatusCode.OK)).Status);

        (string Path, object Body)[] workflows =
        [
            (root + "/demo-rsvp", new StartDemoRsvp()),
            (root + "/demo-gifts", new StartDemoGifts()),
            (root + "/demo-check-in", new StartDemoCheckIn())
        ];

        foreach (var wf in workflows)
        {
            await AssertProblem(HttpStatusCode.Forbidden, "DEMO_OWNER_REQUIRED", await cohost.GetAsync(wf.Path));
            await AssertProblem(HttpStatusCode.Forbidden, "DEMO_OWNER_REQUIRED", await cohost.PostAsJsonAsync(wf.Path, wf.Body));
            await AssertProblem(HttpStatusCode.Forbidden, "DEMO_OWNER_REQUIRED", await cohost.DeleteAsync(wf.Path));

            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(wf.Path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync(wf.Path, wf.Body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.DeleteAsync(wf.Path)).StatusCode);
        }
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoRsvpCreatesOnlyRsvpsAndDietaryNotesSkipsRealDataAndCascadeResetsDemoCheckInsLeavingDemoGiftsUntouched() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "demo-rsvp-iso-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-rsvp-iso");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);

            var reception = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc chung")),
                HttpStatusCode.Created);
            var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";

            await AssertProblem(HttpStatusCode.Conflict, "DEMO_GUESTS_INVALID",
                await owner.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.0)));

            var guests = new List<PlanningGuestDto>();
            for (var i = 0; i < 20; i++)
                guests.Add(await CreateGuest(owner, wedding.Id, reception.Id, new($"Khách RSVP {i}", ExpectedPeople: 2)));

            // Must respect reception RSVP window.
            await AssertProblem(HttpStatusCode.Conflict, "DEMO_RSVP_NOT_OPEN",
                await owner.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.0)));

            reception = await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-window",
                    new SetReceptionRsvp(reception.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);

            using var anon = factory.CreateHttpsClient();

            // Guest 0 submits a real RSVP (DECLINED).
            var token0 = guests[0].InvitationPath!.Split('/')[^1];
            await Read<RsvpDto>(
                await anon.PostAsJsonAsync($"/api/rsvp/{token0}", new SubmitRsvp(0, RsvpResponse.Declined, 0, "Bận việc thật")),
                HttpStatusCode.Created);

            // Guest 1 submits a real RSVP (ATTENDING) and has a real check-in.
            var token1 = guests[1].InvitationPath!.Split('/')[^1];
            await Read<RsvpDto>(
                await anon.PostAsJsonAsync($"/api/rsvp/{token1}", new SubmitRsvp(0, RsvpResponse.Attending, 1, "Đi 1 người thật")),
                HttpStatusCode.Created);
            var guest1Slot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.InvitationId == guests[1].Id && s.ArchivedAt == null && s.AttendanceStatus == "ATTENDING")
                .SingleAsync();
            await Read<CheckInResultDto>(
                await owner.PostAsJsonAsync(root + "/guest-planning/check-ins", new CheckInGuests(null, guests[1].Id, [guest1Slot.Id])),
                HttpStatusCode.OK);

            // Guest 2 has NO RSVP yet, but already has a real check-in row (ExceptionReason == null).
            var guest2FirstSlot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.InvitationId == guests[2].Id && s.ArchivedAt == null)
                .OrderBy(s => s.Position)
                .FirstAsync();
            await InsertCheckInRow(db, wedding.Id, reception.Id, guests[2].Id, guest2FirstSlot.Id, guest2FirstSlot.ParticipantId,
                wedding.OwnerUserId, CheckInMethod.CounterVerified, "NOT_RESPONDED", exceptionReason: null);

            // Guest 3 already has a [DEMO_GIFT_V1] gift BEFORE Demo RSVP runs -> Demo RSVP must still answer Guest 3!
            var preExistingDemoGift = await RecordWeddingGift(owner, wedding.Id,
                new RecordGift(Gift.Cash, 500_000, guests[3].Id, Message: DemoMarkers.Gift));

            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.0))).StatusCode);
            var rsvpDone = await Wait<DemoRsvpProgress>(owner, root + "/demo-rsvp", p => p.Status, p => p.ErrorCode);
            Assert.Equal(17, rsvpDone.Total);
            Assert.Equal(17, rsvpDone.Processed);
            Assert.Equal(17, rsvpDone.RsvpSucceeded);
            Assert.Equal(0, rsvpDone.Failed);
            Assert.Equal(3, rsvpDone.Skipped);

            // Zero new Gift rows created by Demo RSVP (only the 1 pre-existing [DEMO_GIFT_V1] row exists).
            var giftsAfterRsvp = await db.Set<Gift>().AsNoTracking().Where(g => g.WeddingId == wedding.Id).ToListAsync();
            Assert.Single(giftsAfterRsvp);
            Assert.Equal(preExistingDemoGift.Id, giftsAfterRsvp[0].Id);

            // Guest 3 (with [DEMO_GIFT_V1]) received a Demo RSVP; Guest 2 (with real check-in) was skipped.
            var guest3Rsvp = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(r => r.GuestId == guests[3].Id);
            Assert.NotNull(guest3Rsvp);
            Assert.Equal(DemoMarkers.Rsvp, guest3Rsvp!.Note);
            Assert.False(await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(r => r.GuestId == guests[2].Id));

            // Demo dietary notes use DemoMarkers.DietaryNote.
            Assert.True(await db.Set<SlotDietaryNote>().AsNoTracking()
                .AnyAsync(n => n.Note == DemoMarkers.DietaryNote));

            // Run Demo Gifts and Demo Check-in on the same reception.
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(root + "/demo-gifts", new StartDemoGifts(0.0))).StatusCode);
            var giftDone = await Wait<DemoGiftProgress>(owner, root + "/demo-gifts", p => p.Status, p => p.ErrorCode);
            Assert.True(giftDone.GiftSucceeded > 1);
            var giftCountBeforeRsvpReset = await db.Set<Gift>().AsNoTracking().CountAsync(g => g.WeddingId == wedding.Id);
            Assert.True(giftCountBeforeRsvpReset > 1);

            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(root + "/demo-check-in", new StartDemoCheckIn(0.0))).StatusCode);
            var checkInDone = await Wait<DemoCheckInProgress>(owner, root + "/demo-check-in", p => p.Status, p => p.ErrorCode);
            Assert.True(checkInDone.CheckedInPlaces > 0);
            Assert.True(await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(c => c.WeddingId == wedding.Id && c.ExceptionReason == DemoMarkers.CheckIn));

            // DELETE /demo-rsvp cascade-deletes [DEMO_CHECKIN_V1] rows on reset demo RSVPs, resets GET /demo-check-in to NOT_STARTED,
            // and leaves ALL [DEMO_GIFT_V1] gifts, real RSVPs, and real check-ins 100% untouched!
            var resetRsvp = await Read<DemoRsvpProgress>(await owner.DeleteAsync(root + "/demo-rsvp"), HttpStatusCode.OK);
            Assert.Equal("NOT_STARTED", resetRsvp.Status);

            var checkInAfterRsvpReset = await Read<DemoCheckInProgress>(await owner.GetAsync(root + "/demo-check-in"), HttpStatusCode.OK);
            Assert.Equal("NOT_STARTED", checkInAfterRsvpReset.Status);

            Assert.False(await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(c => c.WeddingId == wedding.Id && c.ExceptionReason == DemoMarkers.CheckIn));

            // Real check-ins (Guest 1 & Guest 2) remain intact.
            var remainingCheckIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == wedding.Id).ToListAsync();
            Assert.Equal(2, remainingCheckIns.Count);
            Assert.All(remainingCheckIns, c => Assert.Null(c.ExceptionReason));

            // Real RSVPs (Guest 0 & Guest 1) remain intact, while all Demo RSVPs & demo dietary notes are gone.
            var remainingRsvps = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.WeddingId == wedding.Id).ToListAsync();
            Assert.Equal(2, remainingRsvps.Count);
            Assert.DoesNotContain(remainingRsvps, r => r.Note == DemoMarkers.Rsvp);
            Assert.False(await db.Set<SlotDietaryNote>().AsNoTracking().AnyAsync(n => n.Note == DemoMarkers.DietaryNote));

            // All [DEMO_GIFT_V1] gifts remain 100% untouched!
            Assert.Equal(giftCountBeforeRsvpReset,
                await db.Set<Gift>().AsNoTracking().CountAsync(g => g.WeddingId == wedding.Id));
            Assert.True(await db.AuditLogs.AsNoTracking()
                .AnyAsync(a => a.WeddingId == wedding.Id && a.Action == "DEMO_RSVP_RESET"));
        });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoGiftsRunsStandaloneWithoutTokensOrOpenRsvpDeduplicatesByPartyAcrossReceptionsAndResetsCleanly() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "demo-gifts-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-gifts-multi");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);

            var groom = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai")),
                HttpStatusCode.Created);
            var bride = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà gái")),
                HttpStatusCode.Created);
            var groomRoot = $"/api/weddings/{wedding.Id}/receptions/{groom.Id}";
            var brideRoot = $"/api/weddings/{wedding.Id}/receptions/{bride.Id}";

            // Empty reception rejects with 409 DEMO_GUESTS_INVALID.
            await AssertProblem(HttpStatusCode.Conflict, "DEMO_GUESTS_INVALID",
                await owner.PostAsJsonAsync(groomRoot + "/demo-gifts", new StartDemoGifts(0.0)));

            // Add 10 guests on Tiệc nhà trai (RSVP window is CLOSED, and clear all InvitationTokens to simulate unminted guests).
            var groomGuests = new List<PlanningGuestDto>();
            for (var i = 0; i < 10; i++)
            {
                var group = i < 5 ? GuestGroupKind.VIP : GuestGroupKind.FRIENDS;
                groomGuests.Add(await CreateGuest(owner, wedding.Id, groom.Id,
                    new($"Khách nhà trai {i}", ExpectedPeople: 2, Side: "GROOM", Group: group)));
            }

            var groomInvEntities = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .Include(x => x.Party)
                .Where(x => x.WeddingId == wedding.Id)
                .ToListAsync();
            foreach (var inv in groomInvEntities)
            {
                inv.InvitationToken = null;
                inv.Party!.InvitationToken = null;
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            // Guest 0 on Tiệc nhà trai already gave a real gift.
            var realGroomGift = await RecordWeddingGift(owner, wedding.Id,
                new RecordGift(Gift.Cash, 2_000_000, groomGuests[0].Id, Message: "Tiền mừng thật nhà trai"));

            // Run Demo Gifts on Tiệc nhà trai BEFORE any RSVP exists and with zero InvitationTokens!
            var startGroom = await owner.PostAsJsonAsync(groomRoot + "/demo-gifts", new StartDemoGifts(
                DelaySeconds: 0.0,
                GiftRate: 0.65,
                DefaultGiftAmount: 500_000,
                GiftAmounts: new Dictionary<GuestGroupKind, long> { [GuestGroupKind.VIP] = 1_000_000 }));
            Assert.Equal(HttpStatusCode.Accepted, startGroom.StatusCode);
            var groomDone = await Wait<DemoGiftProgress>(owner, groomRoot + "/demo-gifts", p => p.Status, p => p.ErrorCode);

            // 9 eligible guests * 0.65 = 5.85 -> 6 target gifts, 1 skipped (real gift).
            Assert.Equal(6, groomDone.Total);
            Assert.Equal(6, groomDone.GiftTarget);
            Assert.Equal(6, groomDone.Processed);
            Assert.Equal(6, groomDone.GiftSucceeded);
            Assert.Equal(0, groomDone.Failed);
            Assert.Equal(1, groomDone.Skipped);

            var groomDemoGifts = await db.Set<Gift>().AsNoTracking()
                .Where(g => g.WeddingId == wedding.Id && g.Message == DemoMarkers.Gift)
                .ToListAsync();
            Assert.Equal(6, groomDemoGifts.Count);
            Assert.All(groomDemoGifts, g => Assert.Equal(Gift.Paid, g.Status));
            Assert.Contains(groomDemoGifts, g => g.Method == Gift.Transfer);
            Assert.Contains(groomDemoGifts, g => g.Method == Gift.Cash);
            Assert.Contains(groomDemoGifts, g => g.AmountReceived == 1_000_000);
            Assert.Contains(groomDemoGifts, g => g.AmountReceived == 500_000);

            // Rerun on Tiệc nhà trai is idempotent (no duplicate gifts).
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(groomRoot + "/demo-gifts", new StartDemoGifts(0.0, GiftRate: 0.65))).StatusCode);
            var groomRerun = await Wait<DemoGiftProgress>(owner, groomRoot + "/demo-gifts", p => p.Status, p => p.ErrorCode);
            Assert.Equal("COMPLETED", groomRerun.Status);
            Assert.Equal(6, await db.Set<Gift>().AsNoTracking()
                .CountAsync(g => g.WeddingId == wedding.Id && g.Message == DemoMarkers.Gift));

            // Set up Tiệc nhà gái with:
            // - 1 sibling invitation sharing PartyId with groomGuests[0] (who gave a REAL gift on Tiệc nhà trai)
            // - 2 sibling invitations sharing PartyId with 2 groom guests who received [DEMO_GIFT_V1] on Tiệc nhà trai
            // - 4 brand-new guests exclusive to Tiệc nhà gái
            var realGiftedPartyId = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Id == groomGuests[0].Id)
                .Select(x => x.PartyId)
                .SingleAsync();
            var demoGiftedGroomGuestIds = groomDemoGifts.Select(g => g.GuestId!.Value).Take(2).ToArray();
            var demoGiftedParties = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(x => demoGiftedGroomGuestIds.Contains(x.Id))
                .Select(x => x.PartyId)
                .ToListAsync();

            foreach (var sharedPartyId in new[] { realGiftedPartyId }.Concat(demoGiftedParties))
            {
                var sourceParty = await db.Set<Party>().AsNoTracking().SingleAsync(p => p.Id == sharedPartyId);
                var localBrideParty = new Party
                {
                    Id = Guid.NewGuid(),
                    WeddingId = wedding.Id,
                    ReceptionId = bride.Id,
                    RecipientName = sourceParty.RecipientName,
                    Honorific = sourceParty.Honorific,
                    Side = sourceParty.Side,
                    Group = sourceParty.Group,
                    Phone = sourceParty.Phone,
                    Email = sourceParty.Email,
                    InvitationToken = null
                };
                var localLeader = new Guest
                {
                    Id = Guid.NewGuid(),
                    WeddingId = wedding.Id,
                    PartyId = localBrideParty.Id,
                    FullName = sourceParty.RecipientName
                };
                localBrideParty.LeaderGuestId = localLeader.Id;
                var sibling = new ReceptionInvitation
                {
                    Id = Guid.NewGuid(),
                    WeddingId = wedding.Id,
                    PartyId = localBrideParty.Id,
                    InvitationToken = null
                };
                sibling.Resize(1);
                db.Add(localBrideParty);
                db.Add(localLeader);
                db.Add(sibling);
                db.Entry(sibling).Property("ReceptionId").CurrentValue = bride.Id;
                db.Add(new PartyMigrationReconciliation
                {
                    Id = Guid.NewGuid(),
                    WeddingId = wedding.Id,
                    OriginalPartyId = sharedPartyId,
                    LocalPartyId = localBrideParty.Id,
                    ReceptionId = bride.Id,
                    ReceptionInvitationId = sibling.Id,
                    Kind = "SPLIT_CLONED",
                    DetailsJson = "{}"
                });
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var exclusiveBrideGuests = new List<PlanningGuestDto>();
            for (var i = 0; i < 4; i++)
            {
                exclusiveBrideGuests.Add(await CreateGuest(owner, wedding.Id, bride.Id,
                    new($"Khách riêng nhà gái {i}", ExpectedPeople: 1, Side: "BRIDE")));
            }

            // Run Demo Gifts on Tiệc nhà gái with GiftRate = 1.0 so every non-skipped eligible invitation is selected.
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(brideRoot + "/demo-gifts",
                    new StartDemoGifts(DelaySeconds: 0.0, GiftRate: 1.0, DefaultGiftAmount: 600_000))).StatusCode);
            var brideDone = await Wait<DemoGiftProgress>(owner, brideRoot + "/demo-gifts", p => p.Status, p => p.ErrorCode);

            // 7 invitations on Tiệc nhà gái: 1 skipped (real gift on Tiệc nhà trai), 6 eligible (2 already demo-gifted on Tiệc nhà trai + 4 new).
            Assert.Equal(1, brideDone.Skipped);
            Assert.Equal(6, brideDone.Total);
            Assert.Equal(6, brideDone.GiftSucceeded);
            Assert.Equal(0, brideDone.Failed);

            // Total gifts across the wedding: 1 real + 6 groom demo + 4 new bride demo = 11 (NO shared party was double-gifted!).
            var allGifts = await db.Set<Gift>().AsNoTracking().Where(g => g.WeddingId == wedding.Id).ToListAsync();
            Assert.Equal(11, allGifts.Count);
            var originByLocalParty = await db.Set<PartyMigrationReconciliation>().AsNoTracking()
                .Where(x => x.WeddingId == wedding.Id && x.LocalPartyId != null)
                .ToDictionaryAsync(x => x.LocalPartyId!.Value, x => x.OriginalPartyId);
            var invToCanonicalParty = (await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.WeddingId == wedding.Id)
                    .Select(x => new { x.Id, x.PartyId })
                    .ToListAsync())
                .ToDictionary(x => x.Id, x => originByLocalParty.GetValueOrDefault(x.PartyId, x.PartyId));
            var giftedParties = allGifts.Select(g => invToCanonicalParty[g.GuestId!.Value]).ToList();
            Assert.Equal(giftedParties.Distinct().Count(), giftedParties.Count);

            // Seed on Tiệc nhà gái:
            // 1) A real gift on Tiệc nhà gái (add 1 more guest)
            // 2) A legacy [DEMO_RSVP_V1] gift
            // 3) A [DEMO_GIFT_V1] gift matched to a real GiftTransaction (must NOT be deleted!)
            // 4) Open RSVP + run Demo RSVP + Demo Check-in on Tiệc nhà gái (must NOT be deleted by DELETE /demo-gifts!)
            var brideRealGuest = await CreateGuest(owner, wedding.Id, bride.Id, new("Khách mừng thật nhà gái", ExpectedPeople: 1, Side: "BRIDE"));
            var brideRealGift = await RecordWeddingGift(owner, wedding.Id,
                new RecordGift(Gift.Cash, 1_500_000, brideRealGuest.Id, Message: "Mừng thật nhà gái"));

            var brideLegacyGuest = await CreateGuest(owner, wedding.Id, bride.Id, new("Khách legacy demo", ExpectedPeople: 1, Side: "BRIDE"));
            var legacyDemoGift = await RecordWeddingGift(owner, wedding.Id,
                new RecordGift(Gift.Cash, 400_000, brideLegacyGuest.Id, Message: DemoMarkers.Rsvp));

            var brideTxGuest = await CreateGuest(owner, wedding.Id, bride.Id, new("Khách khớp giao dịch", ExpectedPeople: 1, Side: "BRIDE"));
            var txMatchedDemoGift = await RecordWeddingGift(owner, wedding.Id,
                new RecordGift(Gift.Transfer, 700_000, brideTxGuest.Id, Message: DemoMarkers.Gift));
            var matchedTx = GiftTransaction.Create(GiftTransaction.SePay, 987654321L, "MBBank", "0123456789", null,
                "Chuyen khoan", "in", 700_000, "REF-1", DateTimeOffset.UtcNow, "{}", DateTimeOffset.UtcNow);
            matchedTx.Resolve(GiftTransaction.Matched, wedding.Id, txMatchedDemoGift.Id);
            db.Add(matchedTx);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            // Give the shared siblings on bride tokens or let Demo RSVP skip tokenless siblings while answering exclusive bride guests.
            bride = await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(brideRoot + "/rsvp-window",
                    new SetReceptionRsvp(bride.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(brideRoot + "/demo-rsvp", new StartDemoRsvp(0.0))).StatusCode);
            await Wait<DemoRsvpProgress>(owner, brideRoot + "/demo-rsvp", p => p.Status, p => p.ErrorCode);
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(brideRoot + "/demo-check-in", new StartDemoCheckIn(0.0))).StatusCode);
            await Wait<DemoCheckInProgress>(owner, brideRoot + "/demo-check-in", p => p.Status, p => p.ErrorCode);

            var brideRsvpCountBefore = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(r => r.WeddingId == wedding.Id && EF.Property<Guid?>(r, "ReceptionId") == bride.Id);
            var brideCheckInCountBefore = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(c => c.WeddingId == wedding.Id && EF.Property<Guid?>(c, "ReceptionId") == bride.Id);
            Assert.True(brideRsvpCountBefore > 0);
            Assert.True(brideCheckInCountBefore > 0);

            // DELETE /demo-gifts on Tiệc nhà gái
            var resetBrideGifts = await Read<DemoGiftProgress>(await owner.DeleteAsync(brideRoot + "/demo-gifts"), HttpStatusCode.OK);
            Assert.Equal("NOT_STARTED", resetBrideGifts.Status);

            var remainingWeddingGifts = await db.Set<Gift>().AsNoTracking()
                .Where(g => g.WeddingId == wedding.Id).ToListAsync();
            // Deleted: 4 exclusive bride demo gifts + 1 legacy [DEMO_RSVP_V1] gift on bride.
            // Preserved: 1 real groom gift + 6 groom demo gifts + 1 real bride gift + 1 tx-matched demo gift = 9.
            Assert.DoesNotContain(remainingWeddingGifts, g => g.Id == legacyDemoGift.Id);
            Assert.Contains(remainingWeddingGifts, g => g.Id == realGroomGift.Id);
            Assert.Contains(remainingWeddingGifts, g => g.Id == brideRealGift.Id);
            Assert.Contains(remainingWeddingGifts, g => g.Id == txMatchedDemoGift.Id);
            Assert.Equal(9, remainingWeddingGifts.Count);

            // Demo RSVPs and Demo Check-ins on Tiệc nhà gái remain untouched!
            Assert.Equal(brideRsvpCountBefore, await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(r => r.WeddingId == wedding.Id && EF.Property<Guid?>(r, "ReceptionId") == bride.Id));
            Assert.Equal(brideCheckInCountBefore, await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(c => c.WeddingId == wedding.Id && EF.Property<Guid?>(c, "ReceptionId") == bride.Id));
            Assert.True(await db.AuditLogs.AsNoTracking()
                .AnyAsync(a => a.WeddingId == wedding.Id && a.EntityId == bride.Id && a.Action == "DEMO_GIFTS_RESET"));
        });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoCheckInEnforcesPlanFeatureRespectsRequiredAndOptionalPoliciesCapsCapacityAndResetsCleanly() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "demo-checkin-owner");

            // 1. Create a FREE-plan wedding via POST /api/weddings -> POST /demo-check-in rejects with 403 PLAN_LIMIT_REACHED.
            var eventAt = DateTimeOffset.UtcNow.AddMonths(2);
            var freeWedding = await Read<WeddingSetupDto>(
                await owner.PostAsJsonAsync("/api/weddings",
                    new CreateWeddingInput("Free CheckIn Demo", "free-checkin-demo", eventAt, "Hall", "123 Le Loi", 100, eventAt.AddDays(-7))),
                HttpStatusCode.Created);
            var mainReception = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{freeWedding.Id}/receptions", new CreateReception("Tiệc nhà trai")),
                HttpStatusCode.Created);
            var mainRoot = $"/api/weddings/{freeWedding.Id}/receptions/{mainReception.Id}";

            await CreateGuest(owner, freeWedding.Id, mainReception.Id, new("Khách kiểm tra gói", ExpectedPeople: 2));

            await AssertProblem(HttpStatusCode.Forbidden, PlanRules.LimitReached,
                await owner.PostAsJsonAsync(mainRoot + "/demo-check-in", new StartDemoCheckIn(0.0)));

            // Upgrade to BASIC plan (unlocks PlanFeature.Checkin and up to 2 receptions).
            await PlanApiTests.UseBasicPlan(db, freeWedding.Id);

            for (var i = 1; i < 10; i++)
                await CreateGuest(owner, freeWedding.Id, mainReception.Id, new($"Khách check-in {i}", ExpectedPeople: 2));

            mainReception = await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(mainRoot + "/rsvp-window",
                    new SetReceptionRsvp(mainReception.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);

            // 2. Under default REQUIRED policy with 0 ATTENDING slots -> 409 DEMO_CHECKIN_REQUIRES_RSVP.
            await AssertProblem(HttpStatusCode.Conflict, "DEMO_CHECKIN_REQUIRES_RSVP",
                await owner.PostAsJsonAsync(mainRoot + "/demo-check-in", new StartDemoCheckIn(0.0)));

            // 3. Run Demo RSVP first, then Demo Check-in (~85% of ATTENDING invitations).
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(mainRoot + "/demo-rsvp", new StartDemoRsvp(0.0))).StatusCode);
            await Wait<DemoRsvpProgress>(owner, mainRoot + "/demo-rsvp", p => p.Status, p => p.ErrorCode);

            var attendingInvIds = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.WeddingId == freeWedding.Id && r.Status == RsvpResponse.Attending)
                .Select(r => r.GuestId)
                .ToListAsync();
            var expectedTarget = Math.Max(1, (int)Math.Round(attendingInvIds.Count * 0.85, MidpointRounding.AwayFromZero));

            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(mainRoot + "/demo-check-in", new StartDemoCheckIn(0.0, ArrivalRate: 0.85))).StatusCode);
            var checkInDone = await Wait<DemoCheckInProgress>(owner, mainRoot + "/demo-check-in", p => p.Status, p => p.ErrorCode);
            Assert.Equal(expectedTarget, checkInDone.Total);
            Assert.Equal(expectedTarget, checkInDone.Processed);
            Assert.Equal(0, checkInDone.Failed);
            Assert.True(checkInDone.CheckedInPlaces >= expectedTarget);

            var demoCheckIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == freeWedding.Id && EF.Property<Guid?>(c, "ReceptionId") == mainReception.Id)
                .ToListAsync();
            Assert.Equal(checkInDone.CheckedInPlaces, demoCheckIns.Count);
            Assert.All(demoCheckIns, c =>
            {
                Assert.Equal(DemoMarkers.CheckIn, c.ExceptionReason);
                Assert.Equal(CheckInKind.Invited, c.Kind);
                Assert.Equal(CheckInMethod.Normal, c.CheckInMethod);
                Assert.Equal(RsvpResponse.Attending, c.OriginalRsvpStatus);
            });

            // CheckInPolicyLocked remains false, CheckedInExceptions == 0, and zero GUEST_CHECKED_IN per-place audit logs written!
            var policyRow = await db.Set<ReceptionRsvpPolicy>().AsNoTracking()
                .SingleOrDefaultAsync(p => p.WeddingId == freeWedding.Id && p.ReceptionId == mainReception.Id);
            Assert.False(policyRow?.CheckInPolicyLocked ?? false);

            var summary = await Read<CheckInSummaryDto>(
                await owner.GetAsync(mainRoot + "/guest-planning/check-ins/summary"),
                HttpStatusCode.OK);
            Assert.Equal(checkInDone.CheckedInPlaces, summary.CheckedIn);
            Assert.Equal(0, summary.CheckedInExceptions);
            Assert.False(await db.AuditLogs.AsNoTracking()
                .AnyAsync(a => a.WeddingId == freeWedding.Id && a.Action == "GUEST_CHECKED_IN"));

            // Upgrade 1 demo check-in to a real desk check-in and run Demo Gifts, then call DELETE /demo-check-in.
            var upgradedTarget = demoCheckIns[0];
            await Read<CheckInResultDto>(
                await owner.PostAsJsonAsync(mainRoot + "/guest-planning/check-ins",
                    new CheckInGuests(null, upgradedTarget.GuestId, [upgradedTarget.PlaceId])),
                HttpStatusCode.OK);
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(mainRoot + "/demo-gifts", new StartDemoGifts(0.0))).StatusCode);
            await Wait<DemoGiftProgress>(owner, mainRoot + "/demo-gifts", p => p.Status, p => p.ErrorCode);
            var giftCountBeforeReset = await db.Set<Gift>().AsNoTracking().CountAsync(g => g.WeddingId == freeWedding.Id);
            var rsvpCountBeforeReset = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(r => r.WeddingId == freeWedding.Id);

            var resetCheckIn = await Read<DemoCheckInProgress>(await owner.DeleteAsync(mainRoot + "/demo-check-in"), HttpStatusCode.OK);
            Assert.Equal("NOT_STARTED", resetCheckIn.Status);

            // Only the 1 upgraded real check-in remains; Demo RSVPs and Demo Gifts are preserved!
            var remainingMainCheckIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == freeWedding.Id && EF.Property<Guid?>(c, "ReceptionId") == mainReception.Id)
                .ToListAsync();
            var preservedRealCheckIn = Assert.Single(remainingMainCheckIns);
            Assert.Equal(upgradedTarget.PlaceId, preservedRealCheckIn.PlaceId);
            Assert.Null(preservedRealCheckIn.ExceptionReason);
            Assert.Equal(giftCountBeforeReset, await db.Set<Gift>().AsNoTracking().CountAsync(g => g.WeddingId == freeWedding.Id));
            Assert.Equal(rsvpCountBeforeReset, await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(r => r.WeddingId == freeWedding.Id));
            Assert.True(await db.AuditLogs.AsNoTracking()
                .AnyAsync(a => a.WeddingId == freeWedding.Id && a.EntityId == mainReception.Id && a.Action == "DEMO_CHECKIN_RESET"));

            // 4. Second reception under OPTIONAL policy with 0 RSVPs and MaxCapacity = 5:
            //    POST /demo-check-in checks in CounterVerified places capped at MaxCapacity (5) without locking policy!
            var optionalReception = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{freeWedding.Id}/receptions",
                    new CreateReception("Tiệc nhà gái", MaxCapacity: 10)),
                HttpStatusCode.Created);
            var optRoot = $"/api/weddings/{freeWedding.Id}/receptions/{optionalReception.Id}";

            await Read<RsvpSettingsDto>(
                await owner.PutAsJsonAsync(optRoot + "/rsvp-settings",
                    new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, AllowWalkIns: true)),
                HttpStatusCode.OK);

            var optGuests = new List<PlanningGuestDto>();
            for (var i = 0; i < 10; i++)
                optGuests.Add(await CreateGuest(owner, freeWedding.Id, optionalReception.Id, new($"Khách optional {i}", ExpectedPeople: 1, Side: "BRIDE")));

            await db.Set<WeddingReception>()
                .Where(r => r.Id == optionalReception.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.MaxCapacity, 5));

            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(optRoot + "/demo-check-in", new StartDemoCheckIn(0.0, ArrivalRate: 0.85))).StatusCode);
            var optDone = await Wait<DemoCheckInProgress>(owner, optRoot + "/demo-check-in", p => p.Status, p => p.ErrorCode);
            Assert.Equal(5, optDone.Total);
            Assert.Equal(5, optDone.Processed);
            Assert.Equal(5, optDone.CheckedInPlaces);
            Assert.Equal(0, optDone.Failed);

            var optCheckIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == freeWedding.Id && EF.Property<Guid?>(c, "ReceptionId") == optionalReception.Id)
                .ToListAsync();
            Assert.Equal(5, optCheckIns.Count);
            Assert.All(optCheckIns, c =>
            {
                Assert.Equal(DemoMarkers.CheckIn, c.ExceptionReason);
                Assert.Equal(CheckInMethod.CounterVerified, c.CheckInMethod);
                Assert.Equal("NOT_RESPONDED", c.OriginalRsvpStatus);
            });
            var optPolicy = await db.Set<ReceptionRsvpPolicy>().AsNoTracking()
                .SingleOrDefaultAsync(p => p.WeddingId == freeWedding.Id && p.ReceptionId == optionalReception.Id);
            Assert.False(optPolicy?.CheckInPolicyLocked ?? false);

            // Resetting demo check-ins and filling all 5 physical seats with real arrivals causes POST /demo-check-in to return 409 CAPACITY_EXCEEDED.
            await Read<DemoCheckInProgress>(await owner.DeleteAsync(optRoot + "/demo-check-in"), HttpStatusCode.OK);
            var ownerUserId = await db.Weddings.AsNoTracking().Where(w => w.Id == freeWedding.Id).Select(w => w.OwnerUserId).SingleAsync();
            for (var i = 0; i < 5; i++)
            {
                var slot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                    .SingleAsync(s => s.InvitationId == optGuests[i].Id && s.ArchivedAt == null);
                await InsertCheckInRow(db, freeWedding.Id, optionalReception.Id, optGuests[i].Id, slot.Id, slot.ParticipantId,
                    ownerUserId, CheckInMethod.CounterVerified, "NOT_RESPONDED", exceptionReason: null);
            }
            await AssertProblem(HttpStatusCode.Conflict, "CAPACITY_EXCEEDED",
                await owner.PostAsJsonAsync(optRoot + "/demo-check-in", new StartDemoCheckIn(0.0, ArrivalRate: 0.85)));
        });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoRsvpHandlesLocksSharedMultiReceptionPartyTokensLateAddedGuestsSlotResetAndCleanRerun() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "demo-rsvp-shared-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-rsvp-shared");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);

            var rec1 = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà trai")),
                HttpStatusCode.Created);
            var rec2 = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc nhà gái")),
                HttpStatusCode.Created);
            var root1 = $"/api/weddings/{wedding.Id}/receptions/{rec1.Id}";
            var root2 = $"/api/weddings/{wedding.Id}/receptions/{rec2.Id}";

            await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(root1 + "/rsvp-window", new SetReceptionRsvp(rec1.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);
            await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(root2 + "/rsvp-window", new SetReceptionRsvp(rec2.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);

            var created = new List<PlanningGuestDto>();
            for (var i = 0; i < 6; i++)
                created.Add(await CreateGuest(owner, wedding.Id, rec1.Id, new($"Shared test guest {i}", ExpectedPeople: 2, Side: "GROOM")));

            // Guest 0 is individually locked.
            Assert.Equal(HttpStatusCode.OK,
                (await owner.PutAsJsonAsync(root1 + "/rsvps/locks", new LockRsvps(true, [created[0].Id]))).StatusCode);

            // Guest 1 uses a migrated legacy shared multi-reception link across rec1 and rec2.
            var guest1Entity = await db.Set<ReceptionInvitation>().IgnoreQueryFilters()
                .Include(x => x.Party)
                .SingleAsync(x => x.Id == created[1].Id);
            var legacySharedToken = new string('e', 64);
            guest1Entity.InvitationToken = null;
            guest1Entity.Party!.InvitationToken = null;
            var rec2Party = new Party
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                ReceptionId = rec2.Id,
                RecipientName = guest1Entity.Party.RecipientName,
                Honorific = guest1Entity.Party.Honorific,
                Side = guest1Entity.Party.Side,
                Group = guest1Entity.Party.Group,
                InvitationToken = null
            };
            var rec2Leader = new Guest
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                PartyId = rec2Party.Id,
                FullName = guest1Entity.Party.RecipientName
            };
            rec2Party.LeaderGuestId = rec2Leader.Id;
            var siblingInRec2 = new ReceptionInvitation
            {
                Id = Guid.NewGuid(),
                WeddingId = wedding.Id,
                PartyId = rec2Party.Id,
                InvitationToken = null
            };
            siblingInRec2.Resize(1);
            db.Add(rec2Party);
            db.Add(rec2Leader);
            db.Add(siblingInRec2);
            db.Entry(siblingInRec2).Property("ReceptionId").CurrentValue = rec2.Id;
            db.AddRange(
                new LegacyPartyInvitationLink
                {
                    Id = Guid.NewGuid(),
                    Token = legacySharedToken,
                    WeddingId = wedding.Id,
                    OriginalPartyId = guest1Entity.PartyId,
                    ReceptionInvitationId = guest1Entity.Id,
                    LocalPartyId = guest1Entity.PartyId,
                    GuestIdMapJson = $$"""{"{{guest1Entity.Party.LeaderGuestId}}":"{{guest1Entity.Party.LeaderGuestId}}"}"""
                },
                new LegacyPartyInvitationLink
                {
                    Id = Guid.NewGuid(),
                    Token = legacySharedToken,
                    WeddingId = wedding.Id,
                    OriginalPartyId = guest1Entity.PartyId,
                    ReceptionInvitationId = siblingInRec2.Id,
                    LocalPartyId = rec2Party.Id,
                    GuestIdMapJson = $$"""{"{{guest1Entity.Party.LeaderGuestId}}":"{{rec2Leader.Id}}"}"""
                });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var demoPath = root1 + "/demo-rsvp";
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(demoPath, new StartDemoRsvp(0.0))).StatusCode);
            var done1 = await Wait<DemoRsvpProgress>(owner, demoPath, p => p.Status, p => p.ErrorCode);
            Assert.Equal((5, 5, 0, 1), (done1.Total, done1.Processed, done1.Failed, done1.Skipped));
            Assert.False(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == created[0].Id));
            Assert.True(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == created[1].Id));
            Assert.False(await db.Set<RsvpResponse>().IgnoreQueryFilters().AnyAsync(x => x.GuestId == siblingInRec2.Id));
            Assert.Equal(0, await db.Notifications.AsNoTracking().CountAsync(x => x.WeddingId == wedding.Id));

            // Late-added guests are filled on rerun while prior demo guests are skipped.
            for (var i = 6; i < 8; i++)
                await CreateGuest(owner, wedding.Id, rec1.Id, new($"Late guest {i}", ExpectedPeople: 2, Side: "GROOM"));

            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(demoPath, new StartDemoRsvp(0.0))).StatusCode);
            var done2 = await Wait<DemoRsvpProgress>(owner, demoPath, p => p.Status, p => p.ErrorCode);
            Assert.Equal((2, 2, 0, 6), (done2.Total, done2.Processed, done2.Failed, done2.Skipped));
            Assert.Equal(0, await db.Notifications.AsNoTracking().CountAsync(x => x.WeddingId == wedding.Id));

            // Reset restores slots to PENDING (PRIMARY + UNASSIGNED) and allows running from scratch again.
            await Read<DemoRsvpProgress>(await owner.DeleteAsync(demoPath), HttpStatusCode.OK);
            var resetSlots = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.InvitationId == created[2].Id && s.ArchivedAt == null)
                .OrderBy(s => s.Position)
                .ToListAsync();
            Assert.Equal(2, resetSlots.Count);
            Assert.Equal(("PENDING", "PRIMARY"), (resetSlots[0].AttendanceStatus, resetSlots[0].Role));
            Assert.Equal(("PENDING", "UNASSIGNED"), (resetSlots[1].AttendanceStatus, resetSlots[1].Role));
            Assert.Null(resetSlots[1].ParticipantId);

            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync(demoPath, new StartDemoRsvp(0.0))).StatusCode);
            var done3 = await Wait<DemoRsvpProgress>(owner, demoPath, p => p.Status, p => p.ErrorCode);
            Assert.Equal((7, 7, 0, 1), (done3.Total, done3.Processed, done3.Failed, done3.Skipped));
        });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OptionalDemoCheckInFirstThenDemoRsvpSecondPrunesDeclinedAndUnassignedSlotsAndSyncsSummary() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "demo-opt-then-rsvp-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-opt-then-rsvp");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);

            var reception = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc chung")),
                HttpStatusCode.Created);
            var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";

            await Read<RsvpSettingsDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-settings",
                    new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, AllowWalkIns: false)),
                HttpStatusCode.OK);

            // 30 invitations x 2 places = 60 places; NonAttendingCounts(30) => (1 DECLINED, 1 MAYBE) + 28 ATTENDING (several with partySize = 1).
            for (var i = 0; i < 30; i++)
                await CreateGuest(owner, wedding.Id, reception.Id, new($"Khách check-in trước {i}", ExpectedPeople: 2));

            // 1. Run OPTIONAL Demo Check-in FIRST (ArrivalRate = 1.0 checks in all 60 active slots across all 30 unanswered invitations).
            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(root + "/demo-check-in", new StartDemoCheckIn(0.0, ArrivalRate: 1.0))).StatusCode);
            var checkInFirst = await Wait<DemoCheckInProgress>(owner, root + "/demo-check-in", p => p.Status, p => p.ErrorCode);
            Assert.Equal(60, checkInFirst.CheckedInPlaces);

            // 2. Open RSVP window and run Demo RSVP SECOND.
            reception = await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-window",
                    new SetReceptionRsvp(reception.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);

            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(root + "/demo-rsvp", new StartDemoRsvp(0.0))).StatusCode);
            var rsvpSecond = await Wait<DemoRsvpProgress>(owner, root + "/demo-rsvp", p => p.Status, p => p.ErrorCode);
            Assert.Equal((30, 1, 1, 0), (rsvpSecond.Total, rsvpSecond.DeclinedTarget, rsvpSecond.MaybeTarget, rsvpSecond.Failed));

            // 3. Verify 0 DECLINED invitations and 0 DECLINED or UNASSIGNED slots remain checked in, and ParticipantIds match live slots.
            var checkInRows = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == wedding.Id)
                .ToListAsync();
            var slotsById = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.WeddingId == wedding.Id)
                .ToDictionaryAsync(s => s.Id);
            var rsvpsByGuestId = await db.Set<RsvpResponse>().IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.WeddingId == wedding.Id)
                .ToDictionaryAsync(r => r.GuestId);

            Assert.NotEmpty(checkInRows);
            Assert.True(checkInRows.Count < 60);
            foreach (var row in checkInRows)
            {
                Assert.True(rsvpsByGuestId.TryGetValue(row.GuestId, out var rsvp));
                Assert.NotEqual(RsvpResponse.Declined, rsvp!.Status);

                var slot = slotsById[row.PlaceId];
                Assert.Null(slot.ArchivedAt);
                Assert.NotEqual("UNASSIGNED", slot.Role);
                Assert.NotNull(slot.ParticipantId);
                Assert.NotEqual(RsvpResponse.Declined, slot.AttendanceStatus);
                Assert.Equal(slot.ParticipantId, row.ParticipantId);
            }

            var summary = await Read<CheckInSummaryDto>(
                await owner.GetAsync(root + "/guest-planning/check-ins/summary"),
                HttpStatusCode.OK);
            Assert.Equal(0, summary.CheckedInExceptions);
            Assert.Equal(checkInRows.Count, summary.CheckedIn);
        });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DemoCheckInWorkerReevaluatesLiveRealRsvpAndLivePolicySwitchMidRun() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
                new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });
            using var owner = await CoHostPermissionTests.SignIn(factory, "demo-live-drift-owner");
            var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "demo-live-drift");
            await PlanApiTests.UseBasicPlan(db, wedding.Id);

            var reception = await Read<ReceptionDto>(
                await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new CreateReception("Tiệc chung")),
                HttpStatusCode.Created);
            var root = $"/api/weddings/{wedding.Id}/receptions/{reception.Id}";

            reception = await Read<ReceptionDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-window",
                    new SetReceptionRsvp(reception.Version, DateTimeOffset.UtcNow.AddMinutes(-5), null, false)),
                HttpStatusCode.OK);
            var optSettings = await Read<RsvpSettingsDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-settings",
                    new SaveRsvpSettings(0, 0, WeddingRsvpSettings.CheckInOptional, AllowWalkIns: false)),
                HttpStatusCode.OK);

            var created = new List<PlanningGuestDto>();
            for (var i = 0; i < 6; i++)
                created.Add(await CreateGuest(owner, wedding.Id, reception.Id, new($"Khách mid-run {i}", ExpectedPeople: 2)));

            // StartCheckInAsync orders invitations by Id ascending: the highest-Id guests run last (~2.0s - 2.5s at DelaySeconds = 0.5).
            var ordered = created.OrderBy(g => g.Id).ToList();
            var shrunkDemoGuest = ordered[^2];
            var shrunkDemoToken = shrunkDemoGuest.InvitationPath!.Split('/')[^1];
            var lateRealGuest = ordered[^1];
            var lateRealToken = lateRealGuest.InvitationPath!.Split('/')[^1];

            Assert.Equal(HttpStatusCode.Accepted,
                (await owner.PostAsJsonAsync(root + "/demo-check-in", new StartDemoCheckIn(DelaySeconds: 1.5, ArrivalRate: 1.0))).StatusCode);

            // Wait until the job enters RUNNING and processes the first guest.
            using (var pollTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                while (true)
                {
                    var live = (await owner.GetFromJsonAsync<DemoCheckInProgress>(root + "/demo-check-in", pollTimeout.Token))!;
                    if (live.Processed >= 1 || live.Status is not ("QUEUED" or "RUNNING"))
                        break;
                    await Task.Delay(30, pollTimeout.Token);
                }
            }

            using var anon = factory.CreateHttpsClient();

            // Mid-run change 1: second-last queued invitation receives a Demo-marked ATTENDING RSVP shrinking 2 -> 1 place.
            await Read<RsvpDto>(
                await anon.PostAsJsonAsync($"/api/rsvp/{shrunkDemoToken}",
                    new SubmitRsvp(0, RsvpResponse.Attending, 1, DemoMarkers.Rsvp)),
                HttpStatusCode.Created);

            // Mid-run change 2: last queued invitation receives a REAL non-demo ATTENDING RSVP shrinking 2 -> 1 place (must be skipped!).
            await Read<RsvpDto>(
                await anon.PostAsJsonAsync($"/api/rsvp/{lateRealToken}",
                    new SubmitRsvp(0, RsvpResponse.Attending, 1, "Khách thật phản hồi giữa chừng")),
                HttpStatusCode.Created);

            // Mid-run change 3: owner switches RsvpCheckInPolicy from OPTIONAL -> REQUIRED while remaining unanswered guests are still queued.
            await Read<RsvpSettingsDto>(
                await owner.PutAsJsonAsync(root + "/rsvp-settings",
                    new SaveRsvpSettings(optSettings.Version, 0, WeddingRsvpSettings.CheckInRequired, AllowWalkIns: false)),
                HttpStatusCode.OK);

            var finished = await Wait<DemoCheckInProgress>(owner, root + "/demo-check-in", p => p.Status, p => p.ErrorCode);
            Assert.Equal("COMPLETED", finished.Status);

            var finalCheckIns = await db.Set<GuestCheckIn>().IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.WeddingId == wedding.Id)
                .ToListAsync();

            // 1) Real-responded late guest was skipped cleanly (0 demo check-in rows).
            Assert.DoesNotContain(finalCheckIns, c => c.GuestId == lateRealGuest.Id);
            // 2) Remaining unanswered NOT_RESPONDED guests were skipped under live REQUIRED policy (0 unconfirmed rows).
            Assert.DoesNotContain(finalCheckIns, c => c.OriginalRsvpStatus != RsvpResponse.Attending);
            // 3) shrunkDemoGuest (2 -> 1 ATTENDING) checked in ONLY its 1 live ATTENDING slot with its live ParticipantId!
            var keptCheckIn = Assert.Single(finalCheckIns);
            Assert.Equal(shrunkDemoGuest.Id, keptCheckIn.GuestId);
            Assert.Equal(CheckInMethod.Normal, keptCheckIn.CheckInMethod);
            Assert.Equal(RsvpResponse.Attending, keptCheckIn.OriginalRsvpStatus);
            var shrunkAttendingSlot = await db.Set<InvitationSlot>().IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(s => s.InvitationId == shrunkDemoGuest.Id && s.ArchivedAt == null && s.AttendanceStatus == RsvpResponse.Attending);
            Assert.Equal(shrunkAttendingSlot.Id, keptCheckIn.PlaceId);
            Assert.Equal(shrunkAttendingSlot.ParticipantId, keptCheckIn.ParticipantId);
        });

    private static async Task InsertCheckInRow(InviteMeDbContext db, Guid weddingId, Guid receptionId, Guid guestId,
        Guid placeId, Guid? participantId, Guid actorId, string method, string originalRsvpStatus, string? exceptionReason)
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
            ExceptionReason = exceptionReason,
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

    private static async Task<T> Wait<T>(HttpClient client, string path, Func<T, string> getStatus, Func<T, string?> getErrorCode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var state = (await client.GetFromJsonAsync<T>(path, timeout.Token))!;
            var status = getStatus(state);
            if (status is not ("QUEUED" or "RUNNING"))
            {
                Assert.True(status == "COMPLETED", $"{status}: {getErrorCode(state)}");
                return state;
            }
            await Task.Delay(100, timeout.Token);
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class Sprint2ScopeOverviewAndWebsiteTests
{
    [PostgreSqlFact]
    public Task S2_1_And_S2_2_ScopedReceptionsOverviewMetricsIsolationAndNoUnscopedFallback() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s2-owner");
            var workspace = await Read<WeddingWorkspaceResolutionDto>(
                await owner.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            var weddingId = workspace.PrimaryWedding!.Id;
            await EnableThreeReceptionsAnd600Places(db, weddingId);

            // 1. Unscoped local guest write must be rejected (no default Wedding/Reception fallback).
            using (var unscopedReq = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Khách Thiếu Scope", ExpectedPeople: 2).Named()) })
            {
                unscopedReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var unscopedRes = await owner.SendAsync(unscopedReq);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, unscopedRes.StatusCode);
                Assert.Equal("RECEPTION_SCOPE_REQUIRED",
                    (await unscopedRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            }

            // Create Receptions A, B, and duplicate-name C.
            var startA = new DateTimeOffset(2027, 7, 10, 4, 0, 0, TimeSpan.Zero);
            var startB = new DateTimeOffset(2027, 7, 15, 11, 0, 0, TimeSpan.Zero);
            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/receptions",
                new CreateReception("Tiệc ở quê", startA, startA.AddHours(3), "Asia/Ho_Chi_Minh", "Đà Nẵng", MaxCapacity: 250, InvitationTitle: "Lễ Vu Quy")),
                HttpStatusCode.Created);
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/receptions",
                new CreateReception("Tiệc bạn bè", startB, startB.AddHours(3), "Asia/Ho_Chi_Minh", "TP.HCM", MaxCapacity: 300, InvitationTitle: "Tiệc Báo Hỷ")),
                HttpStatusCode.Created);
            var recC = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/receptions",
                new CreateReception("Tiệc bạn bè", startB.AddDays(5), startB.AddDays(5).AddHours(3), "Asia/Ho_Chi_Minh", "Hà Nội", MaxCapacity: 100)),
                HttpStatusCode.Created);

            // Seed FRIENDS (4 places) and FAMILY (6 places) in A, and FRIENDS (5 places) in B.
            await CreateScopedGuest(owner, weddingId, recA.Id, new CreatePlanningGuest("Minh Bạn Bè A", ExpectedPeople: 4, Group: GuestGroupKind.FRIENDS).Named());
            await CreateScopedGuest(owner, weddingId, recA.Id, new CreatePlanningGuest("Bác Họ Hàng A", ExpectedPeople: 6, Group: GuestGroupKind.FAMILY).Named());
            await CreateScopedGuest(owner, weddingId, recB.Id, new CreatePlanningGuest("Hùng Bạn Bè B", ExpectedPeople: 5, Group: GuestGroupKind.FRIENDS).Named());

            // Invite Co-host scoped ONLY to Reception A and ONLY to group FRIENDS.
            using var cohost = await CoHostPermissionTests.SignIn(factory, "s2-cohost-a-friends");
            var cohostEmail = (await cohost.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("email").GetString()!;
            Assert.Equal(HttpStatusCode.Accepted, (await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/co-host-invitations",
                new CreateCoHostInvitationInput(cohostEmail, [new("GUEST_VIEW", [GuestGroupKind.FRIENDS], false, recA.Id)]))).StatusCode);
            var inviteToken = DatabaseApiFactory.GetInvitationToken(cohostEmail);
            Assert.Equal(HttpStatusCode.NoContent,
                (await cohost.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = inviteToken })).StatusCode);

            // Co-host sees ONLY Reception A and ONLY FRIENDS metrics (4 places, 1 party; never FAMILY 6 places, never B/C).
            var cohostReceptions = await Read<ReceptionDto[]>(await cohost.GetAsync($"/api/weddings/{weddingId}/receptions"));
            Assert.Single(cohostReceptions);
            Assert.Equal(recA.Id, cohostReceptions[0].Id);

            var cohostMetrics = await Read<WeddingOperationalOverviewDto>(
                await cohost.GetAsync($"/api/weddings/{weddingId}/receptions/overview-metrics"));
            Assert.Single(cohostMetrics.Receptions);
            Assert.Equal(recA.Id, cohostMetrics.Receptions[0].ReceptionId);
            Assert.Equal(1, cohostMetrics.Receptions[0].InvitedParties);
            Assert.Equal(4, cohostMetrics.Receptions[0].InvitedPlaces);
            Assert.Null(cohostMetrics.Receptions[0].AttendingRegistrations); // No RSVP_VIEW granted
            Assert.Equal(4, cohostMetrics.TotalInvitedPlacesAcrossReceptions);

            // Direct access to Reception B or C by co-host returns 404.
            Assert.Equal(HttpStatusCode.NotFound, (await cohost.GetAsync($"/api/weddings/{weddingId}/receptions/{recB.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await cohost.GetAsync($"/api/weddings/{weddingId}/receptions/{recC.Id}/guest-planning/guests")).StatusCode);
        });

    [PostgreSqlFact]
    public Task S2_3_UnitAccurate500PlacesOverviewAndOptInWebsiteScheduleWithoutLeakingHiddenReceptions() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s2-s23-owner");
            var workspace = await Read<WeddingWorkspaceResolutionDto>(
                await owner.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            var weddingId = workspace.PrimaryWedding!.Id;
            await EnableThreeReceptionsAnd600Places(db, weddingId);

            // Complete slug so public website /api/public/weddings/{slug} can be tested anonymously.
            var setup = await Read<WeddingSetupDto>(await owner.GetAsync($"/api/weddings/{weddingId}"));
            await owner.PutAsJsonAsync($"/api/weddings/{weddingId}",
                new UpdateWeddingInput("Minh & Lan", "minh-lan-s23", null, null, null, null, null, setup.Version));

            var now = DateTimeOffset.UtcNow;
            var startA = now.AddDays(30);
            var startB = now.AddDays(35);
            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/receptions",
                new CreateReception("Tiệc ở quê", startA, startA.AddHours(3), "Asia/Ho_Chi_Minh", "Đà Nẵng", MaxCapacity: 250, InvitationTitle: "Lễ Vu Quy")),
                HttpStatusCode.Created);
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/receptions",
                new CreateReception("Tiệc bạn bè", startB, startB.AddHours(3), "Asia/Ho_Chi_Minh", "TP.HCM", MaxCapacity: 300, InvitationTitle: "Tiệc Báo Hỷ")),
                HttpStatusCode.Created);
            var recPrivate = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/receptions",
                new CreateReception("Tiệc nội bộ VIP", startB.AddDays(2), startB.AddDays(2).AddHours(3), "Asia/Ho_Chi_Minh", "Biệt thự riêng", MaxCapacity: 50)),
                HttpStatusCode.Created);

            // Open RSVP on A so MA can respond with 1 ATTENDING while leaving 3 unnamed slots empty!
            await owner.PutAsJsonAsync($"/api/weddings/{weddingId}/receptions/{recA.Id}/rsvp-window",
                new SetReceptionRsvp(recA.Version, now.AddHours(-1), startA.AddDays(-1), false));

            // Seed A = 200 places (20 parties * 10 places), B = 300 places (30 parties * 10 places), including overlapping Nguyễn Văn Minh!
            Guid firstInvAId = Guid.Empty;
            for (var i = 0; i < 20; i++)
            {
                var name = i == 0 ? "Nguyễn Văn Minh" : $"Khách Quê {i + 1}";
                var created = await CreateScopedGuest(owner, weddingId, recA.Id,
                    new CreatePlanningGuest(name, Phone: i == 0 ? "0901112233" : null, ExpectedPeople: 10).Named());
                if (i == 0) firstInvAId = created.Id;
            }
            for (var i = 0; i < 30; i++)
            {
                var name = i == 0 ? "Nguyễn Văn Minh" : $"Khách Bạn Bè {i + 1}";
                await CreateScopedGuest(owner, weddingId, recB.Id,
                    new CreatePlanningGuest(name, Phone: i == 0 ? "0901112233" : null, ExpectedPeople: 10).Named());
            }

            // Simulate MA responding ATTENDING for 1 named slot while the 9 others have not answered!
            var maInv = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Include(x => x.Members).SingleAsync(x => x.Id == firstInvAId);
            var primarySlot = maInv.Members.OrderBy(s => s.InvitationOrder).First();
            primarySlot.AttendanceStatus = "ATTENDING";
            var rsvpRow = RsvpResponse.Create(weddingId, firstInvAId, now);
            rsvpRow.Submit(RsvpResponse.Attending, 1, 0, now);
            db.Add(rsvpRow);
            db.Entry(rsvpRow).Property("ReceptionId").CurrentValue = recA.Id;
            await db.SaveChangesAsync();

            var overview = await Read<WeddingOperationalOverviewDto>(
                await owner.GetAsync($"/api/weddings/{weddingId}/receptions/overview-metrics"));
            var sqlPlacesA = await db.Set<Guest>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(s => s.WeddingId == weddingId && s.ArchivedAt == null && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(i => i.Id == s.ReceptionInvitationId && EF.Property<Guid?>(i, "ReceptionId") == recA.Id));
            var sqlPlacesB = await db.Set<Guest>().IgnoreQueryFilters().AsNoTracking()
                .CountAsync(s => s.WeddingId == weddingId && s.ArchivedAt == null && db.Set<ReceptionInvitation>().IgnoreQueryFilters().Any(i => i.Id == s.ReceptionInvitationId && EF.Property<Guid?>(i, "ReceptionId") == recB.Id));
            Assert.Equal(200, sqlPlacesA);
            Assert.Equal(300, sqlPlacesB);
            Assert.Equal(500, overview.TotalInvitedPlacesAcrossReceptions);

            var metricA = overview.Receptions.Single(r => r.ReceptionId == recA.Id);
            var metricB = overview.Receptions.Single(r => r.ReceptionId == recB.Id);
            Assert.Equal(20, metricA.InvitedParties);
            Assert.Equal(200, metricA.InvitedPlaces);
            Assert.Equal(200, metricA.NamedGuests); // every person of the 20 parties has a name
            Assert.Equal(1, metricA.AttendingRegistrations); // The 9 silent people on responded MA are NOT counted as responded people!
            Assert.Equal(19, metricA.UnrespondedParties);
            Assert.Equal(190, metricA.UnrespondedPlaces);
            Assert.Equal(30, metricB.InvitedParties);
            Assert.Equal(300, metricB.InvitedPlaces);

            // 2. Adding standalone "Lễ gia tiên" milestone does NOT create a WeddingReception or guest list!
            var recCountBefore = await db.Set<WeddingReception>().AsNoTracking().CountAsync(r => r.WeddingId == weddingId);
            var giaTien = await Read<WeddingEventDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/events",
                new SaveWeddingEvent("Lễ gia tiên", "Nghi lễ tại tư gia", startA.AddHours(-3), startA.AddHours(-2), "Asia/Ho_Chi_Minh", "Tư gia", "Đà Nẵng", null, 1)),
                HttpStatusCode.Created);
            var recCountAfter = await db.Set<WeddingReception>().AsNoTracking().CountAsync(r => r.WeddingId == weddingId);
            Assert.Equal(recCountBefore, recCountAfter);

            // 3. Opt-in website schedule: publish V4 website referencing ONLY giaTien + recA (NOT recB or recPrivate).
            var templates = await Read<PublicStoryTemplateDto[]>(await owner.GetAsync("/api/story-templates"));
            var templateKey = templates[0].Key;

            // Foreign reception reference from another wedding W2 is rejected!
            using var otherOwner = await CoHostPermissionTests.SignIn(factory, "s2-w2-owner");
            var w2 = (await Read<WeddingWorkspaceResolutionDto>(
                await otherOwner.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()))).PrimaryWedding!.Id;
            var w2Rec = await Read<ReceptionDto>(await otherOwner.PostAsJsonAsync($"/api/weddings/{w2}/receptions",
                new CreateReception("Tiệc W2")), HttpStatusCode.Created);

            var badDoc = BuildV4WebsiteDocument(templateKey, [giaTien.Id, $"reception:{w2Rec.Id}"], []);
            var badSave = await owner.PutAsJsonAsync($"/api/weddings/{weddingId}/website", new { expectedVersion = 0, document = badDoc });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badSave.StatusCode);
            Assert.Equal("WEBSITE_EVENT_NOT_OWNED", (await badSave.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

            // Even if shared content.events carried recPrivate in draft, PublicProjection strips un-opted-in receptions!
            var leakedSharedEvent = new
            {
                id = $"reception:{recPrivate.Id}",
                title = "Tiệc nội bộ VIP",
                timeZoneId = "Asia/Ho_Chi_Minh",
                venueName = "Biệt thự riêng",
                sortOrder = 99
            };
            var goodDoc = BuildV4WebsiteDocument(templateKey, [giaTien.Id, $"reception:{recA.Id}"], [leakedSharedEvent]);
            var savedWeb = await Read<WebsiteDto>(await owner.PutAsJsonAsync($"/api/weddings/{weddingId}/website",
                new { expectedVersion = 0, document = goodDoc }));
            await Read<WebsiteDto>(await owner.PostAsJsonAsync($"/api/weddings/{weddingId}/website/publish",
                new { expectedVersion = savedWeb.Version }));

            using var anon = factory.CreateClient();
            var pubWeb = await anon.GetStringAsync("/api/public/weddings/minh-lan-s23");
            Assert.Contains("Lễ gia tiên", pubWeb);
            Assert.Contains("Lễ Vu Quy", pubWeb);
            Assert.DoesNotContain("Tiệc nội bộ VIP", pubWeb);
            Assert.DoesNotContain("Biệt thự riêng", pubWeb);
            Assert.DoesNotContain(recPrivate.Id.ToString(), pubWeb);
            Assert.DoesNotContain("Tiệc Báo Hỷ", pubWeb);
        });

    private static JsonElement BuildV4WebsiteDocument(string templateKey, string[] optedInEventIds, object[] sharedEvents) =>
        JsonSerializer.SerializeToElement(new
        {
            kind = "wedding-website",
            schemaVersion = 4,
            builderVersion = 2,
            templateKey,
            navigationMode = "one-page",
            content = new
            {
                groom = new { displayName = "Minh", fullName = "Nguyễn Văn Minh" },
                bride = new { displayName = "Lan", fullName = "Trần Thị Lan" },
                events = sharedEvents,
                eventsEnabled = true,
            },
            appearance = new { motion = "template" },
            pages = new object[]
            {
                new
                {
                    id = "home",
                    slug = "",
                    title = "Trang chủ",
                    visible = true,
                    isHome = true,
                    sections = new object[]
                    {
                        new { id = "sec-hero", type = "hero", variant = "floral", visible = true, content = new { title = "Minh & Lan" } },
                        new { id = "sec-events", type = "events", variant = "cards", visible = true, content = new { title = "Lịch trình", eventIds = optedInEventIds } }
                    }
                }
            }
        });

    private static async Task EnableThreeReceptionsAnd600Places(InviteMe.Infrastructure.Persistence.InviteMeDbContext db, Guid weddingId)
    {
        var premium = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Premium);
        premium.Update(premium.Name, premium.Price,
            (PlanLimits.Parse(premium.LimitsJson) with { Receptions = 3, GuestPlaces = 600 }).ToJson(), premium.Status);
        foreach (var sub in await db.Set<Subscription>().Where(s => s.WeddingId == weddingId && s.Status == Subscription.Active).ToListAsync())
            sub.Cancel();
        var ownerId = await db.Weddings.AsNoTracking().Where(w => w.Id == weddingId).Select(w => w.OwnerUserId).SingleAsync();
        db.Add(Subscription.ForWedding(ownerId, premium.Id, weddingId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private static async Task<PlanningGuestDto> CreateScopedGuest(HttpClient client, Guid weddingId, Guid receptionId, CreatePlanningGuest input)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/receptions/{receptionId}/guest-planning/guests")
        { Content = JsonContent.Create(input) };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await Read<PlanningGuestDto>(await client.SendAsync(req), HttpStatusCode.Created);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        if (response.StatusCode != expected)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.Fail($"Expected {(int)expected} {expected}, got {(int)response.StatusCode} {response.StatusCode}: {body}");
        }
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}

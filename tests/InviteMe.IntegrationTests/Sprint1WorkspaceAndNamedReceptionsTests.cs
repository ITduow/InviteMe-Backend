using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InviteMe.IntegrationTests;

[Trait("Category", "PostgreSQL")]
public sealed class Sprint1WorkspaceAndNamedReceptionsTests
{
    private const string LastMainMigration = "20261210230002_AddArrivalMemberNames";

    [PostgreSqlFact]
    public Task S1_1_ConcurrentWorkspaceInitCreatesSingleDraftWorkspaceAndSkipsStaffAccounts() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            // 1. W0 couple logs in across 3 concurrent tabs + retry -> exactly 1 Wedding, 1 Free Subscription, 0 Receptions.
            using var w0Client = await CoHostPermissionTests.SignIn(factory, "s1-w0-couple");
            var concurrentResolutions = await Task.WhenAll(
                w0Client.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()),
                w0Client.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()),
                w0Client.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            Assert.All(concurrentResolutions, res => Assert.Equal(HttpStatusCode.OK, res.StatusCode));
            var bodies = await Task.WhenAll(concurrentResolutions.Select(r => r.Content.ReadFromJsonAsync<WeddingWorkspaceResolutionDto>()));
            var primaryId = bodies[0]!.PrimaryWedding!.Id;
            Assert.All(bodies, b =>
            {
                Assert.NotNull(b?.PrimaryWedding);
                Assert.Equal(primaryId, b!.PrimaryWedding!.Id);
                Assert.Single(b.Workspaces);
                Assert.False(b.RequiresSelection);
            });
            Assert.Single(bodies, b => b!.Created);

            var retry = await Read<WeddingWorkspaceResolutionDto>(
                await w0Client.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            Assert.False(retry.Created);
            Assert.Equal(primaryId, retry.PrimaryWedding!.Id);

            var w0Account = await w0Client.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var w0UserId = w0Account.GetProperty("id").GetGuid();
            Assert.Equal(1, await db.Weddings.AsNoTracking().CountAsync(w => w.OwnerUserId == w0UserId));
            Assert.Equal(1, await db.Set<Subscription>().AsNoTracking().CountAsync(s => s.WeddingId == primaryId && s.Status == Subscription.Active));
            Assert.Equal(0, await db.Set<WeddingReception>().AsNoTracking().CountAsync(r => r.WeddingId == primaryId));

            // Temporary slug can be completed once on Free plan without CustomSlug; second slug change requires upgrade.
            var setup = await Read<WeddingSetupDto>(await w0Client.GetAsync($"/api/weddings/{primaryId}"));
            Assert.True(WeddingSlug.IsGeneratedTemporary(setup.Slug));
            Assert.Equal("DRAFT", setup.Status);
            var completedSlug = await Read<WeddingSetupDto>(await w0Client.PutAsJsonAsync($"/api/weddings/{primaryId}",
                new UpdateWeddingInput("Minh & Lan", "minh-va-lan-s1", null, null, null, null, null, setup.Version)));
            Assert.Equal("minh-va-lan-s1", completedSlug.Slug);
            var secondChange = await w0Client.PutAsJsonAsync($"/api/weddings/{primaryId}",
                new UpdateWeddingInput("Minh & Lan", "minh-va-lan-s1-2", null, null, null, null, null, completedSlug.Version));
            Assert.Equal(HttpStatusCode.Forbidden, secondChange.StatusCode);

            // 2. Staff / Co-host invited to W1 never auto-creates an owned Wedding.
            await PlanApiTests.UseBasicPlan(db, primaryId);
            using var staffClient = await CoHostPermissionTests.SignIn(factory, "s1-staff-only");
            var staffMe = await staffClient.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var staffId = staffMe.GetProperty("id").GetGuid();
            var staffEmail = staffMe.GetProperty("email").GetString()!;

            Assert.Equal(HttpStatusCode.Accepted, (await w0Client.PostAsJsonAsync($"/api/weddings/{primaryId}/co-host-invitations",
                new CreateCoHostInvitationInput(staffEmail, [new("GUEST_VIEW", [], true)]))).StatusCode);

            // Before accepting, pending invite suppresses auto-creation.
            var pendingResolve = await Read<WeddingWorkspaceResolutionDto>(
                await staffClient.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            Assert.False(pendingResolve.Created);
            Assert.Null(pendingResolve.PrimaryWedding);
            Assert.Equal(0, await db.Weddings.AsNoTracking().CountAsync(w => w.OwnerUserId == staffId));

            var inviteToken = DatabaseApiFactory.GetInvitationToken(staffEmail);
            Assert.Equal(HttpStatusCode.NoContent,
                (await staffClient.PostAsJsonAsync("/api/co-host-invitations/accept", new { token = inviteToken })).StatusCode);

            // After accepting, staff resolves directly to the invited workspace without owning any Wedding.
            var activeResolve = await Read<WeddingWorkspaceResolutionDto>(
                await staffClient.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            Assert.False(activeResolve.Created);
            Assert.Equal(primaryId, activeResolve.PrimaryWedding!.Id);
            Assert.False(activeResolve.PrimaryWedding.IsOwner);
            Assert.Equal(0, await db.Weddings.AsNoTracking().CountAsync(w => w.OwnerUserId == staffId));

            // 3. Legacy owner with multiple weddings preserves all and sets RequiresSelection until PreferredWeddingId is given.
            using var multiOwner = await CoHostPermissionTests.SignIn(factory, "s1-legacy-multi");
            var legacyA = await CoHostPermissionTests.CreateWedding(db, multiOwner, "s1-multi-a");
            var legacyB = await CoHostPermissionTests.CreateWedding(db, multiOwner, "s1-multi-b");
            var multiResolve = await Read<WeddingWorkspaceResolutionDto>(
                await multiOwner.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            Assert.Equal(2, multiResolve.Workspaces.Count);
            Assert.True(multiResolve.RequiresSelection);
            var selectedResolve = await Read<WeddingWorkspaceResolutionDto>(
                await multiOwner.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput(PreferredWeddingId: legacyB.Id)));
            Assert.Equal(legacyB.Id, selectedResolve.PrimaryWedding!.Id);
            Assert.False(selectedResolve.RequiresSelection);
        });

    [PostgreSqlFact]
    public Task S1_2_And_S1_3_NamedReceptionsDuplicateNamesQuotaValidationAndDraftReadiness() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.Database.MigrateAsync();
            await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!,
                additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

            using var owner = await CoHostPermissionTests.SignIn(factory, "s1-w1-owner");
            var workspace = await Read<WeddingWorkspaceResolutionDto>(
                await owner.PostAsJsonAsync("/api/weddings/workspace", new ResolveWorkspaceInput()));
            var weddingId = workspace.PrimaryWedding!.Id;

            // Configure W1 plan to allow 3 receptions and 600 guest places (QA fixture W1).
            var premium = await db.Set<Plan>().SingleAsync(p => p.Code == Plan.Premium);
            premium.Update(premium.Name, premium.Price,
                (PlanLimits.Parse(premium.LimitsJson) with { Receptions = 3, GuestPlaces = 600 }).ToJson(), premium.Status);
            foreach (var sub in await db.Set<Subscription>().Where(s => s.WeddingId == weddingId && s.Status == Subscription.Active).ToListAsync())
                sub.Cancel();
            db.Add(Subscription.ForWedding((await db.Weddings.AsNoTracking().SingleAsync(w => w.Id == weddingId)).OwnerUserId, premium.Id, weddingId, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var recPath = $"/api/weddings/{weddingId}/receptions";
            var startA = new DateTimeOffset(2027, 6, 15, 4, 0, 0, TimeSpan.Zero); // 11:00 ICT
            var startB = new DateTimeOffset(2027, 6, 20, 11, 0, 0, TimeSpan.Zero); // 18:00 ICT

            // Create A, B, and C (duplicate name "Tiệc bạn bè" with distinct ID/schedule).
            var recA = await Read<ReceptionDto>(await owner.PostAsJsonAsync(recPath, new CreateReception(
                "Tiệc ở quê", startA, startA.AddHours(3), "Asia/Ho_Chi_Minh", "Đà Nẵng Palace", "Đà Nẵng",
                MaxCapacity: 250, InvitationTitle: "Lễ Vu Quy", WelcomeAt: startA.AddMinutes(-30),
                MapUrl: "https://maps.example.test/da-nang")), HttpStatusCode.Created);
            var recB = await Read<ReceptionDto>(await owner.PostAsJsonAsync(recPath, new CreateReception(
                "Tiệc bạn bè", startB, startB.AddHours(3), "Asia/Ho_Chi_Minh", "White Palace", "TP.HCM",
                MaxCapacity: 300, InvitationTitle: "Tiệc Báo Hỷ")), HttpStatusCode.Created);

            // Draft C created with only Name (no capacity yet) -> ReadyForGuests == false, blocks guest allocation until capacity set!
            var recC = await Read<ReceptionDto>(await owner.PostAsJsonAsync(recPath, new CreateReception("Tiệc bạn bè")), HttpStatusCode.Created);
            Assert.NotEqual(recB.Id, recC.Id);
            Assert.Equal("Tiệc bạn bè", recC.Name);
            Assert.False(recC.ReadyForGuests);
            Assert.False(recC.ReadyForPublish);

            using (var draftGuestReq = new HttpRequestMessage(HttpMethod.Post, $"{recPath}/{recC.Id}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Khách Nháp", ExpectedPeople: 2).Named()) })
            {
                draftGuestReq.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                var draftGuestRes = await owner.SendAsync(draftGuestReq);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, draftGuestRes.StatusCode);
                Assert.Equal("RECEPTION_CAPACITY_REQUIRED", (await draftGuestRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            }

            // Concurrent 4th reception (N+1) is blocked by plan limit!
            var overQuota = await Task.WhenAll(
                owner.PostAsJsonAsync(recPath, new CreateReception("Tiệc thứ 4A", MaxCapacity: 20)),
                owner.PostAsJsonAsync(recPath, new CreateReception("Tiệc thứ 4B", MaxCapacity: 20)));
            Assert.All(overQuota, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
            Assert.Equal(3, await db.Set<WeddingReception>().AsNoTracking().CountAsync(r => r.WeddingId == weddingId));

            // Add guest to A and rename B -> A's token, ID, and configuration stay 100% untouched.
            PlanningGuestDto guestA;
            using (var reqA = new HttpRequestMessage(HttpMethod.Post, $"{recPath}/{recA.Id}/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest("Nguyễn Văn Minh", ExpectedPeople: 4).Named()) })
            {
                reqA.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                guestA = await Read<PlanningGuestDto>(await owner.SendAsync(reqA), HttpStatusCode.Created);
            }
            var renamedB = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"{recPath}/{recB.Id}",
                new UpdateReception(recB.Version, "Tiệc bạn bè Sài Gòn", recB.StartsAt, recB.EndsAt, recB.Timezone,
                    recB.VenueName, recB.VenueAddress, recB.RsvpDeadline, recB.MaxCapacity,
                    InvitationTitle: "Đêm Tiệc Báo Hỷ")));
            Assert.Equal(recB.Id, renamedB.Id);
            Assert.Equal("Tiệc bạn bè Sài Gòn", renamedB.Name);
            var reloadedA = await Read<ReceptionDto>(await owner.GetAsync($"{recPath}/{recA.Id}"));
            Assert.Equal(("Tiệc ở quê", "Lễ Vu Quy", 250), (reloadedA.Name, reloadedA.InvitationTitle, reloadedA.MaxCapacity));
            var storedTokenPathA = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().AsNoTracking()
                .Where(g => g.Id == guestA.Id)
                .Select(g => "/invite/" + g.InvitationToken)
                .SingleAsync();
            Assert.Equal(guestA.InvitationPath, storedTokenPathA);

            // S1.3 validation cases: lowering capacity below allocated (4), negative capacity, bad times, unsafe URL, stale version.
            var belowAllocated = await owner.PutAsJsonAsync($"{recPath}/{recA.Id}",
                new UpdateReception(reloadedA.Version, reloadedA.Name, reloadedA.StartsAt, reloadedA.EndsAt, reloadedA.Timezone,
                    reloadedA.VenueName, reloadedA.VenueAddress, null, 3));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, belowAllocated.StatusCode);
            Assert.Equal("CAPACITY_BELOW_ALLOCATED", (await belowAllocated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"{recPath}/{recA.Id}",
                new UpdateReception(reloadedA.Version, reloadedA.Name, reloadedA.StartsAt, reloadedA.EndsAt, reloadedA.Timezone,
                    reloadedA.VenueName, reloadedA.VenueAddress, null, -5))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"{recPath}/{recA.Id}",
                new UpdateReception(reloadedA.Version, "", reloadedA.StartsAt, reloadedA.EndsAt, reloadedA.Timezone,
                    reloadedA.VenueName, reloadedA.VenueAddress, null, 250))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"{recPath}/{recA.Id}",
                new UpdateReception(reloadedA.Version, reloadedA.Name, startA, startA.AddHours(-1), reloadedA.Timezone,
                    reloadedA.VenueName, reloadedA.VenueAddress, null, 250))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"{recPath}/{recA.Id}",
                new UpdateReception(reloadedA.Version, reloadedA.Name, startA, startA.AddHours(2), reloadedA.Timezone,
                    reloadedA.VenueName, reloadedA.VenueAddress, null, 250, WelcomeAt: startA.AddMinutes(5)))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync($"{recPath}/{recA.Id}",
                new UpdateReception(reloadedA.Version, reloadedA.Name, startA, startA.AddHours(2), reloadedA.Timezone,
                    reloadedA.VenueName, reloadedA.VenueAddress, null, 250, MapUrl: "ftp://unsafe.example.test"))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync($"{recPath}/{recB.Id}",
                new UpdateReception(recB.Version, "Stale version", recB.StartsAt, recB.EndsAt, recB.Timezone,
                    recB.VenueName, recB.VenueAddress, null, 300))).StatusCode);
        });

    [PostgreSqlFact]
    public Task S1_4_MigrationBackfillsLegacyMainReceptionTypesWithoutChangingIds() =>
        SchemaV2MigrationTests.InDatabase(async db =>
        {
            await db.GetService<IMigrator>().MigrateAsync(LastMainMigration);

            var ownerId = Guid.NewGuid();
            var wedding1 = Guid.NewGuid();
            var wedding2 = Guid.NewGuid();
            var groomId = Guid.NewGuid();
            var brideId = Guid.NewGuid();
            var jointId = Guid.NewGuid();
            var unclassifiedId = Guid.NewGuid();

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO inviteme.users(id, email, full_name, status)
                VALUES ({ownerId}, 's1-upgrade@example.test', 'Upgrade Owner', 'ACTIVE');
                INSERT INTO inviteme.weddings(id, owner_user_id, title, slug)
                VALUES ({wedding1}, {ownerId}, 'Legacy Wedding 1', 'legacy-w1'),
                       ({wedding2}, {ownerId}, 'Legacy Wedding 2', 'legacy-w2');
                INSERT INTO inviteme.wedding_settings(wedding_id) VALUES ({wedding1}), ({wedding2});
                INSERT INTO inviteme.wedding_receptions("Id", "WeddingId", "Type", "IsLegacy", "Status", "Timezone", "Version", "CreatedAt", "UpdatedAt")
                VALUES ({groomId}, {wedding1}, 'GROOM', FALSE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 1, NOW(), NOW()),
                       ({brideId}, {wedding1}, 'BRIDE', FALSE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 1, NOW(), NOW()),
                       ({jointId}, {wedding1}, 'JOINT', FALSE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 1, NOW(), NOW()),
                       ({unclassifiedId}, {wedding2}, 'UNCLASSIFIED', TRUE, 'ACTIVE', 'Asia/Ho_Chi_Minh', 1, NOW(), NOW());
                """);

            await db.Database.MigrateAsync();

            var migrated = await db.Set<WeddingReception>().AsNoTracking()
                .Where(r => r.WeddingId == wedding1 || r.WeddingId == wedding2)
                .ToDictionaryAsync(r => r.Id, r => r.Name);
            Assert.Equal("Tiệc nhà trai", migrated[groomId]);
            Assert.Equal("Tiệc nhà gái", migrated[brideId]);
            Assert.Equal("Tiệc chung", migrated[jointId]);
            Assert.Equal("Tiệc cưới", migrated[unclassifiedId]);

            await db.Database.OpenConnectionAsync();
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = """
                SELECT count(*) FROM information_schema.columns
                WHERE table_schema = 'inviteme' AND table_name = 'wedding_receptions' AND column_name IN ('Type', 'IsLegacy')
                """;
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
        });

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode? expected = null)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (expected.HasValue)
            Assert.True(response.StatusCode == expected.Value, $"Expected {expected.Value}, got {response.StatusCode}: {body}");
        else
            Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.AI.ThankYouMessages;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.AI.ThankYouTemplates;
using InviteMe.Application.Features.Guests.Reception;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Rsvps;
using InviteMe.Application.Features.Seating.Planning;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Features.Weddings.Setup;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Features.Weddings.Website;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Rsvps;
using InviteMe.Domain.Seating;
using InviteMe.Domain.Weddings;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace InviteMe.IntegrationTests;

/// <summary>
/// Plans per wedding: the seeded catalogue, FREE for new weddings, legacy (unlimited) for weddings that predate plans,
/// the guest limit on create/import/restore, the custom slug rule and an upgrade.
/// </summary>
public sealed class PlanApiTests
{
    private const string Password = "Test-only-Pass123!";

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task NewWeddingsStartFreeAndTheGuestLimitHoldsUntilAnUpgrade() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var anonymous = factory.CreateHttpsClient();
        var plans = (await anonymous.GetFromJsonAsync<List<PlanDto>>("/api/plans"))!;
        Assert.Equal(new[] { (Plan.Free, 0m, (int?)50), (Plan.Basic, 299_000m, (int?)null), (Plan.Premium, 699_000m, (int?)null) },
            plans.Select(x => (x.Code, x.Price, x.Limits.GuestPlaces)).ToArray());
        Assert.Equal((false, true, 14), (plans[0].Limits.CustomSlug, plans[0].Limits.BrandingBadge, plans[0].Limits.PublicLinkDaysAfterWedding));

        using var owner = await SignIn(factory, "plan-owner");
        var eventAt = DateTimeOffset.UtcNow.AddMonths(3);
        var wedding = await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings", new CreateWeddingInput("Plan wedding", "plan-wedding",
            eventAt, "Hall", "Address", 180, eventAt.AddDays(-7))), HttpStatusCode.Created);
        var w = wedding.Id;
        var plan = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!;
        Assert.Equal((Plan.Free, false, 0, (int?)50), (plan.PlanCode, plan.Legacy, plan.Usage.GuestPlaces, plan.Limits.GuestPlaces));
        Assert.Equal(eventAt.AddDays(14).ToUnixTimeSeconds(), plan.PublicLinkUntil!.Value.ToUnixTimeSeconds());

        // Capacity of the venue is free to set; the plan limits the expected people of the guest list.
        var reception = await ReceptionFixture.Create(db, w);
        Assert.Equal(HttpStatusCode.Created, (await Import(owner, w, reception.Id, 45)).StatusCode);
        await AssertLimit(await Import(owner, w, reception.Id, 6), "guestPlaces", 50, 45, 6, Plan.Basic);
        Assert.Equal(HttpStatusCode.Created, (await AddGuest(owner, w, reception.Id, 5)).StatusCode);
        await AssertLimit(await AddGuest(owner, w, reception.Id, 1), "guestPlaces", 50, 50, 1, Plan.Basic);
        Assert.Equal(50, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);

        // FREE keeps the slug chosen at creation.
        await AssertLimit(await owner.PutAsJsonAsync($"/api/weddings/{w}", Update(wedding, "plan-wedding-new")), "customSlug", null, 0, 1, Plan.Basic);
        var same = await Read<WeddingSetupDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}", Update(wedding, "plan-wedding") with { Capacity = 200 }), HttpStatusCode.OK);

        // After an upgrade both rules open up; a stranger cannot read the plan of the wedding.
        await UseBasicPlan(db, w);
        Assert.Equal(Plan.Basic, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.PlanCode);
        Assert.Equal(HttpStatusCode.Created, (await Import(owner, w, reception.Id, 6)).StatusCode);
        Assert.Equal("plan-wedding-new", (await Read<WeddingSetupDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}", Update(same, "plan-wedding-new")), HttpStatusCode.OK)).Slug);
        using var stranger = await SignIn(factory, "plan-stranger");
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"/api/weddings/{w}/plan")).StatusCode);

        // The old address stays with this wedding: nobody else can take it, the owner can go back to it.
        Assert.Equal(HttpStatusCode.Conflict, (await stranger.PostAsJsonAsync("/api/weddings", new CreateWeddingInput("Other", "plan-wedding",
            eventAt, "Hall", "Address", 100, eventAt.AddDays(-7)))).StatusCode);
        Assert.False((await stranger.GetFromJsonAsync<WeddingSlugAvailability>("/api/weddings/check-slug?slug=plan-wedding"))!.Available);
        var renamed = await owner.GetFromJsonAsync<WeddingSetupDto>($"/api/weddings/{w}");
        Assert.Equal("plan-wedding", (await Read<WeddingSetupDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}", Update(renamed!, "plan-wedding")), HttpStatusCode.OK)).Slug);
        var previousSlugs = System.Text.Json.JsonDocument.Parse(
            (await db.WeddingSettings.SingleAsync(x => x.WeddingId == w)).PreviousSlugsJson).RootElement;
        Assert.Equal(new[] { "plan-wedding-new" }, previousSlugs.EnumerateArray()
            .Select(x => x.GetProperty("slug").GetString()).ToArray());
        Assert.Equal(1, await db.Set<Subscription>().CountAsync(x => x.WeddingId == w && x.Status == Subscription.Active));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SeededPlansCarryTheirReceptionLimit() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
        using var anonymous = factory.CreateHttpsClient();
        var plans = (await anonymous.GetFromJsonAsync<List<PlanDto>>("/api/plans"))!;
        Assert.Equal(new[] { (Plan.Free, (int?)1), (Plan.Basic, 3), (Plan.Premium, (int?)null) },
            plans.Select(x => (x.Code, x.Limits.Receptions)).ToArray());
        // Stored in the row itself, not only the read-side default of a missing field.
        Assert.Equal(new[] { "1", "3", "null" }, await db.Database.SqlQueryRaw<string>(
            "SELECT (limits_json->'receptions')::text AS \"Value\" FROM inviteme.plans WHERE code IN ('FREE','BASIC','PREMIUM') ORDER BY price").ToArrayAsync());
        Assert.All(plans, p => Assert.True(p.Limits.PremiumTemplates));
        Assert.Equal(new[] { "true", "true", "true" }, await db.Database.SqlQueryRaw<string>(
            "SELECT limits_json->>'premiumTemplates' AS \"Value\" FROM inviteme.plans WHERE code IN ('FREE','BASIC','PREMIUM') ORDER BY price").ToArrayAsync());
        Assert.Equal(new[] { (Plan.Free, (int?)0), (Plan.Basic, 15), (Plan.Premium, 50) },
            plans.Select(x => (x.Code, x.Limits.AiThankYouRuns)).ToArray());
        Assert.Equal(new[] { "0", "15", "50" }, await db.Database.SqlQueryRaw<string>(
            "SELECT limits_json->>'aiThankYouRuns' AS \"Value\" FROM inviteme.plans WHERE code IN ('FREE','BASIC','PREMIUM') ORDER BY price").ToArrayAsync());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task FreePlanCanUseAllWebsiteTemplatesRegardlessOfAccessTier() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
        using var owner = await SignIn(factory, "free-template-owner");
        var ownerId = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        var w = await CreateFreeWedding(owner, "free-all-templates");

        // Publish a story template tagged AccessTier = PREMIUM and verify a FREE wedding can save and publish with it.
        var colors = new StoryThemeColors("#F4DADC", "#FFFAF5", "#805459", "#3A2A2C");
        var config = new StoryTemplateConfig("royal-free-test", "Royal Test",
            [new StorySection("hero", "floral"), new StorySection("rsvp", "default")],
            new StoryTheme(colors, "Georgia", "Georgia"),
            [new StoryPalette("blush", "Blush", colors)], ["Georgia"], AccessTier: "PREMIUM");
        var now = DateTimeOffset.UtcNow;
        var template = StoryTemplate.Create(Guid.NewGuid(), config.Key, config.Name,
            JsonSerializer.Serialize(config, StoryTemplateContract.Json), ownerId, now);
        template.Publish(ownerId, now);
        db.StoryTemplates.Add(template);
        await db.SaveChangesAsync();

        var doc = JsonSerializer.SerializeToElement(new
        {
            kind = "wedding-website",
            schemaVersion = 4,
            builderVersion = 2,
            templateKey = config.Key,
            templateVersion = 1,
            navigationMode = "one-page",
            content = new { groom = new { displayName = "An" }, bride = new { displayName = "Bình" } },
            appearance = new { paletteId = "blush", fontHeading = "Georgia", fontBody = "Georgia" },
            pages = new[]
            {
                new
                {
                    id = "home", slug = "", title = "Ngày vui", isHome = true,
                    sections = new object[]
                    {
                        new { id = "hero", type = "hero", variant = "floral", content = new { title = "Ngày vui của chúng mình" } },
                        new { id = "countdown", type = "countdown", variant = "classic", content = new { targetDate = (string?)null } },
                        new { id = "rsvp", type = "rsvp", variant = "default", content = new { title = "Xác nhận tham dự" } }
                    }
                }
            }
        }, StoryTemplateContract.Json);

        var saved = await Read<WebsiteDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}/website", new SaveWebsite(0, doc)), HttpStatusCode.OK);
        var countdownContent = saved.Document!.Value.GetProperty("pages")[0].GetProperty("sections")[1].GetProperty("content");
        Assert.False(countdownContent.TryGetProperty("targetDate", out _));
        var published = await Read<WebsiteDto>(await owner.PostAsJsonAsync($"/api/weddings/{w}/website/publish", new { expectedVersion = saved.Version }), HttpStatusCode.OK);
        Assert.Equal("PUBLISHED", published.Status);
        var snapshotCount = await db.WeddingWebsiteVersions.CountAsync(x => x.WeddingId == w);
        var publishAuditCount = await db.AuditLogs.CountAsync(x => x.WeddingId == w && x.Action == "WEBSITE_PUBLISHED");
        var repeated = await Read<WebsiteDto>(await owner.PostAsJsonAsync($"/api/weddings/{w}/website/publish", new { expectedVersion = published.Version }), HttpStatusCode.OK);
        Assert.Equal(published.Version, repeated.Version);
        Assert.Equal(snapshotCount, await db.WeddingWebsiteVersions.CountAsync(x => x.WeddingId == w));
        Assert.Equal(publishAuditCount, await db.AuditLogs.CountAsync(x => x.WeddingId == w && x.Action == "WEBSITE_PUBLISHED"));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WeddingsFromBeforePlansKeepEveryFeature() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await SignIn(factory, "legacy-owner");
        var ownerId = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        var legacy = Domain.Weddings.Wedding.Create(ownerId, "Legacy wedding", "legacy-wedding", 500);
        db.Weddings.Add(legacy); await db.SaveChangesAsync();

        var plan = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{legacy.Id}/plan"))!;
        Assert.Equal((Plan.Premium, true, (int?)null, true), (plan.PlanCode, plan.Legacy, plan.Limits.GuestPlaces, plan.Limits.CustomSlug));
        Assert.Null(plan.PublicLinkUntil);
        var reception = await ReceptionFixture.Create(db, legacy.Id);
        Assert.Equal(HttpStatusCode.Created, (await Import(owner, legacy.Id, reception.Id, 120)).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task FreePlanLocksPaidFeaturesUntilTheWeddingUpgrades() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await SignIn(factory, "limits-owner");
        var eventAt = DateTimeOffset.UtcNow.AddMonths(2);
        var w = (await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings", new CreateWeddingInput("Limits wedding", "limits-wedding",
            eventAt, "Hall", "Address", 100, eventAt.AddDays(-7))), HttpStatusCode.Created)).Id;
        var reception = await ReceptionFixture.Create(db, w);
        Assert.Equal(HttpStatusCode.Created, (await Import(owner, w, reception.Id, 3)).StatusCode);
        await using var scoped = ReceptionFixture.Scoped(db, w, reception.Id);
        var token = await scoped.Set<Domain.Guests.ReceptionInvitation>().Where(x => x.WeddingId == w).Select(x => x.InvitationToken!).FirstAsync();
        var planning = $"/api/weddings/{w}/receptions/{reception.Id}/guest-planning";
        var version = (await owner.GetFromJsonAsync<PlanningSeatingDto>($"{planning}/seating-plan"))!.Version;

        // FREE: each paid feature answers 403 PLAN_LIMIT_REACHED with the plan to buy.
        Task<HttpResponseMessage> CoHost() => owner.PostAsJsonAsync($"/api/weddings/{w}/co-host-invitations",
            new CreateCoHostInvitationInput("helper@example.test", [new("GUEST_VIEW", [], true)]));
        await AssertLimit(await CoHost(), "coHosts", 0, 0, 1, Plan.Basic);
        await AssertLimit(await owner.PostAsJsonAsync($"{planning}/check-ins", new CheckInGuests(null, Guid.NewGuid(), [Guid.NewGuid()])), "checkin", null, 0, 1, Plan.Basic);
        await AssertLimit(await owner.PostAsync($"{planning}/seating-plan/publish", null), "publicSeatLookup", null, 0, 1, Plan.Basic);
        await AssertLimit(await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{reception.Id}/rsvps/reminders/settings", new SaveRsvpReminderSettings(true)), "reminderRounds", 0, 0, 1, Plan.Basic);
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{reception.Id}/rsvps/reminders/settings", new SaveRsvpReminderSettings(false))).StatusCode);
        await AssertLimit(await owner.GetAsync($"/api/weddings/{w}/gifts/export"), "giftExport", null, 0, 1, Plan.Basic);
        await AssertLimit(await owner.PostAsJsonAsync($"/api/weddings/{w}/ai/thank-you-templates/generate", new GenerateThankYouTemplate()), "aiThankYouRuns", 0, 0, 1, Plan.Basic);
        Assert.Equal(HttpStatusCode.OK, (await owner.PatchAsJsonAsync($"{planning}/seating-plan",
            new ChangePlanningSeating(version, "CREATE_TABLES", Capacity: 10, TableCount: 5))).StatusCode);
        version = (await owner.GetFromJsonAsync<PlanningSeatingDto>($"{planning}/seating-plan"))!.Version;
        await AssertLimit(await owner.PatchAsJsonAsync($"{planning}/seating-plan", new ChangePlanningSeating(version, "CREATE_TABLE", Name: "Bàn 6", Capacity: 10)),
            "seatingTables", 5, 5, 1, Plan.Basic);
        using var guest = factory.CreateHttpsClient();
        Assert.False((await guest.GetFromJsonAsync<GiftPageView>($"/api/gifts/{token}"))!.QrEnabled);
        using (var gift = new HttpRequestMessage(HttpMethod.Post, $"/api/gifts/{token}") { Content = JsonContent.Create(new { amount = 200_000 }) })
        {
            gift.Headers.Add("Idempotency-Key", "g1");
            await AssertLimit(await guest.SendAsync(gift), "giftQr", null, 0, 1, Plan.Basic);
        }
        // Declaring a present on the invitation is part of the same online gift feature.
        using (var item = new HttpRequestMessage(HttpMethod.Post, $"/api/gifts/{token}/items") { Content = JsonContent.Create(new { itemName = "Bộ chăn ga" }) })
        {
            item.Headers.Add("Idempotency-Key", "i1");
            await AssertLimit(await guest.SendAsync(item), "giftQr", null, 0, 1, Plan.Basic);
        }
        var usage = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage;
        Assert.Equal((3, 5, 0), (usage.GuestPlaces, usage.SeatingTables, usage.CoHosts));

        // BASIC opens them; quotas still count.
        await UseBasicPlan(db, w);
        Assert.Equal(HttpStatusCode.Accepted, (await CoHost()).StatusCode);
        Assert.Equal(1, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.CoHosts);
        Assert.Equal(HttpStatusCode.OK, (await owner.PatchAsJsonAsync($"{planning}/seating-plan",
            new ChangePlanningSeating(version, "CREATE_TABLE", Name: "Bàn 6", Capacity: 10))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"/api/weddings/{w}/gifts/export")).StatusCode);
        Assert.True((await guest.GetFromJsonAsync<GiftPageView>($"/api/gifts/{token}"))!.QrEnabled);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync($"{planning}/check-ins", new CheckInGuests(null, Guid.NewGuid(), [Guid.NewGuid()]))).StatusCode);
    });

    private sealed record GiftPageView(bool QrEnabled);

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ReceptionsFollowThePlanOfTheWedding() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFactory(db);
        using var owner = await SignIn(factory, "reception-plan");
        var w = await CreateFreeWedding(owner, "reception-plan");
        var path = $"/api/weddings/{w}/receptions";
        await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai", MaxCapacity: 51)),
            "guestPlaces", 50, 0, 51, Plan.Basic);
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai", MaxCapacity: 50)), HttpStatusCode.Created);
        var capacityUpdate = new UpdateReception(groom.Version, groom.Name, groom.StartsAt, groom.EndsAt, groom.Timezone, null, null, null, 51);
        await AssertLimit(await owner.PutAsJsonAsync($"{path}/{groom.Id}", capacityUpdate), "guestPlaces", 50, 0, 51, Plan.Basic);
        // Even with the same name, creating a 2nd reception on FREE hits the plan reception limit (A+ allows duplicate names within quota).
        await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai")), "receptions", 1, 1, 1, Plan.Basic);
        await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà gái")), "receptions", 1, 1, 1, Plan.Basic);
        var plan = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!;
        Assert.Equal(((int?)1, 1), (plan.Limits.Receptions, plan.Usage.Receptions));

        await UseBasicPlan(db, w);
        var updated = await Read<ReceptionDto>(await owner.PutAsJsonAsync($"{path}/{groom.Id}", capacityUpdate), HttpStatusCode.OK);
        Assert.Equal(51, updated.MaxCapacity);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà gái"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception("Tiệc chung"))).StatusCode);
        await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception("Tiệc bạn bè")), "receptions", 3, 3, 1, Plan.Premium);

        // An admin raising the BASIC limit takes effect on the next request.
        await SetReceptionLimit(db, Plan.Basic, 4);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception("Tiệc bạn bè"))).StatusCode);
        Assert.Equal(4, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.Receptions);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ConcurrentReceptionsOnFreeAllowOnlyOne() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFactory(db);
        using var owner = await SignIn(factory, "reception-race");
        var w = await CreateFreeWedding(owner, "reception-race");
        var path = $"/api/weddings/{w}/receptions";
        var results = await Task.WhenAll(
            owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai")),
            owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà gái")));
        Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.Forbidden }, results.Select(x => x.StatusCode).OrderBy(x => x).ToArray());
        Assert.Equal(1, await db.Set<WeddingReception>().CountAsync(x => x.WeddingId == w));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task DowngradeKeepsReceptionsAndLegacyStaysUnlimited() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFactory(db);
        using var owner = await SignIn(factory, "reception-downgrade");
        var w = await CreateFreeWedding(owner, "reception-downgrade");
        var path = $"/api/weddings/{w}/receptions";
        await UseBasicPlan(db, w);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà trai"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(path, new CreateReception("Tiệc nhà gái"))).StatusCode);

        // Back to FREE: existing receptions stay, a new one is refused.
        var ownerId = (await db.Weddings.AsNoTracking().SingleAsync(x => x.Id == w)).OwnerUserId;
        foreach (var old in await db.Set<Subscription>().Where(x => x.WeddingId == w && x.Status == Subscription.Active).ToListAsync()) old.Cancel();
        await db.SaveChangesAsync();
        db.Add(Subscription.ForWedding(ownerId, await db.Set<Plan>().Where(x => x.Code == Plan.Free).Select(x => x.Id).SingleAsync(), w, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        Assert.Equal(2, (await owner.GetFromJsonAsync<ReceptionDto[]>(path))!.Length);
        await AssertLimit(await owner.PostAsJsonAsync(path, new CreateReception("Tiệc chung")), "receptions", 1, 2, 1, Plan.Basic);

        // A wedding from before plans (no subscription) keeps creating named receptions without limit.
        var legacy = await CoHostPermissionTests.CreateWedding(db, owner, "reception-plan-legacy");
        foreach (var name in new[] { "Tiệc nhà trai", "Tiệc nhà gái", "Tiệc chung" })
            Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync($"/api/weddings/{legacy.Id}/receptions", new CreateReception(name))).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task FreePlanBlocksAutomaticRsvpRemindersUntilUpgrade() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        var sender = new RecordingChannelSender();
        await using var baseFactory = ReceptionFixture.Api(db);
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RsvpReminders:WorkerEnabled"] = "false", ["InvitationMessaging:WorkerEnabled"] = "false"
            }));
            builder.ConfigureTestServices(services =>
            {
                foreach (var reg in services.Where(x => x.ServiceType == typeof(IHostedService) &&
                    (x.ImplementationType == typeof(InviteMe.Infrastructure.Rsvps.RsvpReminderWorker) ||
                     x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker) ||
                     x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.ThankYouDeliveryWorker))).ToArray())
                    services.Remove(reg);
                services.RemoveAll<IInvitationChannelSender>();
                services.AddSingleton<IInvitationChannelSender>(sender);
            });
        });

        using var owner = await SignIn(factory, "free-reminder");
        var ownerId = (await owner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        var now = DateTimeOffset.UtcNow;
        var w = (await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings", new CreateWeddingInput("Free Reminder", "free-reminder",
            now.AddDays(10), "Hall", "Address", 100, now.AddDays(2))), HttpStatusCode.Created)).Id;
        var settings = await db.WeddingSettings.SingleAsync(x => x.WeddingId == w);
        settings.Configure(NoonZone(), "PRIVATE", now.AddDays(2), 2);
        await db.SaveChangesAsync();

        var reception = await ReceptionFixture.Create(db, w, NoonZone(), now.AddDays(2));
        await using var scoped = ReceptionFixture.Scoped(db, w, reception.Id);
        var guest = await AddEmailedGuest(scoped, owner, w, ownerId, "Nguyễn An", "an-free@example.test");
        var path = $"/api/weddings/{w}/receptions/{reception.Id}/rsvps/reminders";

        // On FREE (reminderRounds == 0), summary reports auto reminders OFF and run-now schedules/sends nothing.
        var freeSummary = (await owner.GetFromJsonAsync<RsvpReminderSummaryDto>(path + "/summary"))!;
        Assert.False(freeSummary.AutoEnabled);
        Assert.All(freeSummary.AutoRounds, r => Assert.Equal("OFF", r.State));
        var freeRun = await Read<RsvpReminderRunResult>(await owner.PostAsync(path + "/run-now", null), HttpStatusCode.OK);
        Assert.Equal((0, 0), (freeRun.Scheduled, freeRun.Sent));
        Assert.Empty(sender.Messages);

        // Even a pre-existing pending AUTO_3D row (e.g. after downgrade to FREE) is cancelled during delivery.
        scoped.Add(RsvpReminder.Create(w, guest, RsvpReminder.Auto3Days, "an-free@example.test", now.AddMinutes(-5), null, now.AddMinutes(-5)));
        await scoped.SaveChangesAsync();
        var afterDowngradeRun = await Read<RsvpReminderRunResult>(await owner.PostAsync(path + "/run-now", null), HttpStatusCode.OK);
        Assert.Equal((0, 0, 1), (afterDowngradeRun.Scheduled, afterDowngradeRun.Sent, afterDowngradeRun.Cancelled));
        Assert.Empty(sender.Messages);
        var cancelled = await scoped.Set<RsvpReminder>().AsNoTracking().SingleAsync(x => x.WeddingId == w && x.ReceptionInvitationId == guest);
        Assert.Equal((RsvpReminder.Cancelled, RsvpReminderRules.AutoDisabled), (cancelled.Status, cancelled.LastErrorCode));

        // After upgrading to BASIC, auto reminders are enabled and AUTO_1D delivers normally.
        await UseBasicPlan(db, w);
        var basicSummary = (await owner.GetFromJsonAsync<RsvpReminderSummaryDto>(path + "/summary"))!;
        Assert.True(basicSummary.AutoEnabled);
        var basicRun = await Read<RsvpReminderRunResult>(await owner.PostAsync(path + "/run-now?at=" + Uri.EscapeDataString(now.AddHours(25).ToString("O")), null), HttpStatusCode.OK);
        Assert.Equal((1, 1), (basicRun.Scheduled, basicRun.Sent));
        Assert.Equal("an-free@example.test", Assert.Single(sender.Messages).Recipient);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AiThankYouRunsSurviveDraftDeletionCountAiSmsAndSerializeConcurrentRuns() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        // Tighten BASIC to 1 run for this boundary/concurrency test so one generation saturates the limit.
        var basicPlan = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Basic);
        basicPlan.Update(basicPlan.Name, basicPlan.Price, (PlanLimits.Parse(basicPlan.LimitsJson) with { AiThankYouRuns = 1 }).ToJson(), basicPlan.Status);
        await db.SaveChangesAsync();
        var ai = new StubAiGenerator();
        await using var baseFactory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAiTextGenerator>();
            services.AddSingleton<IAiTextGenerator>(ai);
        }));

        // Wedding A: deleting a generated draft must NOT refund the AiThankYouRuns quota.
        using var ownerA = await SignIn(factory, "ai-quota-a");
        var wA = await CreateFreeWedding(ownerA, "ai-quota-delete");
        await UseBasicPlan(db, wA);
        var tmplRootA = $"/api/weddings/{wA}/ai/thank-you-templates";
        var draft = await Read<ThankYouTemplateDto>(await ownerA.PostAsJsonAsync(tmplRootA + "/generate", new GenerateThankYouTemplate()), HttpStatusCode.Created);
        Assert.Equal(1, (await ownerA.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wA}/plan"))!.Usage.AiThankYouRuns);
        Assert.Equal(HttpStatusCode.NoContent, (await ownerA.DeleteAsync($"{tmplRootA}/{draft.Id}?expectedVersion={draft.Version}")).StatusCode);
        Assert.Equal(1, (await ownerA.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wA}/plan"))!.Usage.AiThankYouRuns);
        await AssertLimit(await ownerA.PostAsJsonAsync(tmplRootA + "/generate", new GenerateThankYouTemplate()), "aiThankYouRuns", 1, 1, 1, Plan.Premium);

        // Wedding B: generating an AI thank-you SMS consumes AiThankYouRuns durably.
        using var ownerB = await SignIn(factory, "ai-quota-b");
        var wB = await CreateFreeWedding(ownerB, "ai-quota-sms");
        await UseBasicPlan(db, wB);
        var smsRoot = $"/api/weddings/{wB}/ai/thank-you-messages/sms/generate";
        var sms = await Read<ThankYouSmsGenerated>(await ownerB.PostAsJsonAsync(smsRoot, new GenerateThankYouSmsRequest(null)), HttpStatusCode.OK);
        Assert.False(string.IsNullOrWhiteSpace(sms.Content));
        Assert.Equal(1, (await ownerB.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wB}/plan"))!.Usage.AiThankYouRuns);
        await AssertLimit(await ownerB.PostAsJsonAsync(smsRoot, new GenerateThankYouSmsRequest(null)), "aiThankYouRuns", 1, 1, 1, Plan.Premium);
        await AssertLimit(await ownerB.PostAsJsonAsync($"/api/weddings/{wB}/ai/thank-you-templates/generate", new GenerateThankYouTemplate()), "aiThankYouRuns", 1, 1, 1, Plan.Premium);

        // Wedding C: two concurrent template generations on BASIC (limit 1) allow only one to persist.
        using var ownerC = await SignIn(factory, "ai-quota-c");
        var wC = await CreateFreeWedding(ownerC, "ai-quota-race");
        await UseBasicPlan(db, wC);
        var tmplRootC = $"/api/weddings/{wC}/ai/thank-you-templates/generate";
        var race = await Task.WhenAll(
            ownerC.PostAsJsonAsync(tmplRootC, new GenerateThankYouTemplate()),
            ownerC.PostAsJsonAsync(tmplRootC, new GenerateThankYouTemplate()));
        Assert.Equal(new[] { HttpStatusCode.Created, HttpStatusCode.Forbidden }, race.Select(x => x.StatusCode).OrderBy(x => x).ToArray());
        Assert.Equal(1, (await ownerC.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wC}/plan"))!.Usage.AiThankYouRuns);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task CoHostResendSameEmailSucceedsAtLimitAndConcurrentInvitesRespectQuota() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = new DatabaseApiFactory(db.Database.GetConnectionString()!);
        using var owner = await SignIn(factory, "cohost-quota");
        var w = await CreateFreeWedding(owner, "cohost-resend");
        await UseBasicPlan(db, w); // coHosts = 2
        var path = $"/api/weddings/{w}/co-host-invitations";
        Task<HttpResponseMessage> Invite(string email) =>
            owner.PostAsJsonAsync(path, new CreateCoHostInvitationInput(email, [new("GUEST_VIEW", [], true)]));

        var first = await Read<CoHostInvitationCreated>(await Invite("helper1@example.test"), HttpStatusCode.Accepted);
        await Read<CoHostInvitationCreated>(await Invite("helper2@example.test"), HttpStatusCode.Accepted);
        Assert.Equal(2, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.CoHosts);

        // A 3rd distinct email is blocked, but resending to an already-invited email replaces it within the same slot.
        await AssertLimit(await Invite("helper3@example.test"), "coHosts", 2, 2, 1, Plan.Premium);
        var resent = await Read<CoHostInvitationCreated>(await Invite("HELPER1@example.test"), HttpStatusCode.Accepted);
        Assert.NotEqual(first.Id, resent.Id);
        Assert.Equal(2, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.CoHosts);
        Assert.Equal("REVOKED", (await db.CoHostInvitations.AsNoTracking().SingleAsync(x => x.Id == first.Id)).Status);

        // Concurrent invites for 2 distinct emails when 1 slot remains allow only 1.
        using var raceOwner = await SignIn(factory, "cohost-race"); // one wedding per account
        var wRace = await CreateFreeWedding(raceOwner, "cohost-race");
        await UseBasicPlan(db, wRace);
        var racePath = $"/api/weddings/{wRace}/co-host-invitations";
        Assert.Equal(HttpStatusCode.Accepted, (await raceOwner.PostAsJsonAsync(racePath, new CreateCoHostInvitationInput("slot1@example.test", [new("GUEST_VIEW", [], true)]))).StatusCode);
        var race = await Task.WhenAll(
            raceOwner.PostAsJsonAsync(racePath, new CreateCoHostInvitationInput("race-a@example.test", [new("GUEST_VIEW", [], true)])),
            raceOwner.PostAsJsonAsync(racePath, new CreateCoHostInvitationInput("race-b@example.test", [new("GUEST_VIEW", [], true)])));
        Assert.Equal(new[] { HttpStatusCode.Accepted, HttpStatusCode.Forbidden }, race.Select(x => x.StatusCode).OrderBy(x => x).ToArray());
        Assert.Equal(2, (await raceOwner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wRace}/plan"))!.Usage.CoHosts);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task WalkInCompanionChargesOnlyAddedPeopleAndVoidReturnsQuota() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await SignIn(factory, "walkin-quota");
        var w = await CreateFreeWedding(owner, "walkin-quota");
        // Set FREE=2 and BASIC=3 guestPlaces for a tight quota scenario (check-in requires BASIC).
        var free = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Free);
        free.Update(free.Name, free.Price, (PlanLimits.Parse(free.LimitsJson) with { GuestPlaces = 2 }).ToJson(), free.Status);
        var basic = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Basic);
        basic.Update(basic.Name, basic.Price, (PlanLimits.Parse(basic.LimitsJson) with { GuestPlaces = 3 }).ToJson(), basic.Status);
        await db.SaveChangesAsync();
        await UseBasicPlan(db, w);

        var reception = await ReceptionFixture.Create(db, w);
        var planning = $"/api/weddings/{w}/receptions/{reception.Id}/guest-planning";
        await using var scoped = ReceptionFixture.Scoped(db, w, reception.Id);
        await Read<RsvpSettingsDto>(await owner.PutAsJsonAsync($"/api/weddings/{w}/receptions/{reception.Id}/rsvp-settings", new SaveRsvpSettings(0, "OPTIONAL", true)), HttpStatusCode.OK);
        var invited = await Read<PlanningGuestDto>(await AddGuest(owner, w, reception.Id, 1), HttpStatusCode.Created);
        var token = await scoped.Set<ReceptionInvitation>().AsNoTracking().Where(x => x.Id == invited.Id).Select(x => x.InvitationToken!).SingleAsync();

        // Guest RSVPs ATTENDING with 3 people (queues EXTRA_PEOPLE request at 202 Accepted; ExpectedPeople stays 1).
        using var anonymous = factory.CreateHttpsClient();
        Assert.Equal(HttpStatusCode.Accepted, (await anonymous.PostAsJsonAsync($"/api/rsvp/{token}",
            await anonymous.AnswerFor($"/api/rsvp/{token}", 0, "ATTENDING", 3))).StatusCode);
        Assert.Equal(1, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);

        async Task<HttpResponseMessage> PostWalkIn(AddWalkIn input)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, planning + "/walk-ins") { Content = JsonContent.Create(input) };
            req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await owner.SendAsync(req);
        }

        // Adding 1 companion charges only 1 (NOT 3 from earlier RSVP growth): Usage goes 1 -> 2.
        var companion = await Read<WalkInResultDto>(await PostWalkIn(new AddWalkIn(invited.Id, null, 1, Names: ["Khách đi cùng"])), HttpStatusCode.OK);
        Assert.Equal(2, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);

        // Voiding that companion returns the slot: Usage goes 2 -> 1.
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync($"{planning}/check-ins/{companion.Places[0].GuestId}/void", new VoidCheckIn("Bấm nhầm")), HttpStatusCode.OK);
        Assert.Equal(1, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);

        // Adding a 2-person walk-in uses slots 2 and 3 (3/3 full); another walk-in is blocked.
        var walkIn = await Read<WalkInResultDto>(await PostWalkIn(new AddWalkIn(null, "Khách Vãng Lai", 2, Names: ["Bạn khách vãng lai"])), HttpStatusCode.OK);
        Assert.Equal(3, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);
        await AssertLimit(await PostWalkIn(new AddWalkIn(null, "Khách Quá Hạn Mức", 1)), "guestPlaces", 3, 3, 1, Plan.Premium);

        // Voiding 1st of the 2 walk-in places decrements ExpectedPeople (3 -> 2) without archiving.
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync($"{planning}/check-ins/{walkIn.Places[1].GuestId}/void", new VoidCheckIn("Không đi")), HttpStatusCode.OK);
        Assert.Equal(2, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);
        Assert.Null((await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.Id == walkIn.ReceptionInvitationId)).ArchivedAt);

        // Voiding the last walk-in place archives the walk-in guest and returns the final slot (2 -> 1).
        await Read<VoidCheckInResultDto>(await owner.PostAsJsonAsync($"{planning}/check-ins/{walkIn.Places[0].GuestId}/void", new VoidCheckIn("Bấm nhầm cả nhóm")), HttpStatusCode.OK);
        Assert.Equal(1, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w}/plan"))!.Usage.GuestPlaces);
        Assert.NotNull((await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.Id == walkIn.ReceptionInvitationId)).ArchivedAt);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ConcurrentSeatingTablesMediaAndReminderRoundsHoldPlanLimits() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        // Manual reminders need an available channel: the test host's e-mail always succeeds (DatabaseApiFactory.Messaging).
        await using var factory = ReceptionFactory(db);
        using var owner = await SignIn(factory, "lock-race");

        // 1. SeatingTables race across two receptions on FREE (5 tables limit; raise FREE receptions=2 for this test).
        await SetReceptionLimit(db, Plan.Free, 2);
        var freePlan = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Free);
        freePlan.Update(freePlan.Name, 0, (PlanLimits.Parse(freePlan.LimitsJson) with { MediaImages = 2 }).ToJson(), Plan.Active);
        await db.SaveChangesAsync();

        var wSeat = await CreateFreeWedding(owner, "seat-race");
        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wSeat}/receptions", new CreateReception("Tiệc nhà trai")), HttpStatusCode.Created);
        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wSeat}/receptions", new CreateReception("Tiệc nhà gái")), HttpStatusCode.Created);
        var gPath = $"/api/weddings/{wSeat}/receptions/{groom.Id}/guest-planning/seating-plan";
        var bPath = $"/api/weddings/{wSeat}/receptions/{bride.Id}/guest-planning/seating-plan";
        var gVer = (await owner.GetFromJsonAsync<PlanningSeatingDto>(gPath))!.Version;
        var bVer = (await owner.GetFromJsonAsync<PlanningSeatingDto>(bPath))!.Version;
        Assert.Equal(HttpStatusCode.OK, (await owner.PatchAsJsonAsync(gPath, new ChangePlanningSeating(gVer, "CREATE_TABLES", Capacity: 10, TableCount: 2))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PatchAsJsonAsync(bPath, new ChangePlanningSeating(bVer, "CREATE_TABLES", Capacity: 10, TableCount: 2))).StatusCode);
        gVer = (await owner.GetFromJsonAsync<PlanningSeatingDto>(gPath))!.Version;
        bVer = (await owner.GetFromJsonAsync<PlanningSeatingDto>(bPath))!.Version;

        // 4/5 tables used; concurrent CREATE_TABLE on groom and bride receptions must allow only 1.
        var seatRace = await Task.WhenAll(
            owner.PatchAsJsonAsync(gPath, new ChangePlanningSeating(gVer, "CREATE_TABLE", Name: "Bàn Nhà Trai", Capacity: 10)),
            owner.PatchAsJsonAsync(bPath, new ChangePlanningSeating(bVer, "CREATE_TABLE", Name: "Bàn Nhà Gái", Capacity: 10)));
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Forbidden }, seatRace.Select(x => x.StatusCode).OrderBy(x => x).ToArray());
        Assert.Equal(5, await db.Set<SeatingTable>().IgnoreQueryFilters().CountAsync(x => x.WeddingId == wSeat));

        // 2. MediaImages race (limit 2): upload 1 image (1/2), then 2 concurrent uploads -> only 1 succeeds.
        Task<HttpResponseMessage> UploadMedia(byte tag)
        {
            byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, tag];
            var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(jpeg), "file", $"photo-{tag}.jpg");
            return owner.PostAsync($"/api/weddings/{wSeat}/media", form);
        }
        Assert.Equal(HttpStatusCode.OK, (await UploadMedia(1)).StatusCode);
        var mediaRace = await Task.WhenAll(UploadMedia(2), UploadMedia(3));
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Forbidden }, mediaRace.Select(x => x.StatusCode).OrderBy(x => x).ToArray());
        Assert.Equal(2, (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wSeat}/plan"))!.Usage.MediaImages);

        // 3. ReminderRounds race on BASIC (set ReminderRounds = 1): 2 parallel manual sends to different guests -> only 1 succeeds.
        var basicPlan = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Basic);
        basicPlan.Update(basicPlan.Name, basicPlan.Price, (PlanLimits.Parse(basicPlan.LimitsJson) with { ReminderRounds = 1 }).ToJson(), basicPlan.Status);
        await db.SaveChangesAsync();
        using var remOwner = await SignIn(factory, "reminder-race"); // one wedding per account
        var remOwnerId = (await remOwner.GetFromJsonAsync<AccountDto>("/api/auth/me"))!.Id;
        var wRem = await CreateFreeWedding(remOwner, "reminder-race");
        await UseBasicPlan(db, wRem);
        var reminderReception = await ReceptionFixture.Create(db, wRem);
        await using var reminderDb = ReceptionFixture.Scoped(db, wRem, reminderReception.Id);
        await using var reminderFactory = ReceptionFixture.Api(db);
        using var reminderOwner = reminderFactory.CreateHttpsClient();
        reminderOwner.DefaultRequestHeaders.Authorization = remOwner.DefaultRequestHeaders.Authorization;
        var g1 = await AddEmailedGuest(reminderDb, reminderOwner, wRem, remOwnerId, "An", "an-race@example.test");
        var g2 = await AddEmailedGuest(reminderDb, reminderOwner, wRem, remOwnerId, "Bình", "binh-race@example.test");
        var remRace = await Task.WhenAll(
            reminderOwner.PostAsJsonAsync($"/api/weddings/{wRem}/receptions/{reminderReception.Id}/rsvps/reminders/send", new SendRsvpReminders([g1])),
            reminderOwner.PostAsJsonAsync($"/api/weddings/{wRem}/receptions/{reminderReception.Id}/rsvps/reminders/send", new SendRsvpReminders([g2])));
        Assert.Equal(new[] { HttpStatusCode.Accepted, HttpStatusCode.Forbidden }, remRace.Select(x => x.StatusCode).OrderBy(x => x).ToArray());
        Assert.Equal(1, (await remOwner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{wRem}/plan"))!.Usage.ReminderRounds);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task PublicLinkUsesLatestDateBetweenMainEventAndReceptionsAndFallsBackToFirstPublish() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        var clock = new MutableClock();
        await using var baseFactory = ReceptionFactory(db);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        }));
        using var owner = await SignIn(factory, "link-anchor-owner");
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });

        // Part A: Max(lastReception, mainEventAt) — an earlier reception must NOT shorten MainEventAt.
        await SetReceptionLimit(db, Plan.Free, 2);
        var mainAt = new DateTimeOffset(2027, 3, 20, 11, 0, 0, TimeSpan.Zero);
        var w1 = (await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings",
            new CreateWeddingInput("Anchor Max", "anchor-max", mainAt, "Hall", "Address", 150, mainAt.AddDays(-7))), HttpStatusCode.Created)).Id;

        var bride = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{w1}/receptions",
            new CreateReception("Tiệc nhà gái")), HttpStatusCode.Created);
        await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{w1}/receptions/{bride.Id}",
            new UpdateReception(bride.Version, bride.Name, mainAt.AddDays(-5), null, "UTC", "Bride Hall", null, null, null)), HttpStatusCode.OK);
        var afterEarlierReception = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w1}/plan"))!;
        Assert.Equal(mainAt.AddDays(14).ToUnixTimeSeconds(), afterEarlierReception.PublicLinkUntil!.Value.ToUnixTimeSeconds());

        var groom = await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{w1}/receptions",
            new CreateReception("Tiệc nhà trai")), HttpStatusCode.Created);
        await Read<ReceptionDto>(await owner.PutAsJsonAsync($"/api/weddings/{w1}/receptions/{groom.Id}",
            new UpdateReception(groom.Version, groom.Name, mainAt.AddDays(10), null, "UTC", "Groom Hall", null, null, null)), HttpStatusCode.OK);
        var afterLaterReception = (await owner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w1}/plan"))!;
        Assert.Equal(mainAt.AddDays(24).ToUnixTimeSeconds(), afterLaterReception.PublicLinkUntil!.Value.ToUnixTimeSeconds());

        // Part B: No-date FREE wedding stays null in DRAFT, anchors to first publish once published, and does NOT reset on republish.
        using var noDateOwner = await SignIn(factory, "link-no-date-owner"); // one wedding per account
        var w2 = (await Read<WeddingSetupDto>(await noDateOwner.PostAsJsonAsync("/api/weddings",
            new CreateWeddingInput("No Date Free", "no-date-free", null, null, null, null, null)), HttpStatusCode.Created)).Id;
        Assert.Null((await noDateOwner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w2}/plan"))!.PublicLinkUntil);

        var draft = await Read<WebsiteDto>(await noDateOwner.PutAsJsonAsync($"/api/weddings/{w2}/website",
            new SaveWebsite(0, PublicationLifecycleTests.WebsiteDesign("No date story"))), HttpStatusCode.OK);
        var firstPub = await Read<WebsiteDto>(await noDateOwner.PostAsJsonAsync($"/api/weddings/{w2}/website/publish",
            new { expectedVersion = draft.Version }), HttpStatusCode.OK);
        var firstAudit = await db.AuditLogs.AsNoTracking()
            .Where(x => x.WeddingId == w2 && x.EntityType == "wedding_website" && x.Action == "WEBSITE_PUBLISHED")
            .OrderBy(x => x.CreatedAt)
            .FirstAsync();
        var planAfterFirstPublish = (await noDateOwner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w2}/plan"))!;
        Assert.Equal(firstAudit.CreatedAt.AddDays(14).ToUnixTimeSeconds(), planAfterFirstPublish.PublicLinkUntil!.Value.ToUnixTimeSeconds());

        var backdated = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE inviteme.audit_logs SET created_at = {backdated} WHERE id = {firstAudit.Id}");
        var unpublished = await Read<WebsiteDto>(await noDateOwner.PostAsJsonAsync($"/api/weddings/{w2}/website/unpublish",
            new { expectedVersion = firstPub.Version }), HttpStatusCode.OK);
        await Read<WebsiteDto>(await noDateOwner.PostAsJsonAsync($"/api/weddings/{w2}/website/publish",
            new { expectedVersion = unpublished.Version }), HttpStatusCode.OK);
        var planAfterRepublish = (await noDateOwner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w2}/plan"))!;
        Assert.Equal(backdated.AddDays(14), planAfterRepublish.PublicLinkUntil);

        clock.Now = backdated.AddDays(14);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/public/weddings/no-date-free")).StatusCode);
        clock.Now = backdated.AddDays(14).AddTicks(1);
        var expired = await anonymous.GetAsync("/api/public/weddings/no-date-free");
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
        Assert.Equal(PlanRules.PublicLinkExpired,
            JsonDocument.Parse(await expired.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());

        // Adding a future reception later lifts the fallback and re-opens the public website.
        var w2Groom = await Read<ReceptionDto>(await noDateOwner.PostAsJsonAsync($"/api/weddings/{w2}/receptions",
            new CreateReception("Tiệc nhà trai")), HttpStatusCode.Created);
        var w2ReceptionDate = backdated.AddDays(40);
        await Read<ReceptionDto>(await noDateOwner.PutAsJsonAsync($"/api/weddings/{w2}/receptions/{w2Groom.Id}",
            new UpdateReception(w2Groom.Version, w2Groom.Name, w2ReceptionDate, null, "UTC", "Future Hall", null, null, null)), HttpStatusCode.OK);
        Assert.Equal(w2ReceptionDate.AddDays(14), (await noDateOwner.GetFromJsonAsync<WeddingPlanDto>($"/api/weddings/{w2}/plan"))!.PublicLinkUntil);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/public/weddings/no-date-free")).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task RequiredPlanNeverSuggestsACheaperOrSamePricePlan() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var factory = ReceptionFixture.Api(db);
        using var owner = await SignIn(factory, "required-plan-upgrade");
        var w = await CreateFreeWedding(owner, "required-plan-upgrade");
        await UseBasicPlan(db, w);

        // Misconfigure BASIC below FREE's default 50: hitting BASIC limit must still suggest PREMIUM, never FREE.
        var basic = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Basic);
        basic.Update(basic.Name, basic.Price, (PlanLimits.Parse(basic.LimitsJson) with { GuestPlaces = 3 }).ToJson(), basic.Status);
        await db.SaveChangesAsync();

        var reception = await ReceptionFixture.Create(db, w);
        Assert.Equal(HttpStatusCode.Created, (await Import(owner, w, reception.Id, 3)).StatusCode);
        await AssertLimit(await AddGuest(owner, w, reception.Id, 1), "guestPlaces", 3, 3, 1, Plan.Premium);

        // On the highest plan (PREMIUM), exceeding its limit yields requiredPlan = null (no pricier upgrade exists).
        foreach (var old in await db.Set<Subscription>().Where(x => x.WeddingId == w && x.Status == Subscription.Active).ToListAsync())
            old.Cancel();
        await db.SaveChangesAsync();
        var premium = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Premium);
        premium.Update(premium.Name, premium.Price, (PlanLimits.Parse(premium.LimitsJson) with { GuestPlaces = 3 }).ToJson(), premium.Status);
        var ownerId = (await db.Weddings.AsNoTracking().SingleAsync(x => x.Id == w)).OwnerUserId;
        db.Add(Subscription.ForWedding(ownerId, premium.Id, w, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var blocked = await AddGuest(owner, w, reception.Id, 1);
        var body = await blocked.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(PlanRules.LimitReached, root.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("requiredPlan").ValueKind);
    });

    private sealed class MutableClock : TimeProvider
    { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }

    private static DatabaseApiFactory ReceptionFactory(InviteMeDbContext db) => new(db.Database.GetConnectionString()!,
        additionalConfiguration: new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true" });

    /// <summary>Test helper: what an admin does when it changes the reception limit of a plan.</summary>
    internal static async Task SetReceptionLimit(InviteMeDbContext db, string planCode, int? receptions)
    {
        var plan = await db.Set<Plan>().SingleAsync(x => x.Code == planCode);
        plan.Update(plan.Name, plan.Price, (PlanLimits.Parse(plan.LimitsJson) with { Receptions = receptions }).ToJson(), plan.Status);
        await db.SaveChangesAsync();
    }

    /// <summary>A wedding created through the API, so it starts on the FREE plan.</summary>
    private static async Task<Guid> CreateFreeWedding(HttpClient owner, string slug)
    {
        var at = DateTimeOffset.UtcNow.AddMonths(3);
        return (await Read<WeddingSetupDto>(await owner.PostAsJsonAsync("/api/weddings", new CreateWeddingInput("Reception plan", slug,
            at, "Hall", "Address", 180, at.AddDays(-7))), HttpStatusCode.Created)).Id;
    }

    /// <summary>Test helper: the wedding bought the BASIC plan (the payment flow comes in a later step).</summary>
    internal static async Task UseBasicPlan(InviteMeDbContext db, Guid weddingId)
    {
        var wedding = await db.Weddings.AsNoTracking().SingleAsync(x => x.Id == weddingId);
        foreach (var old in await db.Set<Subscription>().Where(x => x.WeddingId == weddingId && x.Status == Subscription.Active).ToListAsync())
            old.Cancel();
        await db.SaveChangesAsync();
        var basic = await db.Set<Plan>().Where(x => x.Code == Plan.Basic).Select(x => x.Id).SingleAsync();
        db.Add(Subscription.ForWedding(wedding.OwnerUserId, basic, weddingId, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
    }

    private static UpdateWeddingInput Update(WeddingSetupDto w, string slug) => new(w.Name, slug, w.EventDateTime!.Value, w.VenueName,
        w.VenueAddress, w.Capacity, w.RsvpDeadline!.Value, w.Version);

    // Rows of one person each, the last row carries the rest so the total is exact.
    private static async Task<HttpResponseMessage> Import(HttpClient owner, Guid weddingId, Guid receptionId, int people)
    {
        var rows = Enumerable.Range(0, (people + 9) / 10)
            .Select(i => new PlanningRow(i + 2, $"Khách {Guid.NewGuid():N}"[..14]).Named(Math.Min(10, people - i * 10))).ToList();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/receptions/{receptionId}/guest-planning/imports") { Content = JsonContent.Create(new PlanningImport(rows)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await owner.SendCheckedImportAsync(request);
    }

    private static async Task<HttpResponseMessage> AddGuest(HttpClient owner, Guid weddingId, Guid receptionId, int people)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/receptions/{receptionId}/guest-planning/guests")
        { Content = JsonContent.Create(new CreatePlanningGuest("Gia đình " + Guid.NewGuid().ToString("N")[..6]).Named(people)) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await owner.SendAsync(request);
    }

    private static async Task AssertLimit(HttpResponseMessage response, string feature, int? limit, int used, int requested, string requiredPlan)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{response.StatusCode}: {body}");
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(PlanRules.LimitReached, root.GetProperty("code").GetString());
        Assert.Equal(feature, root.GetProperty("feature").GetString());
        Assert.Equal(limit, root.GetProperty("limit").ValueKind == JsonValueKind.Null ? null : root.GetProperty("limit").GetInt32());
        Assert.Equal((used, requested, requiredPlan), (root.GetProperty("used").GetInt32(), root.GetProperty("requested").GetInt32(),
            root.GetProperty("requiredPlan").GetString()));
    }

    private static async Task<HttpClient> SignIn(WebApplicationFactory<Program> factory, string name)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var email = $"{name}-{Guid.NewGuid():N}@example.test";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/auth/register", new RegisterAccount(email, Password, name))).StatusCode);
        var token = await Read<TokenDto>(await client.PostAsJsonAsync("/api/auth/login", new LoginAccount(email, Password)), HttpStatusCode.OK);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        return client;
    }

    private static string NoonZone()
    {
        var offset = 12 - DateTime.UtcNow.Hour;
        return offset == 0 ? "Etc/UTC" : $"Etc/GMT{(offset > 0 ? "-" : "+")}{Math.Abs(offset)}";
    }

    private static async Task<Guid> AddEmailedGuest(InviteMeDbContext db, HttpClient owner, Guid weddingId, Guid ownerId, string name, string email)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{weddingId}/receptions/{db.CurrentReceptionId}/guest-planning/imports")
        { Content = JsonContent.Create(new PlanningImport([new PlanningRow(2, name, Email: email)])) };
        req.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await Read<PlanningImportResult>(await owner.SendCheckedImportAsync(req), HttpStatusCode.Created);
        var guestId = imported.Items.Single().GuestId;
        var now = DateTimeOffset.UtcNow;
        var batch = new InvitationSendBatch
        {
            Id = Guid.NewGuid(), WeddingId = weddingId, RequestedBy = ownerId, IdempotencyKey = Guid.NewGuid().ToString(), RequestHash = "test",
            Subject = "Thiệp mời", ContentTemplate = "{{GuestName}} {{RsvpLink}} {{QrLink}}", Channels = "EMAIL", CreatedAt = now
        };
        db.InvitationSendBatches.Add(batch);
        db.InvitationSendJobs.Add(new InvitationSendJob
        {
            Id = Guid.NewGuid(), BatchId = batch.Id, WeddingId = weddingId, ReceptionInvitationId = guestId, Channel = "EMAIL", Recipient = email,
            Subject = "Thiệp mời", Content = "c", RsvpLink = "r", QrLink = "q", Status = "SENT", AttemptCount = 1, NextAttemptAt = now, SentAt = now, CreatedAt = now
        });
        await db.SaveChangesAsync();
        return guestId;
    }

    private sealed class StubAiGenerator : IAiTextGenerator
    {
        public Task<AiTextResult> GenerateAsync(AiTextRequest request, CancellationToken ct) =>
            request.Purpose == "THANK_YOU_SMS"
                ? Task.FromResult(new AiTextResult("Cam on ban da chung vui cung gia dinh chung minh!", "test-model", 20, 15))
                : Task.FromResult(new AiTextResult("Chân thành cảm ơn {{GuestName}} đã chung vui cùng chúng tôi!", "test-model", 50, 20));
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private sealed record TokenDto(string AccessToken, int ExpiresIn);
}

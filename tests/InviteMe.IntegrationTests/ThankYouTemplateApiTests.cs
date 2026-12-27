using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.AI.ThankYouTemplates;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.AI;
using InviteMe.Domain.Guests;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InviteMe.IntegrationTests;

public sealed class ThankYouTemplateApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AdditiveMigrationPreservesExistingWeddingAndHasNoPendingModelChanges() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.GetService<IMigrator>().MigrateAsync("20261016153147_AddPlanningSeating");
        var userId = Guid.NewGuid();
        var weddingId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO inviteme.users (id,email,full_name)
            VALUES ({{userId}}, 'upgrade@example.test', 'Existing owner');
            INSERT INTO inviteme.weddings (id,owner_user_id,title,slug)
            VALUES ({{weddingId}}, {{userId}}, 'Existing wedding', 'existing-thank-you');
            """);
        await db.Database.MigrateAsync();
        Assert.Equal("Existing wedding", (await db.Weddings.AsNoTracking().SingleAsync(x => x.Id == weddingId)).Title);
        Assert.Empty(await db.Set<ThankYouTemplate>().ToListAsync());
        Assert.False(db.Database.HasPendingModelChanges());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OwnerLifecycleIsVersionedAuditedAndApprovedContentIsLocked() => WithApi(async (db, f) =>
    {
        var draft = await Generate(f);
        Assert.Equal("DRAFT", draft.Status); Assert.Equal(1, draft.Version); Assert.False(draft.UsedFallback);
        Assert.Equal(123, draft.InputTokens); Assert.Equal(45, draft.OutputTokens); Assert.Equal(1, f.Ai.Calls);
        Assert.Equal(draft.Id, (await f.Owner.GetFromJsonAsync<ThankYouTemplateDto>(f.Root + "/" + draft.Id))!.Id);
        Assert.Single((await f.Owner.GetFromJsonAsync<PagedResult<ThankYouTemplateDto>>(f.Root))!.Items);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Owner.GetAsync(f.Root + "?pageSize=101")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Owner.PostAsJsonAsync(f.Root + "/generate", new GenerateThankYouTemplate("INVALID"))).StatusCode);
        Assert.Equal(1, f.Ai.Calls);
        var id = f.Root + "/" + draft.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Owner.PutAsJsonAsync(id, new UpdateThankYouTemplate("missing", 1))).StatusCode);
        var edited = await Read<ThankYouTemplateDto>(await f.Owner.PutAsJsonAsync(id, new UpdateThankYouTemplate("Xin cảm ơn {{GuestName}}!", 1)));
        Assert.Equal(2, edited.Version);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Owner.PutAsJsonAsync(id, new UpdateThankYouTemplate("{{GuestName}}", 1))).StatusCode);
        var approved = await Read<ThankYouTemplateDto>(await f.Owner.PostAsJsonAsync(id + "/approve", new ApproveThankYouTemplate(2)));
        Assert.Equal("APPROVED", approved.Status); Assert.NotNull(approved.ApprovedAt); Assert.Equal(f.OwnerId, approved.ApprovedBy);
        var guest = (await PlanningTestData.Guests(db, f.WeddingId, "PENDING", "Khách Minh"))[0];
        var preview = await Read<ThankYouPreviewDto>(await f.Owner.PostAsJsonAsync(id + "/preview", new PreviewThankYouTemplate(guest.Id)));
        Assert.Equal("Xin cảm ơn Khách Minh!", preview.RenderedContent);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Owner.PutAsJsonAsync(id, new UpdateThankYouTemplate("{{GuestName}}", 3))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Owner.PostAsJsonAsync(id + "/approve", new ApproveThankYouTemplate(3))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Owner.DeleteAsync(id + "?expectedVersion=3")).StatusCode);
        Assert.Equal(1, f.Ai.Calls);
        var second = await Generate(f);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Owner.DeleteAsync(f.Root + "/" + second.Id + "?expectedVersion=1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Owner.GetAsync(f.Root + "/" + second.Id)).StatusCode);
        Assert.Equal(5, await db.AuditLogs.CountAsync(x => x.EntityType == "thank_you_templates"));
        Assert.False(db.Database.HasPendingModelChanges());
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task EveryOperationIsOwnerOnlyAndTemplateAndGuestAreScopedToWedding() => WithApi(async (db, f) =>
    {
        var draft = await Generate(f);
        using var outsider = f.Client(); await SignIn(outsider, "outsider");
        var foreign = await CoHostPermissionTests.CreateWedding(db, outsider, "thank-you-foreign");
        var otherGuest = (await PlanningTestData.Guests(db, foreign.Id, "PENDING", "Khách riêng"))[0];
        // Even a co-host with every existing permission is not a template owner.
        await CoHostPermissionTests.AddCoHostAsync(f.Owner, outsider, f.WeddingId, CoHostPermissionTests.Delegable);

        using var anonymous = f.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(f.Root)).StatusCode);
        var path = f.Root + "/" + draft.Id;
        var calls = new[]
        {
            outsider.GetAsync(f.Root), outsider.GetAsync(path),
            outsider.PostAsJsonAsync(f.Root + "/generate", new GenerateThankYouTemplate()),
            outsider.PutAsJsonAsync(path, new UpdateThankYouTemplate("{{GuestName}}", 1)),
            outsider.PostAsJsonAsync(path + "/approve", new ApproveThankYouTemplate(1)),
            outsider.PostAsJsonAsync(path + "/copy", new CopyThankYouTemplate("{{GuestName}}")),
            outsider.PostAsJsonAsync(path + "/preview", new PreviewThankYouTemplate(otherGuest.Id)),
            outsider.DeleteAsync(path + "?expectedVersion=1")
        };
        foreach (var response in await Task.WhenAll(calls)) { Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); response.Dispose(); }
        Assert.Equal(1, f.Ai.Calls);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Owner.GetAsync(Root(Guid.NewGuid()))).StatusCode);
        var ownOther = await CoHostPermissionTests.CreateWedding(db, f.Owner, "thank-you-other");
        Assert.Equal(HttpStatusCode.NotFound, (await f.Owner.GetAsync(Root(ownOther.Id) + "/" + draft.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Owner.PostAsJsonAsync(path + "/preview", new PreviewThankYouTemplate(otherGuest.Id))).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OneGenerationThen180PreviewsNeverCallAiAgainOrMutateStoredTemplate() => WithApi(async (db, f) =>
    {
        var guests = await PlanningTestData.Guests(db, f.WeddingId, "PENDING", Enumerable.Range(1, 180).Select(i => $"Khách Nguyễn {i}").ToArray());
        var draft = await Generate(f);
        foreach (var guest in guests)
        {
            var preview = await Read<ThankYouPreviewDto>(await f.Owner.PostAsJsonAsync(f.Root + "/" + draft.Id + "/preview", new PreviewThankYouTemplate(guest.Id)));
            Assert.Equal(guest.RecipientName, preview.GuestName);
            Assert.Contains(guest.RecipientName, preview.RenderedContent);
            Assert.DoesNotContain("{{GuestName}}", preview.RenderedContent);
        }
        Assert.Equal(1, f.Ai.Calls);
        var stored = await db.Set<ThankYouTemplate>().AsNoTracking().SingleAsync();
        Assert.Equal(draft.Content, stored.Content); Assert.Equal("DRAFT", stored.Status); Assert.Equal(1, stored.Version);
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.EntityType == "thank_you_templates"));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task InvalidAiTextGetsLabelledFallbackButProviderFailureCreatesNothing() => WithApi(async (db, f) =>
    {
        f.Ai.Text = "A reply without the required placeholder";
        var fallback = await Generate(f);
        Assert.True(fallback.UsedFallback); Assert.True(ThankYouGenerationPolicy.IsUsable(fallback.Content)); Assert.Equal(1, f.Ai.Calls);
        f.Ai.Error = new(ProblemKind.Timeout, "AI_PROVIDER_TIMEOUT", "AI generation timed out.");
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await f.Owner.PostAsJsonAsync(f.Root + "/generate", new GenerateThankYouTemplate())).StatusCode);
        Assert.Equal(1, await db.Set<ThankYouTemplate>().CountAsync());
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.EntityType == "thank_you_templates"));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AiLettersAdaptToEachGuestAndAnApprovedLetterCanBeRewordedWithoutAiQuota() => WithApi(async (db, f) =>
    {
        f.Ai.Text = ThankYouGenerationPolicy.Fallback("WARM").Replace("{{GuestPronoun}}", "bạn").Replace("{{CouplePronoun}}", "chúng mình");
        var draft = await Generate(f);
        Assert.False(draft.UsedFallback);
        Assert.DoesNotContain("chúng mình", draft.Content, StringComparison.OrdinalIgnoreCase);

        var guests = await PlanningTestData.Guests(db, f.WeddingId, "PENDING", "Nguyễn Văn Hùng", "Lan");
        guests[0].Members[0].Honorific = "Bác"; await db.SaveChangesAsync();
        var path = f.Root + "/" + draft.Id;
        async Task<ThankYouPreviewDto> Preview(Guid guestId, string? content = null) => await Read<ThankYouPreviewDto>(
            await f.Owner.PostAsJsonAsync(path + "/preview", new PreviewThankYouTemplate(guestId, Content: content)));
        var elder = await Preview(guests[0].Id);
        Assert.Equal("Bác Nguyễn Văn Hùng", elder.GuestName);
        Assert.Contains("chúng cháu", elder.RenderedContent); Assert.DoesNotContain("bạn", elder.RenderedContent);
        Assert.Contains("chúng mình", (await Preview(guests[1].Id)).RenderedContent);
        Assert.Equal("Bác Nguyễn Văn Hùng: bác ơi", (await Preview(guests[0].Id, "{{GuestName}}: {{GuestPronoun}} ơi")).RenderedContent);

        // The couple's saved invitation wording decides how they refer to themselves.
        var wording = InviteMe.Application.Features.Invitations.InvitationWording.Defaults()
            .Select(p => p.SenderPronoun == "chúng cháu" ? p with { SenderPronoun = "hai con" } : p);
        db.Add(new InviteMe.Domain.Invitations.InvitationWordingSettings { WeddingId = f.WeddingId, PresetsJson = JsonSerializer.Serialize(wording) });
        await db.SaveChangesAsync();
        Assert.Contains("hai con", (await Preview(guests[0].Id)).RenderedContent);

        await Read<ThankYouTemplateDto>(await f.Owner.PostAsJsonAsync(path + "/approve", new ApproveThankYouTemplate(1)));
        async Task<int> Used()
        {
            using var scope = f.Factory.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<InviteMe.Application.Features.Billing.IWeddingEntitlements>()
                .GetAsync(f.WeddingId, default)).Usage.AiThankYouRuns;
        }
        var used = await Used();
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Owner.PostAsJsonAsync(path + "/copy", new CopyThankYouTemplate("không có tên"))).StatusCode);
        var copy = await Read<ThankYouTemplateDto>(await f.Owner.PostAsJsonAsync(path + "/copy", new CopyThankYouTemplate("Gửi {{GuestName}}, {{CouplePronoun}} cảm ơn!")));
        Assert.Equal("DRAFT", copy.Status); Assert.NotEqual(draft.Id, copy.Id);
        Assert.Equal("APPROVED", (await f.Owner.GetFromJsonAsync<ThankYouTemplateDto>(path))!.Status);
        // Reopening the page shows the reworded letter first, not the one it came from.
        Assert.Equal(copy.Id, (await f.Owner.GetFromJsonAsync<PagedResult<ThankYouTemplateDto>>(f.Root))!.Items[0].Id);
        Assert.Equal(used, await Used()); Assert.Equal(1, f.Ai.Calls);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GenerateRateLimitPreventsTheFourthProviderCall() => WithApi(async (_, f) =>
    {
        for (var i = 0; i < 3; i++) await Generate(f);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await f.Owner.PostAsJsonAsync(f.Root + "/generate", new GenerateThankYouTemplate())).StatusCode);
        Assert.Equal(3, f.Ai.Calls);
    });

    [Fact]
    public async Task OpenApiListsThankYouTemplateOperationsWithoutRestoringRemovedWorkflowApis()
    {
        using var factory = new ApiFactory(); using var client = factory.CreateHttpsClient();
        var doc = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var names = new List<string>();
        foreach (var path in doc.GetProperty("paths").EnumerateObject())
        {
            Assert.DoesNotContain("/workflow", path.Name); Assert.DoesNotContain("/api/public/invitations", path.Name);
            if (!path.Name.Contains("/thank-you-templates", StringComparison.Ordinal)) continue;
            foreach (var operation in path.Value.EnumerateObject())
            {
                names.Add(operation.Value.GetProperty("operationId").GetString()!);
                Assert.Contains(operation.Value.GetProperty("tags").EnumerateArray(), x => x.GetString() == "AI Thank You Templates");
                Assert.True(operation.Value.GetProperty("security")[0].TryGetProperty("Bearer", out _));
            }
        }
        Assert.Equal(new[] { "ApproveAiThankYouTemplate", "CopyAiThankYouTemplate", "DeleteAiThankYouTemplate", "GenerateAiThankYouTemplate", "GenerateAiThankYouTemplateOptions", "GetAiThankYouTemplateById", "GetAiThankYouTemplates", "PreviewAiThankYouTemplate", "UpdateAiThankYouTemplate" }, names.Order(StringComparer.Ordinal));
    }

    private static string Root(Guid weddingId) => $"/api/weddings/{weddingId}/ai/thank-you-templates";
    private static async Task<ThankYouTemplateDto> Generate(Fixture f) => await Read<ThankYouTemplateDto>(
        await f.Owner.PostAsJsonAsync(f.Root + "/generate", new GenerateThankYouTemplate()));
    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static async Task SignIn(HttpClient client, string name)
    {
        const string password = "Test-only-Pass123!";
        var email = $"{name}-{Guid.NewGuid():N}@example.test";
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterAccount(email, password, name));
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
        var token = await Read<TokenDto>(await client.PostAsJsonAsync("/api/auth/login", new LoginAccount(email, password)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
    }
    private static Task WithApi(Func<InviteMeDbContext, Fixture, Task> test) => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync(); var ai = new FakeAi();
        await using var source = new DatabaseApiFactory(db.Database.GetConnectionString()!);
        await using var factory = source.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            foreach (var registration in services.Where(x => x.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.ThankYouDeliveryWorker)).ToArray()) services.Remove(registration);
            services.RemoveAll<IAiTextGenerator>(); services.AddSingleton<IAiTextGenerator>(ai);
        }));
        using var owner = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        await SignIn(owner, "thank-you-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "thank-you-test");
        await test(db, new Fixture(factory, owner, wedding.Id, wedding.OwnerUserId, ai));
    });
    private sealed record Fixture(WebApplicationFactory<Program> Factory, HttpClient Owner, Guid WeddingId, Guid OwnerId, FakeAi Ai)
    {
        public string Root => ThankYouTemplateApiTests.Root(WeddingId);
        public HttpClient Client() => Factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
    }
    private sealed class FakeAi : IAiTextGenerator
    {
        public int Calls;
        public string Text = ThankYouGenerationPolicy.Fallback("WARM");
        public ApplicationProblemException? Error;
        public Task<AiTextResult> GenerateAsync(AiTextRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Error is not null) throw Error;
            return Task.FromResult(new AiTextResult(Text, "gpt-5-nano", 123, 45));
        }
    }
}

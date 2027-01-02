using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.AI.ThankYouMessages;
using InviteMe.Application.Features.AI.ThankYouTemplates;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Gifts;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Weddings.CoHosts;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.Billing;
using InviteMe.Domain.Gifts;
using InviteMe.Domain.Guests;
using InviteMe.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InviteMe.IntegrationTests;

public sealed class ThankYouMessageApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GeneratesOptionsInOneAiCall_ApprovesOneSharedTemplate_AndQueuesPerGuestJobs() => WithApi(async (db, f) =>
    {
        db.Set<Gift>().Add(Gift.Recorded(f.WeddingId, f.GuestId, "Personalized Guest",
            Gift.Cash, 750_000, null, f.OwnerId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var templateRoot = $"/api/weddings/{f.WeddingId}/ai/thank-you-templates";
        var options = await Read<IReadOnlyList<ThankYouTemplateDto>>(await f.Owner.PostAsJsonAsync(templateRoot + "/generate-options",
            new GenerateThankYouTemplateOptions([f.GuestId, f.OtherGuestId], VariantCount: 3, Tone: "WARM", IncludeGiftAmount: true)));
        Assert.Equal(3, options.Count);
        Assert.Equal(1, f.Ai.Calls);
        Assert.All(options, option =>
        {
            Assert.Equal("DRAFT", option.Status);
            Assert.True(option.IncludesGiftAmount);
            Assert.Contains("{{GiftThanks}}", option.Content);
        });
        Assert.Equal("THANK_YOU_TEMPLATE_OPTIONS", f.Ai.LastRequest?.Purpose);
        Assert.Contains("GuestCount", f.Ai.LastRequest?.Context);
        Assert.DoesNotContain("Personalized Guest", f.Ai.LastRequest?.Context);
        Assert.DoesNotContain("guest@example.test", f.Ai.LastRequest?.Context);

        var template = options[0];
        var edited = await Read<ThankYouTemplateDto>(await f.Owner.PutAsJsonAsync(templateRoot + "/" + template.Id,
            new UpdateThankYouTemplate(template.Content.Replace("{{GuestName}}", "Gửi {{GuestName}}", StringComparison.Ordinal), template.Version, true)));
        var approved = await Read<ThankYouTemplateDto>(await f.Owner.PostAsJsonAsync(templateRoot + "/" + template.Id + "/approve",
            new ApproveThankYouTemplate(edited.Version)));
        Assert.Equal("APPROVED", approved.Status);

        using var send = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{f.WeddingId}/ai/thank-you-messages/send")
        { Content = JsonContent.Create(new QueueThankYouTemplateMessages(template.Id, [f.GuestId, f.OtherGuestId], ["EMAIL"], ConfirmReceptionsEnded: true)) };
        send.Headers.Add("Idempotency-Key", "thank-you-shared-test-one");
        var queuedResponse = await f.Owner.SendAsync(send);
        Assert.Equal(HttpStatusCode.Accepted, queuedResponse.StatusCode);
        var queued = (await queuedResponse.Content.ReadFromJsonAsync<ThankYouBatchQueued>())!;
        Assert.False(queued.Replayed);

        using var replay = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{f.WeddingId}/ai/thank-you-messages/send")
        { Content = JsonContent.Create(new QueueThankYouTemplateMessages(template.Id, [f.GuestId, f.OtherGuestId], ["EMAIL"], ConfirmReceptionsEnded: true)) };
        replay.Headers.Add("Idempotency-Key", "thank-you-shared-test-one");
        var replayedResponse = await f.Owner.SendAsync(replay);
        Assert.Equal(HttpStatusCode.OK, replayedResponse.StatusCode);
        var replayed = (await replayedResponse.Content.ReadFromJsonAsync<ThankYouBatchQueued>())!;
        Assert.Equal(queued.Id, replayed.Id);
        Assert.True(replayed.Replayed);

        var batch = await Read<ThankYouSendBatchDto>(await f.Owner.GetAsync($"/api/weddings/{f.WeddingId}/ai/thank-you-messages/batches/{queued.Id}"));
        Assert.Equal(2, batch.PendingCount);
        Assert.All(batch.Jobs, job => Assert.Equal(template.Id, job.TemplateId));
        Assert.All(batch.Jobs, job => Assert.Null(job.MessageId));

        var queuedJobs = await db.ThankYouSendJobs.AsNoTracking().Where(x => x.BatchId == queued.Id).ToListAsync();
        Assert.Equal(2, queuedJobs.Count);
        Assert.Contains("750.000đ", queuedJobs.Single(x => x.ReceptionInvitationId == f.GuestId).LetterSnapshot);
        Assert.DoesNotContain("GiftThanks", queuedJobs.Single(x => x.ReceptionInvitationId == f.OtherGuestId).LetterSnapshot);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client().GetAsync("/api/guest-thank-you/" + f.Token)).StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task AIProviderFailureCreatesLabelledFallbackTemplateOptions() => WithApi(async (_, f) =>
    {
        f.Ai.Fail = true;
        var templates = await Read<IReadOnlyList<ThankYouTemplateDto>>(await f.Owner.PostAsJsonAsync(
            $"/api/weddings/{f.WeddingId}/ai/thank-you-templates/generate-options",
            new GenerateThankYouTemplateOptions([f.GuestId], VariantCount: 3)));
        Assert.Equal(3, templates.Count);
        Assert.All(templates, template =>
        {
            Assert.True(template.UsedFallback);
            Assert.Equal("deterministic-fallback", template.Model);
            Assert.Equal("DRAFT", template.Status);
        });
        Assert.Equal(1, f.Ai.Calls);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task OneSharedTemplateAndOneSendSupportAllGuestsBeyondTheFormer180Limit() => WithApi(async (db, f) =>
    {
        await PlanApiTests.UseBasicPlan(db, f.WeddingId);
        // Tighten BASIC to 1 run for this quota-boundary assertion (seeded BASIC now allows 15 runs).
        var basicPlan = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Basic);
        basicPlan.Update(basicPlan.Name, basicPlan.Price, (PlanLimits.Parse(basicPlan.LimitsJson) with { AiThankYouRuns = 1 }).ToJson(), basicPlan.Status);
        await db.SaveChangesAsync();
        var extra = await PlanningTestData.Guests(db, f.WeddingId, "PENDING",
            Enumerable.Range(1, 179).Select(index => $"Bulk guest {index}").ToArray());
        foreach (var guest in extra)
        {
            var member = await db.Set<Guest>().FirstOrDefaultAsync(m => m.ReceptionInvitationId == guest.Id);
            if (member is not null) member.Email = $"bulk-{guest.Id:N}@example.test";
            guest.InvitationToken = Convert.ToHexString(global::System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        }
        await db.SaveChangesAsync();
        var ids = extra.Select(guest => guest.Id).Prepend(f.OtherGuestId).Prepend(f.GuestId).ToArray();
        var root = $"/api/weddings/{f.WeddingId}/ai/thank-you-templates";
        var templates = await Read<IReadOnlyList<ThankYouTemplateDto>>(await f.Owner.PostAsJsonAsync(root + "/generate-options",
            new { guestIds = ids, includeGiftAmount = false, variantCount = 1 }));
        var template = Assert.Single(templates);
        Assert.Equal(1, f.Ai.Calls);
        Assert.Equal(1, await db.Set<InviteMe.Domain.AI.ThankYouTemplate>().CountAsync());
        Assert.False(template.UsedFallback);
        Assert.Equal(0, await db.ThankYouMessages.CountAsync());
        using var secondGeneration = await f.Owner.PostAsJsonAsync(root + "/generate-options",
            new { guestIds = ids, includeGiftAmount = false, variantCount = 1 });
        Assert.Equal(HttpStatusCode.Forbidden, secondGeneration.StatusCode);
        using var quotaError = JsonDocument.Parse(await secondGeneration.Content.ReadAsStringAsync());
        Assert.Equal("PLAN_LIMIT_REACHED", quotaError.RootElement.GetProperty("code").GetString());
        Assert.Equal(1, f.Ai.Calls);
        await Read<ThankYouTemplateDto>(await f.Owner.PostAsJsonAsync(root + "/" + template.Id + "/approve",
            new ApproveThankYouTemplate(template.Version)));
        var sendRoot = $"/api/weddings/{f.WeddingId}/ai/thank-you-messages";
        using var request = new HttpRequestMessage(HttpMethod.Post, sendRoot + "/send")
        { Content = JsonContent.Create(new QueueThankYouTemplateMessages(template.Id, ids, ["EMAIL"], ConfirmReceptionsEnded: true)) };
        request.Headers.Add("Idempotency-Key", "all-guests-one-template");
        var result = await f.Owner.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, result.StatusCode);
        var queued = await Read<ThankYouBatchQueued>(result);
        var batch = await Read<ThankYouSendBatchDto>(await f.Owner.GetAsync(sendRoot + "/batches/" + queued.Id));
        Assert.Equal(181, batch.TotalCount);
        Assert.All(batch.Jobs, job => Assert.Equal(template.Id, job.TemplateId));
        Assert.Equal(1, f.Ai.Calls);
        using var replay = new HttpRequestMessage(HttpMethod.Post, sendRoot + "/send")
        { Content = JsonContent.Create(new QueueThankYouTemplateMessages(template.Id, ids.Reverse().ToArray(), ["EMAIL"], ConfirmReceptionsEnded: true)) };
        replay.Headers.Add("Idempotency-Key", "all-guests-one-template");
        var replayed = await Read<ThankYouBatchQueued>(await f.Owner.SendAsync(replay));
        Assert.True(replayed.Replayed);
        Assert.Equal(queued.Id, replayed.Id);
        Assert.Equal(181, await db.ThankYouSendJobs.CountAsync(x => x.BatchId == queued.Id));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task ThankYouEnforcesReceptionEndRulesDeduplicationSmsPreviewGenerateAndRetry() => WithApi(async (db, f) =>
    {
        var premium = await db.Plans.SingleAsync(p => p.Code == InviteMe.Domain.Billing.Plan.Premium);
        db.Add(InviteMe.Domain.Billing.Subscription.ForWedding(f.OwnerId, premium.Id, f.WeddingId, DateTimeOffset.UtcNow));
        var reception = InviteMe.Domain.Weddings.WeddingReception.Create(f.WeddingId, "Tiệc nhà trai", DateTimeOffset.UtcNow);
        reception.Configure(DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(3), "Asia/Ho_Chi_Minh", "Sảnh A", null, null, null, DateTimeOffset.UtcNow);
        db.Set<InviteMe.Domain.Weddings.WeddingReception>().Add(reception);
        var duplicateGuest = (await PlanningTestData.Guests(db, f.WeddingId, "PENDING", "Personalized Guest"))[0];
        var dupMember = await db.Set<Guest>().FirstOrDefaultAsync(m => m.ReceptionInvitationId == duplicateGuest.Id);
        if (dupMember is not null)
        {
            dupMember.Email = "guest@example.test";
            dupMember.Phone = "+84912345678";
        }
        duplicateGuest.InvitationToken = Convert.ToHexString(global::System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        await db.SaveChangesAsync();

        var templateRoot = $"/api/weddings/{f.WeddingId}/ai/thank-you-templates";
        var templates = await Read<IReadOnlyList<ThankYouTemplateDto>>(await f.Owner.PostAsJsonAsync(templateRoot + "/generate-options",
            new GenerateThankYouTemplateOptions([f.GuestId], VariantCount: 1, Tone: "WARM", IncludeGiftAmount: false)));
        var template = Assert.Single(templates);
        await Read<ThankYouTemplateDto>(await f.Owner.PostAsJsonAsync(templateRoot + "/" + template.Id + "/approve",
            new ApproveThankYouTemplate(template.Version)));
        var sendRoot = $"/api/weddings/{f.WeddingId}/ai/thank-you-messages";

        async Task<HttpResponseMessage> Send(QueueThankYouTemplateMessages input, string key)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, sendRoot + "/send") { Content = JsonContent.Create(input) };
            req.Headers.Add("Idempotency-Key", key);
            return await f.Owner.SendAsync(req);
        }
        static async Task AssertProblem(HttpStatusCode status, string code, HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == status, $"Expected {(int)status} got {(int)response.StatusCode}: {body}");
            Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
        }

        // Wedding-wide only, active reception not ended, and explicit end confirmation are enforced.
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "THANK_YOU_WEDDING_WIDE_ONLY",
            await Send(new(template.Id, [f.GuestId], ["EMAIL"], ReceptionId: reception.Id, ConfirmReceptionsEnded: true), "ty-scope"));
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "WEDDING_RECEPTIONS_NOT_ENDED",
            await Send(new(template.Id, [f.GuestId], ["EMAIL"], ConfirmReceptionsEnded: true), "ty-not-ended"));

        reception.Configure(DateTimeOffset.UtcNow.AddHours(-5), DateTimeOffset.UtcNow.AddHours(-1), "Asia/Ho_Chi_Minh", "Sảnh A", null, null, null, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "WEDDING_RECEPTIONS_END_CONFIRMATION_REQUIRED",
            await Send(new(template.Id, [f.GuestId], ["EMAIL"], ConfirmReceptionsEnded: false), "ty-confirm"));

        // Duplicate recipient detection & profile linking.
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "THANK_YOU_DUPLICATE_RECIPIENT",
            await Send(new(template.Id, [f.GuestId, duplicateGuest.Id], ["EMAIL"], ConfirmReceptionsEnded: true), "ty-dup"));
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "THANK_YOU_RECIPIENT_PROFILES_NOT_DUPLICATES",
            await f.Owner.PostAsJsonAsync(sendRoot + "/recipients/link-duplicates", new LinkThankYouRecipientGuests([f.GuestId, f.OtherGuestId])));
        var linked = await Read<JsonElement>(await f.Owner.PostAsJsonAsync(sendRoot + "/recipients/link-duplicates",
            new LinkThankYouRecipientGuests([f.GuestId, duplicateGuest.Id])));
        Assert.NotEqual(Guid.Empty, linked.GetProperty("thankYouIdentityId").GetGuid());

        // Sending to one profile blocks queueing the linked duplicate profile; failed jobs can be retried.
        var queued = await Read<ThankYouBatchQueued>(await Send(
            new(template.Id, [f.GuestId], ["EMAIL"], ConfirmReceptionsEnded: true), "ty-first-send"));
        await AssertProblem(HttpStatusCode.UnprocessableEntity, "THANK_YOU_ALREADY_QUEUED",
            await Send(new(template.Id, [duplicateGuest.Id], ["EMAIL"], ConfirmReceptionsEnded: true), "ty-linked-dup"));

        await using (var scope = f.Factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IThankYouMessageStore>();
            var lease = Guid.NewGuid();
            var claimed = Assert.Single(await store.ClaimDueAsync(lease, 10, "http://localhost:3000", default));
            await store.MarkFailedAsync(claimed.JobId, lease, "TEST_TEMP_FAILURE", retry: false, default);
        }
        var retried = await Read<JsonElement>(await f.Owner.PostAsync(sendRoot + $"/batches/{queued.Id}/retry", null));
        Assert.Equal(1, retried.GetProperty("retried").GetInt32());
        var afterRetry = await Read<ThankYouSendBatchDto>(await f.Owner.GetAsync(sendRoot + "/batches/" + queued.Id));
        Assert.Equal(1, afterRetry.PendingCount);

        // SMS preview & SMS AI generation.
        var smsPreview = await Read<IReadOnlyList<ThankYouSmsPreviewItem>>(await f.Owner.PostAsJsonAsync(
            sendRoot + "/sms/preview", new ThankYouSmsPreviewRequest([f.GuestId, f.OtherGuestId], "Cảm ơn bạn đã chung vui!")));
        Assert.Equal(2, smsPreview.Count);
        Assert.All(smsPreview, item =>
        {
            Assert.True(item.HasPhone);
            Assert.InRange(item.Segments, 1, 3);
            Assert.Contains(item.GuestName, item.Content);
        });
        var smsGenerated = await Read<ThankYouSmsGenerated>(await f.Owner.PostAsJsonAsync(
            sendRoot + "/sms/generate", new GenerateThankYouSmsRequest([f.GuestId])));
        Assert.False(string.IsNullOrWhiteSpace(smsGenerated.Content));
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task EmailSmsAndPublicLetterUseTheGuestsHonorific() => WithApi(async (db, f) =>
    {
        var member = await db.Set<Guest>().Where(x => x.ReceptionInvitationId == f.GuestId).OrderBy(x => x.InvitationOrder).FirstAsync();
        member.Honorific = "Bác"; await db.SaveChangesAsync();
        var templateRoot = $"/api/weddings/{f.WeddingId}/ai/thank-you-templates";
        var template = Assert.Single(await Read<IReadOnlyList<ThankYouTemplateDto>>(await f.Owner.PostAsJsonAsync(
            templateRoot + "/generate-options", new GenerateThankYouTemplateOptions([f.GuestId]))));
        await Read<ThankYouTemplateDto>(await f.Owner.PostAsJsonAsync($"{templateRoot}/{template.Id}/approve", new ApproveThankYouTemplate(template.Version)));
        var sendRoot = $"/api/weddings/{f.WeddingId}/ai/thank-you-messages";
        var sms = await Read<IReadOnlyList<ThankYouSmsPreviewItem>>(await f.Owner.PostAsJsonAsync(sendRoot + "/sms/preview",
            new ThankYouSmsPreviewRequest([f.GuestId, f.OtherGuestId], null)));
        Assert.StartsWith("Bác Personalized Guest thân mến, Cảm ơn bác đã dành tình cảm cho chúng cháu!", sms.Single(x => x.GuestId == f.GuestId).Content);
        Assert.StartsWith("Second Guest thân mến, Cảm ơn bạn đã dành tình cảm cho chúng mình!", sms.Single(x => x.GuestId == f.OtherGuestId).Content);

        using var send = new HttpRequestMessage(HttpMethod.Post, sendRoot + "/send")
        { Content = JsonContent.Create(new QueueThankYouTemplateMessages(template.Id, [f.GuestId], ["EMAIL"], ConfirmReceptionsEnded: true)) };
        send.Headers.Add("Idempotency-Key", "voice");
        await Read<ThankYouBatchQueued>(await f.Owner.SendAsync(send));
        await using (var scope = f.Factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IThankYouMessageStore>();
            var lease = Guid.NewGuid();
            var job = Assert.Single(await store.ClaimDueAsync(lease, 10, "http://localhost:3000", default));
            Assert.Contains("Bác Personalized Guest", job.Content);
            Assert.Contains("chúng cháu", job.Content);
            Assert.DoesNotContain("bạn", job.Content); Assert.DoesNotContain("{{", job.Content);
            await store.MarkSentAsync(job.JobId, lease, "test", default);
            var letter = await store.PublicLetterAsync(f.Token, default);
            Assert.Equal("Bác Personalized Guest", letter!.GuestName);
            Assert.Contains("chúng cháu", letter.Content);
        }
    });

    private static Task WithApi(Func<InviteMeDbContext, Fixture, Task> test) => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        var ai = new TestAi();
        await using var source = ReceptionFixture.Api(db);
        await using var factory = source.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            foreach (var registration in services.Where(x => x.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                (x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.ThankYouDeliveryWorker) ||
                 x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker))).ToArray()) services.Remove(registration);
            services.RemoveAll<IAiTextGenerator>(); services.AddSingleton<IAiTextGenerator>(ai);
        }));
        using var owner = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        await SignIn(owner, "thank-you-shared-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "thank-you-shared-test");
        await using var scoped = await ReceptionFixture.ForWedding(db, wedding.Id);
        using var import = new HttpRequestMessage(HttpMethod.Post, $"/api/weddings/{wedding.Id}/receptions/{scoped.CurrentReceptionId}/guest-planning/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new PlanningRow(2, "Personalized Guest", Side: "BRIDE", Email: "guest@example.test", Phone: "+84912345678"),
                new PlanningRow(3, "Second Guest", Side: "GROOM", Email: "second@example.test", Phone: "+84912345679")
            ]))
        };
        import.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await Read<PlanningImportResult>(await owner.SendCheckedImportAsync(import));
        var ids = imported!.Items.Select(x => x.GuestId).ToArray();
        var guest = await scoped.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.Id == ids[0]);
        var now = DateTimeOffset.UtcNow;
        await db.Set<InviteMe.Domain.Weddings.WeddingReception>().Where(r => r.Id == scoped.CurrentReceptionId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.StartsAt, now.AddHours(-4))
                .SetProperty(r => r.EndsAt, now.AddHours(-1)).SetProperty(r => r.RsvpOpensAt, now.AddDays(-1)));
        await test(db, new Fixture(factory, owner, ids[0], ids[1], wedding.Id, wedding.OwnerUserId, guest.InvitationToken!, ai));
    });

    private static async Task SignIn(HttpClient client, string name)
    {
        const string password = "Test-only-Pass123!";
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/auth/register", new RegisterAccount(name + "@example.test", password, name))).StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new LoginAccount(name + "@example.test", password));
        var token = (await login.Content.ReadFromJsonAsync<TokenDto>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private sealed record Fixture(WebApplicationFactory<Program> Factory, HttpClient Owner, Guid GuestId, Guid OtherGuestId,
        Guid WeddingId, Guid OwnerId, string Token, TestAi Ai)
    {
        public HttpClient Client() => Factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
    }

    private sealed class TestAi : IAiTextGenerator
    {
        public AiTextRequest? LastRequest { get; private set; }
        public bool Fail { get; set; }
        public int Calls { get; private set; }
        public Task<AiTextResult> GenerateAsync(AiTextRequest request, CancellationToken ct)
        {
            Calls++; LastRequest = request;
            if (Fail) throw new InviteMe.Application.Common.Errors.ApplicationProblemException(InviteMe.Application.Common.Errors.ProblemKind.Unavailable, "AI_PROVIDER_UNAVAILABLE", "unavailable");
            if (request.Purpose == "THANK_YOU_SMS")
                return Task.FromResult(new AiTextResult("Cảm ơn bạn rất nhiều vì đã đến chung vui cùng chúng mình!", "test-model", 60, 30));
            var includeGift = request.Context?.Contains("includeGiftThanks=true", StringComparison.Ordinal) == true;
            var count = int.Parse(global::System.Text.RegularExpressions.Regex.Match(request.Context ?? "", @"variantCount=(\d+)").Groups[1].Value);
            var options = Enumerable.Range(0, count).Select(i => ThankYouGenerationPolicy.Fallback(request.Tone, includeGift, i));
            return Task.FromResult(new AiTextResult(JsonSerializer.Serialize(new { templates = options }), "test-model", 100, 60));
        }
    }
}

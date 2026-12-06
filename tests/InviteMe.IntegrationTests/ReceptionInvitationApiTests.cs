using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Invitations;
using InviteMe.Domain.Weddings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InviteMe.IntegrationTests;

public sealed class ReceptionInvitationApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task IndependentPublicationCopyMessagingAndDeliveryPreserveLegacy() => SchemaV2MigrationTests.InDatabase(async db =>
    {
        await db.Database.MigrateAsync();
        await using var baseFactory = new DatabaseApiFactory(db.Database.GetConnectionString()!, additionalConfiguration:
            new Dictionary<string, string?> { ["MultiReception:Enabled"] = "true", ["InvitationMessaging:WorkerEnabled"] = "false" });
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            foreach (var row in services.Where(x => x.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker)).ToArray()) services.Remove(row);
            services.RemoveAll<IInvitationChannelSender>(); services.AddSingleton<IInvitationChannelSender, FakeSender>();
            services.RemoveAll<InvitationMessagingLinks>(); services.AddSingleton(new InvitationMessagingLinks("http://localhost:3000", "https://api.example.test"));
        }));
        using var owner = await SignIn(factory, "reception-invitation-owner");
        using var outsider = await SignIn(factory, "reception-invitation-outsider");
        var wedding = await CoHostPermissionTests.CreateWedding(db, owner, "reception-invitations");
        var legacy = WeddingSettings.Create(wedding.Id);
        legacy.SaveInvitationDraft(PublicationLifecycleTests.Design("Legacy retained").GetRawText());
        db.Add(legacy); await db.SaveChangesAsync();
        var legacyVersion = legacy.InvitationDesignVersion;
        async Task<ReceptionDto> Reception(string type) => await Read<ReceptionDto>(await owner.PostAsJsonAsync($"/api/weddings/{wedding.Id}/receptions", new { type }));
        var groom = await Reception("GROOM"); var bride = await Reception("BRIDE"); var joint = await Reception("JOINT");
        string Root(Guid id) => $"/api/weddings/{wedding.Id}/receptions/{id}";
        async Task<PlanningGuestDto> Guest(Guid reception, string name)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Root(reception) + "/guest-planning/guests")
            { Content = JsonContent.Create(new CreatePlanningGuest(name, Email: $"{name}@example.test", Phone: reception == groom.Id ? "0901234567" : "0901234568")) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await Read<PlanningGuestDto>(await owner.SendAsync(request));
        }
        var g = await Guest(groom.Id, "Groom"); var b = await Guest(bride.Id, "Bride");
        var foreignWedding = await CoHostPermissionTests.CreateWedding(db, outsider, "foreign-invitation-source");
        var foreignReception = await Read<ReceptionDto>(await outsider.PostAsJsonAsync($"/api/weddings/{foreignWedding.Id}/receptions", new { type = "GROOM" }));
        await Read<InvitationDesignDto>(await outsider.PutAsJsonAsync($"/api/weddings/{foreignWedding.Id}/receptions/{foreignReception.Id}/invitation-design", new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Foreign secret"))));

        var groomDesign = Root(groom.Id) + "/invitation-design";
        var brideDesign = Root(bride.Id) + "/invitation-design";
        var first = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(groomDesign, new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Groom artwork"))));
        var published = await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(groomDesign + "/publish", new PublishInvitationDesign(first.Version, 0)));
        Assert.Equal("PUBLISHED", published.Status); Assert.False(published.HasUnpublishedChanges);
        var bd = await Read<InvitationDesignDto>(await owner.PutAsJsonAsync(brideDesign, new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Bride artwork"))));
        Assert.Equal("DRAFT", bd.Status);
        Assert.Null((await owner.GetFromJsonAsync<InvitationDesignDto>(Root(joint.Id) + "/invitation-design"))!.Document);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(groomDesign)).StatusCode);
        var presets = InvitationWording.Defaults().Select(x => x with { Content = "Mời {{recipientLabel}} đến tiệc nhà gái." }).ToArray();
        await Read<WordingSettingsDto>(await owner.PutAsJsonAsync(Root(bride.Id) + "/invitation-wording", new SaveWordingSettings(0, presets)));
        var copied = await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(brideDesign + "/copy", new CopyReceptionInvitation(groom.Id, bd.Version)));
        Assert.Equal("DRAFT", copied.Status); Assert.Equal(1, copied.WordingVersion);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(first.Document!.Value.GetRawText()), System.Text.Json.Nodes.JsonNode.Parse(copied.Document!.Value.GetRawText())));
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(brideDesign + "/copy", new CopyReceptionInvitation(groom.Id, bd.Version))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(brideDesign + "/copy", new CopyReceptionInvitation(Guid.NewGuid(), copied.Version))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(brideDesign + "/copy", new CopyReceptionInvitation(foreignReception.Id, copied.Version))).StatusCode);
        var tokens = await db.Set<ReceptionInvitation>().IgnoreQueryFilters().Where(x => x.WeddingId == wedding.Id).ToDictionaryAsync(x => x.Id, x => x.InvitationToken);
        using var anonymous = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var publicBefore = await Read<PublicInvitationDto>(await anonymous.GetAsync($"/api/guest-invitations/{tokens[g.Id]}"));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[b.Id]}")).StatusCode);
        var groomInfo = new UpdateReception(groom.Version, new DateTimeOffset(2027, 6, 18, 12, 0, 0, TimeSpan.Zero), null, "Asia/Ho_Chi_Minh", "Groom hall", "Groom address", null, 100);
        var brideInfo = new UpdateReception(bride.Version, new DateTimeOffset(2027, 6, 20, 12, 0, 0, TimeSpan.Zero), null, "Asia/Ho_Chi_Minh", "Bride hall", "Bride address", null, 100);
        var groomSaved = await Read<ReceptionDto>(await owner.PutAsJsonAsync(Root(groom.Id), groomInfo));
        var brideSaved = await Read<ReceptionDto>(await owner.PutAsJsonAsync(Root(bride.Id), brideInfo));
        var unchanged = (await owner.GetFromJsonAsync<InvitationDesignDto>(groomDesign))!;
        Assert.Equal(published.Version, unchanged.Version); Assert.False(unchanged.HasUnpublishedChanges);
        Assert.Equal(publicBefore.Document.GetRawText(), (await Read<PublicInvitationDto>(await anonymous.GetAsync($"/api/guest-invitations/{tokens[g.Id]}"))).Document.GetRawText());
        foreach (var reception in new[] { groom.Id, bride.Id })
        {
            await using var scope = factory.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ReceptionExecutionContext>().Bind(wedding.Id, reception);
            var context = await scope.ServiceProvider.GetRequiredService<IInvitationMessagingStore>().WeddingContextAsync(wedding.Id, default);
            Assert.Equal(reception == groom.Id ? "Groom hall" : "Bride hall", context!.VenueName);
            Assert.Equal(reception == groom.Id ? groomSaved.StartsAt : brideSaved.StartsAt, context.EventDateTime);
        }
        async Task<InvitationDraftDto> Draft(Guid reception, string subject) => await Read<InvitationDraftDto>(await owner.PutAsJsonAsync(Root(reception) + "/invitation-messages/draft", new SaveInvitationDraft(subject, InvitationMessageTemplate.Default(), 0)));
        var gdraft = await Draft(groom.Id, "Groom message"); var bdraft = await Draft(bride.Id, "Bride message");
        var competing = await Task.WhenAll(owner.PutAsJsonAsync(Root(groom.Id) + "/invitation-messages/draft", new SaveInvitationDraft("Groom message", InvitationMessageTemplate.Default(), gdraft.Version)),
            owner.PutAsJsonAsync(Root(groom.Id) + "/invitation-messages/draft", new SaveInvitationDraft("Groom message", InvitationMessageTemplate.Default(), gdraft.Version)));
        Assert.Single(competing, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(competing, x => x.StatusCode == HttpStatusCode.Conflict);

        await Read<InvitationDesignDto>(await owner.PostAsJsonAsync(brideDesign + "/publish", new PublishInvitationDesign(copied.Version, 1)));
        Assert.Equal(bdraft, await owner.GetFromJsonAsync<InvitationDraftDto>(Root(bride.Id) + "/invitation-messages/draft"));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync(Root(bride.Id) + $"/invitation-messages/preview/{g.Id}", null)).StatusCode);
        var preview = await Read<InvitationPreviewDto>(await owner.PostAsync(Root(bride.Id) + $"/invitation-messages/preview/{b.Id}", null));
        Assert.Contains("Bride hall", preview.EmailPlainText); Assert.DoesNotContain("Groom hall", preview.EmailPlainText);
        async Task<InvitationSendBatchDto> Queue(Guid reception, Guid guest, string key, string channel = "EMAIL")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Root(reception) + "/invitation-messages/send") { Content = JsonContent.Create(new QueueInvitationBatch([guest], null, [channel])) };
            request.Headers.Add("Idempotency-Key", key); return await Read<InvitationSendBatchDto>(await owner.SendAsync(request));
        }
        var gbatch = await Queue(groom.Id, g.Id, "same-key"); var bbatch = await Queue(bride.Id, b.Id, "same-key");
        Assert.NotEqual(gbatch.Id, bbatch.Id); Assert.Equal(gbatch.Id, (await Queue(groom.Id, g.Id, "same-key")).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(Root(bride.Id) + $"/invitation-messages/batches/{gbatch.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsync(Root(bride.Id) + $"/invitation-messages/batches/{gbatch.Id}/retry", null)).StatusCode);
        await owner.PutAsJsonAsync(Root(bride.Id) + "/invitation-messages/draft", new SaveInvitationDraft("Edited later", InvitationMessageTemplate.Default(), bdraft.Version));
        await using (var worker = factory.Services.CreateAsyncScope())
        {
            var store = worker.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
            var lease = Guid.NewGuid(); var claimed = await store.ClaimDueAsync(lease, 10, default);
            Assert.Equal(2, claimed.Count); Assert.Contains(claimed, x => x.Subject == InvitationMessageTemplate.PersonalizeSubject("Bride message", "Bride", wedding.Title));
            foreach (var job in claimed) Assert.True(await store.CanDispatchAsync(job.JobId, lease, default));
            foreach (var job in claimed) await store.MarkSentAsync(job.JobId, lease, "synthetic", default);
        }
        Assert.Equal(2, await db.Set<InvitationDeliveryConsumption>().CountAsync());
        Assert.Equal(2, (await owner.GetFromJsonAsync<InviteMe.Application.Features.Billing.WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.EmailInvites);
        Assert.Equal("SENT", (await owner.GetFromJsonAsync<InvitationSendBatchDto>(Root(bride.Id) + $"/invitation-messages/batches/{bbatch.Id}"))!.Status);
        await Queue(groom.Id, g.Id, "groom-sms", "SMS"); await Queue(bride.Id, b.Id, "bride-sms", "SMS");
        IReadOnlyList<InvitationOutboundMessage> sms;
        await using (var worker = factory.Services.CreateAsyncScope())
        {
            var store = worker.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
            var lease = Guid.NewGuid(); sms = await store.ClaimDueAsync(lease, 10, default, true, "TEXTBEE");
            Assert.Equal(2, sms.Count); Assert.All(sms, x => Assert.Equal("SMS", x.Channel));
            foreach (var job in sms) await store.MarkAcceptedAsync(job.JobId, lease, "TEXTBEE", "synthetic-" + job.JobId, default);
        }
        Assert.Equal(2, (await owner.GetFromJsonAsync<InviteMe.Application.Features.Billing.WeddingPlanDto>($"/api/weddings/{wedding.Id}/plan"))!.Usage.SmsInvites);
        await Queue(groom.Id, g.Id, "groom-after"); await Queue(bride.Id, b.Id, "bride-after");
        var entity = await db.Set<WeddingReception>().SingleAsync(x => x.Id == groom.Id); entity.BeginDeletion(DateTimeOffset.UtcNow); await db.SaveChangesAsync();
        await using (var callback = factory.Services.CreateAsyncScope())
        {
            var receipts = callback.ServiceProvider.GetRequiredService<ITextbeeDeliveryStore>();
            foreach (var job in sms)
                Assert.True(await receipts.ApplyStatusAsync("synthetic-" + job.JobId, job.Recipient, "DELIVERED", null, DateTimeOffset.UtcNow, null, null, default));
        }
        Assert.Equal(2, await db.Set<InvitationDeliveryConsumption>().CountAsync(x => x.ProviderStatus == "DELIVERED"));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[g.Id]}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/guest-invitations/{tokens[b.Id]}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync(groomDesign, new SaveInvitationDesign(published.Version, PublicationLifecycleTests.Design("blocked")))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(brideDesign + "/copy", new CopyReceptionInvitation(groom.Id, copied.Version + 1))).StatusCode);
        await using (var worker = factory.Services.CreateAsyncScope())
        {
            var claimed = await worker.ServiceProvider.GetRequiredService<IInvitationMessagingStore>().ClaimDueAsync(Guid.NewGuid(), 10, default);
            Assert.Equal(InvitationMessageTemplate.PersonalizeSubject("Edited later", "Bride", wedding.Title), Assert.Single(claimed).Subject);
        }
        var historicalJob = Guid.NewGuid();
        var retainedRecipient = "+84901234568";
        db.Add(new InvitationDeliveryConsumption { JobId = historicalJob, WeddingId = wedding.Id, ReceptionId = groom.Id,
            Channel = "SMS", CreatedAt = DateTimeOffset.UtcNow, ProviderName = "TEXTBEE", ProviderMessageId = "retired-synthetic",
            RecipientCorrelation = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(retainedRecipient))), ProviderStatus = "ACCEPTED" });
        await db.SaveChangesAsync();
        await using (var callback = factory.Services.CreateAsyncScope())
        {
            var receipts = callback.ServiceProvider.GetRequiredService<ITextbeeDeliveryStore>();
            Assert.False(await receipts.ApplyStatusAsync("retired-synthetic", "+84909999999", "DELIVERED", null, null, null, null, default));
            Assert.True(await receipts.ApplyStatusAsync("retired-synthetic", retainedRecipient, "DELIVERED", null, null, null, null, default));
            Assert.True(await receipts.ApplyStatusAsync("retired-synthetic", retainedRecipient, "DELIVERED", null, null, null, null, default));
        }
        Assert.Equal("DELIVERED", (await db.Set<InvitationDeliveryConsumption>().AsNoTracking().SingleAsync(x => x.JobId == historicalJob)).ProviderStatus);
        Assert.False(await db.InvitationSendJobs.IgnoreQueryFilters().AnyAsync(x => x.Id == historicalJob));
        var old = await db.WeddingSettings.AsNoTracking().SingleAsync(x => x.WeddingId == wedding.Id);
        Assert.Equal(legacyVersion, old.InvitationDesignVersion); Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(legacy.InvitationDraftDocumentJson!), System.Text.Json.Nodes.JsonNode.Parse(old.InvitationDraftDocumentJson!)));
        Assert.Empty(await db.InvitationDrafts.ToListAsync()); Assert.Empty(await db.Set<InvitationWordingSettings>().ToListAsync());
    });

    private static async Task<HttpClient> SignIn(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, string name)
    {
        var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false });
        var email = name + "@example.test";
        await Read<System.Text.Json.JsonElement>(await client.PostAsJsonAsync("/api/auth/register",
            new InviteMe.Application.Ports.Authentication.RegisterAccount(email, "Test-only-Pass123!", name)));
        var token = await Read<InviteMe.Application.Features.Identity.Accounts.TokenDto>(await client.PostAsJsonAsync("/api/auth/login",
            new InviteMe.Application.Ports.Authentication.LoginAccount(email, "Test-only-Pass123!")));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.AccessToken);
        return client;
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private sealed class FakeSender : IInvitationChannelSender
    {
        public bool IsAvailable(string channel) => true;
        public string ProviderNameFor(string channel) => "MOCK";
        public Task<InvitationDeliveryReceipt> SendAsync(InvitationOutboundMessage message, CancellationToken ct) => Task.FromResult(new InvitationDeliveryReceipt("synthetic"));
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Domain.Guests;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Identity.Accounts;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Invitations;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Domain.Weddings;
using InviteMe.Domain.Billing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InviteMe.IntegrationTests;

public sealed class InvitationMessagingApiTests
{
    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task GeneratesPreviewsQueuesIdempotentlyAndTestSendsToAccountEmail() => SchemaV2MigrationTests.InDatabase(async setup =>
    {
        await setup.Database.MigrateAsync();
        var sender = new RecordingChannelSender();
        var ai = new InvitationAi();
        await using var baseFactory = ReceptionFixture.Api(setup);
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["InvitationMessaging:WorkerEnabled"] = "false",
                ["InvitationMessaging:PublicApiUrl"] = "https://api.inviteme.asia"
            }));
            builder.ConfigureTestServices(services =>
            {
                // This test claims jobs itself. Remove the hosted worker even when environment
                // configuration enabled it before the test configuration was applied.
                foreach (var registration in services.Where(x =>
                    x.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                    (x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker) ||
                     x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.ThankYouDeliveryWorker))).ToArray())
                    services.Remove(registration);
                services.RemoveAll<IAiTextGenerator>();
                services.AddSingleton<IAiTextGenerator>(ai);
                services.RemoveAll<IInvitationChannelSender>();
                services.AddSingleton<IInvitationChannelSender>(sender);
                // Links are captured during DI registration; override the singleton as well
                // so a developer's local HTTP configuration cannot affect email-image assertions.
                services.RemoveAll<InvitationMessagingLinks>();
                services.AddSingleton(new InvitationMessagingLinks("http://localhost:3000", "https://api.inviteme.asia"));
            });
        });
        using var owner = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false, HandleCookies = false
        });
        const string password = "Test-only-Pass123!";
        await owner.PostAsJsonAsync("/api/auth/register", new RegisterAccount("invitation-messaging@example.test", password, "Messaging Owner"));
        var login = await owner.PostAsJsonAsync("/api/auth/login", new LoginAccount("invitation-messaging@example.test", password));
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<TokenDto>())!.AccessToken);
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "message-test");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id, openRsvp: false);
        var coverUrl = $"/media/wedding-covers/{wedding.Id:N}/{new string('a', 48)}.jpg";
        wedding.UpdateSetup("Minh & Lan", wedding.Slug, wedding.MaxCapacity!.Value, coverUrl);
        var reception = await setup.Set<InviteMe.Domain.Weddings.WeddingReception>().SingleAsync(x => x.Id == db.CurrentReceptionId);
        reception.Configure(reception.StartsAt, reception.EndsAt, reception.Timezone,
            "Nhà hàng Hoa Sen", "12 Đường Hoa, TP. Hồ Chí Minh", null, wedding.MaxCapacity, DateTimeOffset.UtcNow);
        await setup.SaveChangesAsync();
        var settings = WeddingSettings.Create(wedding.Id);
        settings.SetMainEvent(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.FromHours(7)),
            "Nhà hàng Hoa Sen", "12 Đường Hoa, TP. Hồ Chí Minh");
        db.WeddingSettings.Add(settings);
        await db.SaveChangesAsync();
        var guestsPath = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning";
        using var importRequest = new HttpRequestMessage(HttpMethod.Post, guestsPath + "/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new PlanningRow(1, "Nguyễn Văn An", Phone: "0900123456", Email: "an@example.test", Group: GuestGroupKind.RELATIVES)]))
        };
        importRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var imported = await owner.SendCheckedImportAsync(importRequest);
        Assert.True(imported.StatusCode == HttpStatusCode.Created,
            $"Guest import failed ({(int)imported.StatusCode}): {await imported.Content.ReadAsStringAsync()}");
        var importResult = (await imported.Content.ReadFromJsonAsync<PlanningImportResult>())!;
        var guestId = importResult.Items.Single().GuestId;
        var groupId = GuestGroupKind.RELATIVES;
        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/invitation-messages";

        var generated = await owner.PostAsJsonAsync(path + "/draft/generate", new GenerateInvitationDraft());
        Assert.Equal(HttpStatusCode.OK, generated.StatusCode);
        Assert.Equal("WEDDING_INVITATION", ai.LastRequest!.Purpose);
        Assert.Equal("", ai.LastRequest.Tone);
        using var aiContext = System.Text.Json.JsonDocument.Parse(ai.LastRequest.Context!);
        Assert.Equal("Minh & Lan", aiContext.RootElement.GetProperty("coupleNames").GetString());
        Assert.Equal("Nhà hàng Hoa Sen", aiContext.RootElement.GetProperty("venueName").GetString());
        var draft = (await generated.Content.ReadFromJsonAsync<InvitationDraftDto>())!;
        Assert.False(draft.UsedFallback);
        Assert.False(draft.SmsUsedFallback);
        Assert.DoesNotContain("{{", draft.Content);
        Assert.DoesNotContain("QR", draft.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(InvitationMessageTemplate.DefaultSms(), draft.SmsContent);
        var personalised = await owner.PutAsJsonAsync(path + "/draft", new SaveInvitationDraft(
            "Thiệp mời", draft.Content, draft.Version, draft.SmsContent));
        Assert.Equal(HttpStatusCode.OK, personalised.StatusCode);
        var savedBeforeSmsGeneration = (await personalised.Content.ReadFromJsonAsync<InvitationDraftDto>())!;
        const string smsTemplate = "Thân mời {{GuestName}} đến dự lễ cưới của {{CoupleNames}} vào {{EventDateTime}} " +
            "tại {{VenueName}}, {{VenueAddress}}. Rất mong được đón bạn. {{RsvpButton: Xác nhận tham dự}}";
        ai.SmsText = System.Text.Json.JsonSerializer.Serialize(new { template = smsTemplate });
        var smsGenerated = await owner.PostAsJsonAsync(path + "/draft/generate-sms",
            new GenerateInvitationSmsDraft(savedBeforeSmsGeneration.Version));
        Assert.Equal(HttpStatusCode.OK, smsGenerated.StatusCode);
        Assert.Equal("WEDDING_INVITATION_SMS", ai.LastRequest!.Purpose);
        using var smsAiContext = System.Text.Json.JsonDocument.Parse(ai.LastRequest.Context!);
        // SMS AI writes a reusable template: it only sees field keys, never recipient or wedding values.
        var availableFields = smsAiContext.RootElement.GetProperty("availableFields").EnumerateArray()
            .Select(x => x.GetProperty("key").GetString()).ToArray();
        Assert.Contains("GuestName", availableFields);
        Assert.Contains("CoupleNames", availableFields);
        Assert.Contains("EventDateTime", availableFields);
        Assert.Contains("VenueName", availableFields);
        Assert.Contains("VenueAddress", availableFields);
        Assert.True(smsAiContext.RootElement.GetProperty("includeRsvpButton").GetBoolean());
        Assert.DoesNotContain("Nguyễn Văn An", ai.LastRequest.Context!);
        Assert.DoesNotContain("Nhà hàng Hoa Sen", ai.LastRequest.Context!);
        draft = (await smsGenerated.Content.ReadFromJsonAsync<InvitationDraftDto>())!;
        Assert.Equal(savedBeforeSmsGeneration.Subject, draft.Subject);
        Assert.Equal(savedBeforeSmsGeneration.Content, draft.Content);
        Assert.StartsWith("Thân mời {{GuestName}} đến dự lễ cưới của {{CoupleNames}} vào {{EventDateTime}}", draft.SmsContent);
        Assert.EndsWith("{{RsvpButton: Xác nhận tham dự}}", draft.SmsContent);
        Assert.True(InvitationMessageTemplate.IsSafeSmsCopy(draft.SmsContent));
        Assert.False(draft.SmsCopyWasShortened);
        Assert.Equal(InvitationMessageTemplate.MaxSmsCodeUnits, draft.SmsCopyLimit);
        Assert.False(draft.SmsUsedFallback);
        var preview = await owner.PostAsync(path + "/preview/" + guestId, null);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var previewBody = await preview.Content.ReadFromJsonAsync<InvitationPreviewDto>();
        Assert.Contains("vui được mời", previewBody!.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Thiệp mời — Minh & Lan mời Nguyễn Văn An", previewBody.Subject);
        var previewHtml = WebUtility.HtmlDecode(previewBody.EmailHtml);
        Assert.Contains("Thân gửi Nguyễn Văn An", previewHtml);
        Assert.Contains("Nhà hàng Hoa Sen", previewHtml);
        Assert.Contains("12 Đường Hoa", previewHtml);
        Assert.Contains("https://api.inviteme.asia/media/wedding-covers/", previewBody.EmailHtml);
        Assert.Contains("Xác nhận tham dự", previewHtml);
        Assert.Contains("Nguyễn Văn An", previewBody.SmsContent);
        Assert.True(InvitationMessageTemplate.IsSmsLengthSupported(previewBody.SmsContent));
        Assert.Contains("Minh & Lan", previewBody.SmsContent);
        Assert.Contains("01/11/2026", previewBody.SmsContent);
        Assert.StartsWith("Thân mời Nguyễn Văn An đến dự lễ cưới của Minh & Lan vào 01/11/2026 lúc 10:00 " +
            "tại Nhà hàng Hoa Sen, 12 Đường Hoa, TP. Hồ Chí Minh. Rất mong được đón bạn.", previewBody.SmsContent);
        Assert.EndsWith($"Xác nhận tham dự: {previewBody.RsvpLink}", previewBody.SmsContent);
        Assert.Equal(1, previewBody.SmsContent.Split(previewBody.RsvpLink, StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("{{", previewBody.SmsContent);
        Assert.Equal("Nguyễn Văn An", previewBody.SmsTemplateValues!.GuestName);
        Assert.Equal("Nhà hàng Hoa Sen", previewBody.SmsTemplateValues.VenueName);
        Assert.Equal("UCS-2", previewBody.SmsEncoding);
        Assert.Equal(SmsSegmentCounter.Measure(previewBody.SmsContent).Units, previewBody.SmsUnits);
        Assert.Equal(SmsSegmentCounter.Measure(previewBody.SmsContent).Segments, previewBody.SmsSegments);
        Assert.DoesNotContain("/qr?", previewBody.SmsContent);
        Assert.Contains("/invite/", previewBody.RsvpLink);
        Assert.Contains("/qr?format=png", previewBody.QrLink);

        var designPath = $"/api/weddings/{wedding.Id}/invitation-design";
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await owner.PostAsync(path + "/test-send/" + guestId, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(designPath,
            new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Messaging")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync(designPath + "/publish", new PublishInvitationDesign(1, 0))).StatusCode);

        var idempotencyKey = Guid.NewGuid().ToString("N");
        using var send = new HttpRequestMessage(HttpMethod.Post, path + "/send")
        {
            Content = JsonContent.Create(new QueueInvitationBatch(null, groupId, ["EMAIL", "SMS"]))
        };
        send.Headers.Add("Idempotency-Key", idempotencyKey);
        var queued = await owner.SendAsync(send);
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        var batch = await queued.Content.ReadFromJsonAsync<InvitationSendBatchDto>();
        Assert.Equal(2, batch!.TotalCount);
        Assert.Equal(2, await db.InvitationSendJobs.CountAsync(x => x.BatchId == batch.Id));
        var queuedJobs = await db.InvitationSendJobs.Where(x => x.BatchId == batch.Id).ToListAsync();
        var smsJob = Assert.Single(queuedJobs, x => x.Channel == "SMS");
        var emailJob = Assert.Single(queuedJobs, x => x.Channel == "EMAIL");
        Assert.Equal("Thiệp mời — Minh & Lan mời Nguyễn Văn An", emailJob.Subject);
        // The queued SMS is rendered with the same verified values as the preview.
        Assert.Equal(previewBody.SmsContent, smsJob.Content);
        Assert.Null(smsJob.EmailHtmlContent);
        Assert.Null(smsJob.EmailPlainTextContent);
        Assert.DoesNotContain("/qr?", smsJob.Content);
        Assert.DoesNotContain("<", smsJob.Content);
        Assert.DoesNotContain("{{", emailJob.Content);
        Assert.DoesNotContain("QR", emailJob.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Thân gửi Nguyễn Văn An", WebUtility.HtmlDecode(emailJob.EmailHtmlContent));
        Assert.Contains("/invite/", emailJob.EmailHtmlContent);
        Assert.Contains("/qr?format=png", emailJob.EmailHtmlContent);
        // The email is the previewed one; only its link also says who it was sent to, so the invitation greets that person first.
        var invited = await db.Set<InviteMe.Domain.Guests.Guest>().Where(p => p.ReceptionInvitationId == guestId).Select(p => p.Id).SingleAsync();
        Assert.Equal(previewBody.EmailHtml.Replace($"{previewBody.RsvpLink}\"", $"{previewBody.RsvpLink}?for={invited}\""), emailJob.EmailHtmlContent);
        Assert.Contains($"{previewBody.RsvpLink}?for={invited}", emailJob.EmailHtmlContent);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
            var lease = Guid.NewGuid();
            var claimed = await store.ClaimDueAsync(lease, 10, default);
            Assert.Equal(2, claimed.Count);
            var emailDelivery = Assert.Single(claimed, x => x.Channel == "EMAIL");
            Assert.Equal(emailJob.EmailHtmlContent, emailDelivery.EmailHtmlContent);
            Assert.Equal(emailJob.EmailPlainTextContent, emailDelivery.EmailPlainTextContent);
            await store.MarkSentAsync(emailDelivery.JobId, lease, "provider-id", default);
            var smsDelivery = Assert.Single(claimed, x => x.Channel == "SMS");
            Assert.Equal(smsJob.Content, smsDelivery.Content);
            await store.MarkFailedAsync(smsDelivery.JobId, lease, "TEST_TEMPORARY_FAILURE", retry: false, default);
        }
        var partial = await owner.GetFromJsonAsync<InvitationSendBatchDto>(path + "/batches/" + batch.Id);
        Assert.Equal("PARTIAL_FAILED", partial!.Status);
        Assert.Equal(1, partial.SentCount);
        Assert.Equal(1, partial.FailedCount);
        var retried = await owner.PostAsync(path + "/batches/" + batch.Id + "/retry", null);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(1, (await retried.Content.ReadFromJsonAsync<Dictionary<string, int>>())!["retried"]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IInvitationMessagingStore>();
            var lease = Guid.NewGuid();
            var retriedJob = Assert.Single(await store.ClaimDueAsync(lease, 10, default));
            Assert.Equal(smsJob.Id, retriedJob.JobId);
            Assert.Equal("SMS", retriedJob.Channel);
            Assert.Equal(smsJob.Content, retriedJob.Content);
            await store.MarkSentAsync(retriedJob.JobId, lease, "provider-id-2", default);
        }
        var sent = await owner.GetFromJsonAsync<InvitationSendBatchDto>(path + "/batches/" + batch.Id);
        Assert.Equal("SENT", sent!.Status);

        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, path + "/send")
        {
            Content = JsonContent.Create(new QueueInvitationBatch(null, groupId, ["EMAIL", "SMS"]))
        };
        replayRequest.Headers.Add("Idempotency-Key", idempotencyKey);
        var replay = await owner.SendAsync(replayRequest);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal(batch.Id, (await replay.Content.ReadFromJsonAsync<InvitationSendBatchDto>())!.Id);
        Assert.Equal(2, await db.InvitationSendJobs.CountAsync(x => x.BatchId == batch.Id));

        var testSend = await owner.PostAsync(path + "/test-send/" + guestId, null);
        Assert.Equal(HttpStatusCode.Accepted, testSend.StatusCode);
        Assert.Equal("invitation-messaging@example.test", Assert.Single(sender.Messages).Recipient);
        Assert.Equal("EMAIL", sender.Messages[0].Channel);
        Assert.Contains("Thân gửi Nguyễn Văn An", WebUtility.HtmlDecode(sender.Messages[0].EmailHtmlContent));

        var extraRecipients = await PlanningTestData.Guests(db, wedding.Id, "PENDING",
            Enumerable.Range(1, 180).Select(index => $"Invitation guest {index}").ToArray());
        foreach (var extraGuest in extraRecipients)
        {
            extraGuest.Members.Single().Email = $"invitation-{extraGuest.Id:N}@example.test";
            extraGuest.Members.Single().Group = groupId;
            extraGuest.InvitationToken = Convert.ToHexString(global::System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        }
        await db.SaveChangesAsync();
        var allIds = extraRecipients.Select(guest => guest.Id).Prepend(guestId).ToArray();
        using var sendAll = new HttpRequestMessage(HttpMethod.Post, path + "/send")
        { Content = JsonContent.Create(new QueueInvitationBatch(allIds, null, ["EMAIL"])) };
        sendAll.Headers.Add("Idempotency-Key", "invitation-all-guests");
        var allResponse = await owner.SendAsync(sendAll);
        Assert.Equal(HttpStatusCode.Accepted, allResponse.StatusCode);
        var allBatch = (await allResponse.Content.ReadFromJsonAsync<InvitationSendBatchDto>())!;
        Assert.Equal(181, allBatch.TotalCount);
        Assert.Equal(181, await db.InvitationSendJobs.CountAsync(x => x.BatchId == allBatch.Id));
        using var sendWholeGroup = new HttpRequestMessage(HttpMethod.Post, path + "/send")
        { Content = JsonContent.Create(new QueueInvitationBatch(null, groupId, ["EMAIL"])) };
        sendWholeGroup.Headers.Add("Idempotency-Key", "invitation-whole-group");
        var wholeGroupResponse = await owner.SendAsync(sendWholeGroup);
        Assert.Equal(HttpStatusCode.Accepted, wholeGroupResponse.StatusCode);
        Assert.Equal(181, (await wholeGroupResponse.Content.ReadFromJsonAsync<InvitationSendBatchDto>())!.TotalCount);

        var smsBeforeEmailRegeneration = draft.SmsContent;
        ai.Text = System.Text.Json.JsonSerializer.Serialize(new
        {
            emailContent = "Chúng mình mong được gặp bạn trong ngày vui.",
            smsContent = "This field is ignored by the email-only generation request."
        });
        var emailRegenerated = await owner.PostAsJsonAsync(path + "/draft/generate", new GenerateInvitationDraft());
        Assert.Equal(HttpStatusCode.OK, emailRegenerated.StatusCode);
        var emailDraft = (await emailRegenerated.Content.ReadFromJsonAsync<InvitationDraftDto>())!;
        Assert.False(emailDraft.UsedFallback);
        Assert.Equal(smsBeforeEmailRegeneration, emailDraft.SmsContent);
        Assert.False(emailDraft.SmsUsedFallback);

        // Plain AI prose without fields is kept, cleaned of markup/URLs, and completed with every field plus one RSVP button.
        ai.SmsText = "<p>Rất mong được đón bạn trong ngày vui.</p> https://evil.example/x";
        var repairedSmsResponse = await owner.PostAsJsonAsync(path + "/draft/generate-sms",
            new GenerateInvitationSmsDraft(emailDraft.Version));
        Assert.Equal(HttpStatusCode.OK, repairedSmsResponse.StatusCode);
        var generatedSmsDraft = (await repairedSmsResponse.Content.ReadFromJsonAsync<InvitationDraftDto>())!;
        Assert.Equal("WEDDING_INVITATION_SMS", ai.LastRequest!.Purpose);
        Assert.Contains("Rất mong được đón bạn trong ngày vui", generatedSmsDraft.SmsContent);
        Assert.DoesNotContain("<p>", generatedSmsDraft.SmsContent);
        Assert.DoesNotContain("evil.example", generatedSmsDraft.SmsContent);
        foreach (var field in new[] { "{{GuestName}}", "{{CoupleNames}}", "{{EventDateTime}}", "{{VenueName}}", "{{VenueAddress}}" })
            Assert.Contains(field, generatedSmsDraft.SmsContent);
        Assert.EndsWith("{{RsvpButton: Xác nhận tham dự}}", generatedSmsDraft.SmsContent);
        Assert.False(generatedSmsDraft.SmsCopyWasShortened);
        Assert.False(generatedSmsDraft.SmsUsedFallback);

        // Prose that stays too long after the retry is rejected and the saved draft is kept.
        ai.SmsText = new string('x', 200);
        var invalidSmsResponse = await owner.PostAsJsonAsync(path + "/draft/generate-sms",
            new GenerateInvitationSmsDraft(generatedSmsDraft.Version));
        Assert.Equal(HttpStatusCode.BadGateway, invalidSmsResponse.StatusCode);
        var unchangedSms = (await owner.GetFromJsonAsync<InvitationDraftDto>(path + "/draft"))!;
        Assert.Equal(generatedSmsDraft.Version, unchangedSms.Version);
        Assert.Equal(generatedSmsDraft.SmsContent, unchangedSms.SmsContent);
        Assert.False(unchangedSms.SmsUsedFallback);

        ai.Text = "not valid JSON";
        var fallbackResponse = await owner.PostAsJsonAsync(path + "/draft/generate", new GenerateInvitationDraft());
        Assert.Equal(HttpStatusCode.OK, fallbackResponse.StatusCode);
        var fallback = (await fallbackResponse.Content.ReadFromJsonAsync<InvitationDraftDto>())!;
        Assert.True(fallback.UsedFallback);
        Assert.False(fallback.SmsUsedFallback);
        Assert.True(InvitationEmailRenderer.IsSafeGeneratedCopy(fallback.Content));
        Assert.True(InvitationMessageTemplate.IsSafeSmsCopy(fallback.SmsContent));

        var conflictRequest = new HttpRequestMessage(HttpMethod.Post, path + "/send")
        {
            Content = JsonContent.Create(new QueueInvitationBatch([guestId], null, ["EMAIL"]))
        };
        conflictRequest.Headers.Add("Idempotency-Key", idempotencyKey);
        using (conflictRequest)
            Assert.Equal(HttpStatusCode.Conflict, (await owner.SendAsync(conflictRequest)).StatusCode);

        // Bulk sending still enforces main's plan quotas, atomically across both channels.
        await PlanApiTests.UseBasicPlan(db, wedding.Id);
        var plan = await db.Set<Plan>().SingleAsync(x => x.Code == Plan.Basic);
        var smsUsed = await db.InvitationSendJobs.CountAsync(x => x.WeddingId == wedding.Id && x.Channel == "SMS");
        var limits = PlanLimits.Parse(plan.LimitsJson) with { SmsInvites = smsUsed };
        plan.Update(plan.Name, plan.Price, limits.ToJson(), plan.Status);
        await db.SaveChangesAsync();
        var jobsBeforeQuota = await db.InvitationSendJobs.CountAsync();
        var batchesBeforeQuota = await db.InvitationSendBatches.CountAsync();
        async Task<HttpResponseMessage> SendWithQuota(string key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path + "/send")
            { Content = JsonContent.Create(new QueueInvitationBatch([guestId], null, ["EMAIL", "SMS"])) };
            request.Headers.Add("Idempotency-Key", key);
            return await owner.SendAsync(request);
        }
        using var denied = await SendWithQuota("quota-atomic");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var problem = System.Text.Json.JsonDocument.Parse(await denied.Content.ReadAsStringAsync());
        Assert.Equal("PLAN_LIMIT_REACHED", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal("smsInvites", problem.RootElement.GetProperty("feature").GetString());
        Assert.Equal(jobsBeforeQuota, await db.InvitationSendJobs.CountAsync());
        Assert.Equal(batchesBeforeQuota, await db.InvitationSendBatches.CountAsync());

        plan.Update(plan.Name, plan.Price, (limits with { SmsInvites = smsUsed + 1 }).ToJson(), plan.Status);
        await db.SaveChangesAsync();
        using var allowed = await SendWithQuota("quota-atomic");
        Assert.Equal(HttpStatusCode.Accepted, allowed.StatusCode);
        var limitedBatch = (await allowed.Content.ReadFromJsonAsync<InvitationSendBatchDto>())!;
        Assert.Equal(2, limitedBatch.TotalCount);
        using var replayAtLimit = await SendWithQuota("quota-atomic");
        Assert.Equal(HttpStatusCode.Accepted, replayAtLimit.StatusCode);
        Assert.Equal(limitedBatch.Id, (await replayAtLimit.Content.ReadFromJsonAsync<InvitationSendBatchDto>())!.Id);
        using var overLimit = await SendWithQuota("quota-new-request");
        Assert.Equal(HttpStatusCode.Forbidden, overLimit.StatusCode);
        Assert.Equal(jobsBeforeQuota + 2, await db.InvitationSendJobs.CountAsync());

        var guestToArchive = await db.Set<ReceptionInvitation>().AsNoTracking().SingleAsync(x => x.Id == guestId);
        var archive = await owner.DeleteAsync(
            guestsPath + $"/guests/{guestId}?expectedVersion={guestToArchive.Version}");
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        var revokedGuestPreview = await owner.PostAsync(path + "/preview/" + guestId, null);
        Assert.Equal(HttpStatusCode.NotFound, revokedGuestPreview.StatusCode);
    });

    [PostgreSqlFact, Trait("Category", "PostgreSQL")]
    public Task SmsPreflightReportsMissingPhoneAndOverSixSegmentLimitAndGeneratesWithoutExistingDraft() => SchemaV2MigrationTests.InDatabase(async setup =>
    {
        await setup.Database.MigrateAsync();
        var ai = new InvitationAi
        {
            SmsText = System.Text.Json.JsonSerializer.Serialize(new
            {
                template = "Thân mời {{GuestName}} dự cưới {{CoupleNames}} vào {{EventDateTime}} tại {{VenueName}}. {{RsvpButton: Xác nhận}}"
            })
        };
        await using var baseFactory = ReceptionFixture.Api(setup);
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["InvitationMessaging:WorkerEnabled"] = "false",
                ["InvitationMessaging:PublicApiUrl"] = "https://api.inviteme.asia"
            }));
            builder.ConfigureTestServices(services =>
            {
                foreach (var registration in services.Where(x =>
                    x.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                    x.ImplementationType == typeof(InviteMe.Infrastructure.Notifications.InvitationDeliveryWorker)).ToArray())
                    services.Remove(registration);
                services.RemoveAll<IAiTextGenerator>();
                services.AddSingleton<IAiTextGenerator>(ai);
                services.RemoveAll<InvitationMessagingLinks>();
                services.AddSingleton(new InvitationMessagingLinks("http://localhost:3000", "https://api.inviteme.asia"));
            });
        });
        using var owner = await CoHostPermissionTests.SignIn(factory, "sms-preflight-owner");
        var wedding = await CoHostPermissionTests.CreateWedding(setup, owner, "sms-preflight");
        await using var db = await ReceptionFixture.ForWedding(setup, wedding.Id, openRsvp: false);
        var settings = WeddingSettings.Create(wedding.Id);
        settings.SetMainEvent(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.FromHours(7)), "Nhà hàng Hoa Sen", null);
        db.WeddingSettings.Add(settings);
        await db.SaveChangesAsync();

        var guestsPath = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/guest-planning";
        using var importRequest = new HttpRequestMessage(HttpMethod.Post, guestsPath + "/imports")
        {
            Content = JsonContent.Create(new PlanningImport([
                new PlanningRow(1, "Nguyễn Văn An", Phone: "0900123456", Email: "an@example.test"),
                new PlanningRow(2, "Trần Không Số", Email: "nophone@example.test")
            ]))
        };
        importRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var importResult = (await (await owner.SendCheckedImportAsync(importRequest)).Content.ReadFromJsonAsync<PlanningImportResult>())!;
        var withPhone = importResult.Items.Single(x => x.RowNumber == 1).GuestId;
        var withoutPhone = importResult.Items.Single(x => x.RowNumber == 2).GuestId;
        var path = $"/api/weddings/{wedding.Id}/receptions/{db.CurrentReceptionId}/invitation-messages";

        // Generating SMS when no draft exists yet (ExpectedVersion = 0) creates the initial draft.
        var generated = await owner.PostAsJsonAsync(path + "/draft/generate-sms", new GenerateInvitationSmsDraft(0));
        Assert.Equal(HttpStatusCode.OK, generated.StatusCode);
        var draft = (await generated.Content.ReadFromJsonAsync<InvitationDraftDto>())!;
        Assert.Equal(1, draft.Version);
        Assert.Contains("{{GuestName}}", draft.SmsContent);
        Assert.EndsWith("{{RsvpButton: Xác nhận}}", draft.SmsContent);

        var preflightResp = await owner.PostAsJsonAsync(path + "/sms-preflight",
            new PreviewInvitationSmsRecipients([withPhone, withoutPhone]));
        Assert.Equal(HttpStatusCode.OK, preflightResp.StatusCode);
        var preflight = (await preflightResp.Content.ReadFromJsonAsync<InvitationSmsPreflightDto>())!;
        Assert.Equal(2, preflight.RecipientCount);
        Assert.Equal(1, preflight.UnsendableCount);
        Assert.Equal(0, preflight.ShortenedCount);
        Assert.InRange(preflight.MaximumSegments, 1, 6);
        var missingPhoneIssue = Assert.Single(preflight.Issues);
        Assert.Equal((withoutPhone, "SMS_CONTACT_REQUIRED"), (missingPhoneIssue.GuestId, missingPhoneIssue.Code));

        // Saving a template whose rendered UCS-2 message exceeds 6 segments (402 UTF-16 units) is flagged by preflight and rejected on send.
        var oversizeTemplate = "Thân mời {{GuestName}} " + new string('ế', 340) + " {{RsvpButton: Xác nhận}}";
        var savedResp = await owner.PutAsJsonAsync(path + "/draft",
            new SaveInvitationDraft("Thiệp mời", draft.Content, draft.Version, oversizeTemplate));
        Assert.Equal(HttpStatusCode.OK, savedResp.StatusCode);

        var oversizePreflight = (await (await owner.PostAsJsonAsync(path + "/sms-preflight",
            new PreviewInvitationSmsRecipients([withPhone]))).Content.ReadFromJsonAsync<InvitationSmsPreflightDto>())!;
        Assert.True(oversizePreflight.MaximumSegments > 6);
        Assert.Equal(1, oversizePreflight.ShortenedCount);
        Assert.Equal(1, oversizePreflight.UnsendableCount);
        Assert.Equal("SMS_COPY_WILL_BE_SHORTENED", Assert.Single(oversizePreflight.Issues).Code);

        var designPath = $"/api/weddings/{wedding.Id}/invitation-design";
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync(designPath,
            new SaveInvitationDesign(0, PublicationLifecycleTests.Design("Preflight")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync(designPath + "/publish", new PublishInvitationDesign(1, 0))).StatusCode);
        using var sendTooLong = new HttpRequestMessage(HttpMethod.Post, path + "/send")
        {
            Content = JsonContent.Create(new QueueInvitationBatch([withPhone], null, ["SMS"]))
        };
        sendTooLong.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var sendResp = await owner.SendAsync(sendTooLong);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, sendResp.StatusCode);
        using var err = System.Text.Json.JsonDocument.Parse(await sendResp.Content.ReadAsStringAsync());
        Assert.Equal("SMS_CONTENT_TOO_LONG", err.RootElement.GetProperty("code").GetString());
    });

    private sealed class InvitationAi : IAiTextGenerator
    {
        public AiTextRequest? LastRequest { get; private set; }
        public string Text { get; set; } = """{"emailContent":"Chúng mình rất vui được mời bạn đến chung vui trong ngày đặc biệt này.","smsContent":"Chúng mình mong được đón bạn."}""";
        public string SmsText { get; set; } = "Trân trọng kính mời";
        public Task<AiTextResult> GenerateAsync(AiTextRequest request, CancellationToken ct)
        {
            LastRequest = request;
            return Task.FromResult(new AiTextResult(request.Purpose switch
            {
                "WEDDING_INVITATION_SMS" => SmsText,
                _ => Text
            }, "test-model"));
        }
    }
}

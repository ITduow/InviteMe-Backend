using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Features.Weddings.Receptions;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.Weddings;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace InviteMe.IntegrationTests;

public sealed class InvitationAiRateLimitApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task InvitationAiDraftGenerationIsRateLimitedPerUserAcrossEmailAndSmsEndpoints()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var cohostId = Guid.NewGuid();
        var store = new MemoryMessagingStore(weddingId);
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWeddingAccessReader>();
            services.RemoveAll<IInvitationMessagingStore>();
            services.RemoveAll<IAiTextGenerator>();
            services.RemoveAll<ReceptionExecutionContext>();
            services.AddSingleton<IWeddingAccessReader>(new Reader(weddingId, ownerId, cohostId));
            services.AddSingleton<IInvitationMessagingStore>(store);
            services.AddSingleton<IAiTextGenerator>(new StubAiGenerator());
            services.AddScoped(_ => new ReceptionExecutionContext(enabled: false));
        }));
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var root = $"/api/weddings/{weddingId}/invitation-messages";

        // 10 calls within the 1-minute window succeed across both Email and SMS generation endpoints.
        client.DefaultRequestHeaders.Authorization = Token(ownerId);
        var version = 0;
        for (var i = 0; i < 5; i++)
        {
            var emailRes = await client.PostAsJsonAsync(root + "/draft/generate", new GenerateInvitationDraft());
            Assert.Equal(HttpStatusCode.OK, emailRes.StatusCode);
            version = (await emailRes.Content.ReadFromJsonAsync<InvitationDraftDto>())!.Version;

            var smsRes = await client.PostAsJsonAsync(root + "/draft/generate-sms", new GenerateInvitationSmsDraft(version));
            Assert.Equal(HttpStatusCode.OK, smsRes.StatusCode);
            version = (await smsRes.Content.ReadFromJsonAsync<InvitationDraftDto>())!.Version;
        }

        // 11th call from the same user within the same minute is rejected with 429 on both Email and SMS endpoints.
        var blockedEmail = await client.PostAsJsonAsync(root + "/draft/generate", new GenerateInvitationDraft());
        Assert.Equal(HttpStatusCode.TooManyRequests, blockedEmail.StatusCode);

        var blockedSms = await client.PostAsJsonAsync(root + "/draft/generate-sms", new GenerateInvitationSmsDraft(version));
        Assert.Equal(HttpStatusCode.TooManyRequests, blockedSms.StatusCode);

        // A different authorized user (co-host) has an independent per-user bucket and is not blocked.
        client.DefaultRequestHeaders.Authorization = Token(cohostId);
        var cohostRes = await client.PostAsJsonAsync(root + "/draft/generate", new GenerateInvitationDraft());
        Assert.Equal(HttpStatusCode.OK, cohostRes.StatusCode);
    }

    private static AuthenticationHeaderValue Token(Guid id)
    {
        var token = new JwtSecurityToken("InviteMe.Tests", "InviteMe.Tests.Web",
            [new Claim("sub", id.ToString()), new Claim("role", "USER"), new Claim("session_stamp", ApiFactory.DefaultSessionStamp)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(new SymmetricSecurityKey(ApiFactory.SigningKey), SecurityAlgorithms.HmacSha256));
        return new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private sealed class Reader(Guid weddingId, Guid ownerId, Guid cohostId) : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid wedding, Guid user, CancellationToken ct) =>
            Task.FromResult<WeddingAccess?>(wedding == weddingId && (user == ownerId || user == cohostId)
                ? new(ownerId, user == cohostId, new HashSet<WeddingPermission> { WeddingPermission.INVITATION_SEND })
                : null);
    }

    private sealed class StubAiGenerator : IAiTextGenerator
    {
        public Task<AiTextResult> GenerateAsync(AiTextRequest request, CancellationToken ct)
        {
            var text = request.Purpose == "WEDDING_INVITATION_SMS"
                ? """{"template":"Thân mời {{GuestName}} đến dự lễ cưới của {{CoupleNames}} vào {{EventDateTime}} tại {{VenueName}}, {{VenueAddress}}. {{RsvpButton: Xác nhận tham dự}}"}"""
                : """{"emailContent":"Chúng mình rất vui được đón tiếp bạn trong ngày trọng đại."}""";
            return Task.FromResult(new AiTextResult(text, "gpt-5.4-nano", 10, 20));
        }
    }

    private sealed class MemoryMessagingStore(Guid weddingId) : IInvitationMessagingStore
    {
        private InvitationDraftDto? draft;
        public Task<InvitationDraftDto?> GetDraftAsync(Guid id, CancellationToken ct) => Task.FromResult(draft);
        public Task<InvitationDraftDto> SaveDraftAsync(Guid id, Guid actorId, SaveInvitationDraft input,
            bool usedFallback, bool smsUsedFallback, CancellationToken ct)
        {
            draft = new InvitationDraftDto(id, input.Subject, input.Content, (draft?.Version ?? 0) + 1,
                usedFallback, input.SmsContent ?? draft?.SmsContent ?? InvitationMessageTemplate.DefaultSms(), smsUsedFallback);
            return Task.FromResult(draft);
        }
        public Task<InvitationDraftDto> SaveSmsDraftAsync(Guid id, Guid actorId, int expectedVersion,
            string smsContent, bool smsUsedFallback, CancellationToken ct)
        {
            draft = new InvitationDraftDto(id, draft?.Subject ?? "Lời mời ngày vui",
                draft?.Content ?? InvitationMessageTemplate.Default(), (draft?.Version ?? 0) + 1,
                draft?.UsedFallback ?? false, smsContent, smsUsedFallback);
            return Task.FromResult(draft);
        }
        public Task<InvitationWeddingContext?> WeddingContextAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<InvitationWeddingContext?>(id == weddingId
                ? new("Minh & Linh", DateTimeOffset.UtcNow.AddMonths(2), "White Palace", "194 Hoàng Văn Thụ", "Asia/Ho_Chi_Minh", null, "Lễ cưới Minh & Linh")
                : null);
        public Task<InvitationRecipient?> FindRecipientAsync(Guid id, Guid guestId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<InvitationRecipient>> FindRecipientsAsync(Guid id, IReadOnlyList<Guid> guestIds, CancellationToken ct) => throw new NotImplementedException();
        public Task<InvitationBatchWriteResult> QueueAsync(Guid id, Guid actorId, string idempotencyKey, QueueInvitationBatch input, InvitationDraftDto d, string frontendUrl, string publicApiUrl, CancellationToken ct) => throw new NotImplementedException();
        public Task<InvitationSendBatchDto> BatchAsync(Guid id, Guid batchId, CancellationToken ct) => throw new NotImplementedException();
        public Task<int> RetryFailedAsync(Guid id, Guid batchId, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task RecordTestSendAsync(Guid id, Guid guestId, Guid actorId, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<InvitationOutboundMessage>> ClaimDueAsync(Guid leaseId, int limit, CancellationToken ct, bool smsEnabled = true, string? smsProviderName = null) => throw new NotImplementedException();
        public Task<bool> CanDispatchAsync(Guid jobId, Guid leaseId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkSentAsync(Guid jobId, Guid leaseId, string? providerMessageId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkAcceptedAsync(Guid jobId, Guid leaseId, string providerName, string providerMessageId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkSimulatedAsync(Guid jobId, Guid leaseId, string providerMessageId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkUnknownAsync(Guid jobId, Guid leaseId, string code, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkFailedAsync(Guid jobId, Guid leaseId, string code, bool retry, CancellationToken ct) => throw new NotImplementedException();
    }
}

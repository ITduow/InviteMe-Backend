using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.AI.ThankYouMessages;
using InviteMe.Application.Features.Billing;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Application.Features.Guests.Planning;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.AI;
using InviteMe.Domain.Weddings;

namespace InviteMe.UnitTests;

public sealed class ThankYouMessageTests
{
    [Fact]
    public void Content_requires_exact_supported_placeholders_and_plain_text()
    {
        Assert.True(ThankYouMessageContent.IsValid("Cảm ơn {{GuestName}}!", false));
        Assert.True(ThankYouMessageContent.IsValid("Cảm ơn {{GuestName}} vì {{GiftAmount}}!", true));
        Assert.False(ThankYouMessageContent.IsValid("Cảm ơn {{GuestName}} và {{GuestName}}", false));
        Assert.False(ThankYouMessageContent.IsValid("Cảm ơn {{GuestName}} {{GiftAmount}}", false));
        Assert.False(ThankYouMessageContent.IsValid("<script>{{GuestName}}</script>", false));
        Assert.False(ThankYouMessageContent.IsValid("{{GuestName}} {{Other}}", false));
    }

    [Fact]
    public void Render_uses_paid_gift_amount_only_when_template_contains_opt_in_token()
    {
        Assert.Equal("Cảm ơn Lan!", ThankYouMessageContent.Render("Cảm ơn {{GuestName}}!", ThankYouVoice.Plain("Lan"), null));
        Assert.Equal("Cảm ơn Lan vì 1.000.000đ!", ThankYouMessageContent.Render("Cảm ơn {{GuestName}} vì {{GiftAmount}}!", ThankYouVoice.Plain("Lan"), 1_000_000));
        Assert.Throws<ArgumentException>(() => ThankYouMessageContent.Render("Cảm ơn {{GuestName}} vì {{GiftAmount}}!", ThankYouVoice.Plain("Lan"), null));
    }

    [Fact]
    public void Send_job_claim_is_lease_guarded_and_retries_transient_failures()
    {
        var job = ThankYouSendJob.CreateForTemplate(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "EMAIL",
            "guest@example.test", "Cảm ơn", "Cảm ơn bạn", DateTimeOffset.UtcNow);
        var lease = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        Assert.True(job.Claim(lease, now, TimeSpan.FromMinutes(1)));
        Assert.False(job.MarkSent(Guid.NewGuid(), null, now));
        Assert.True(job.MarkFailed(lease, "SMTP_DELIVERY_FAILED", true, now));
        Assert.Equal(ThankYouSendJob.Pending, job.Status);
        Assert.True(job.Claim(lease, now.AddMinutes(1), TimeSpan.FromMinutes(1)));
        Assert.True(job.MarkSent(lease, "provider-id", now.AddMinutes(1)));
        Assert.Equal(ThankYouSendJob.Sent, job.Status);
    }

    [Fact]
    public async Task ListBatchesAsync_requires_owner_and_clamps_limit()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var store = new FakeThankYouMessageStore();
        var handler = CreateHandler(store, new FakeAiGenerator(), weddingId, ownerId, ownerId);

        var result = await handler.ListBatchesAsync(weddingId, 200, CancellationToken.None);
        Assert.Single(result);
        Assert.Equal(50, store.LastListLimit);

        await handler.ListBatchesAsync(weddingId, 0, CancellationToken.None);
        Assert.Equal(1, store.LastListLimit);

        var forbiddenHandler = CreateHandler(store, new FakeAiGenerator(), weddingId, ownerId, otherUserId);
        var ex = await Assert.ThrowsAsync<ApplicationProblemException>(() =>
            forbiddenHandler.ListBatchesAsync(weddingId, 20, CancellationToken.None));
        Assert.Equal("OWNER_ONLY", ex.Code);
    }

    [Fact]
    public async Task GenerateSmsAsync_forwards_trimmed_instructions_and_rejects_invalid_instructions()
    {
        var weddingId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var store = new FakeThankYouMessageStore();
        var ai = new FakeAiGenerator();
        var handler = CreateHandler(store, ai, weddingId, ownerId, ownerId);

        var generated = await handler.GenerateSmsAsync(
            weddingId,
            new GenerateThankYouSmsRequest(null, null, "  Ấm áp và ngắn gọn  "),
            CancellationToken.None);

        Assert.Equal("Ấm áp và ngắn gọn", ai.LastRequest?.AdditionalInstructions);
        Assert.Equal("THANK_YOU_SMS", ai.LastRequest?.Purpose);
        Assert.Contains("cảm ơn", generated.Content, StringComparison.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<ValidationException>(() =>
            handler.GenerateSmsAsync(weddingId, new GenerateThankYouSmsRequest(null, null, new string('a', 301)), CancellationToken.None));

        await Assert.ThrowsAsync<ValidationException>(() =>
            handler.GenerateSmsAsync(weddingId, new GenerateThankYouSmsRequest(null, null, "bad\u0001char"), CancellationToken.None));
    }

    private static ThankYouMessageHandler CreateHandler(FakeThankYouMessageStore store, FakeAiGenerator ai, Guid weddingId, Guid ownerId, Guid actorId) =>
        new(
            store,
            new FakeAccessReader(weddingId, ownerId),
            new FakeCurrentUser(actorId),
            new GuestLinkOptions("https://inviteme.test"),
            new FakeChannelSender(),
            ai,
            new FakeEntitlements(),
            new RequestValidation<EditThankYouMessage>([new EditThankYouMessageValidator()]));

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public string? Email => "owner@inviteme.test";
        public bool IsAdmin => false;
    }

    private sealed class FakeAccessReader(Guid weddingId, Guid ownerId) : IWeddingAccessReader
    {
        public Task<WeddingAccess?> FindAsync(Guid id, Guid userId, CancellationToken ct) =>
            Task.FromResult<WeddingAccess?>(id == weddingId
                ? new WeddingAccess(ownerId, true, new HashSet<WeddingPermission>())
                : null);
    }

    private sealed class FakeChannelSender : IInvitationChannelSender
    {
        public bool IsAvailable(string channel) => true;
        public string ProviderNameFor(string channel) => "FAKE";
        public Task<InvitationDeliveryReceipt> SendAsync(InvitationOutboundMessage message, CancellationToken ct) =>
            Task.FromResult(new InvitationDeliveryReceipt("id"));
    }

    private sealed class FakeEntitlements : IWeddingEntitlements
    {
        public Task<IReadOnlyList<PlanDto>> PlansAsync(CancellationToken ct) => throw new NotImplementedException();
        public Task<WeddingPlanDto> GetAsync(Guid weddingId, CancellationToken ct) => throw new NotImplementedException();
        public Task RequireQuotaAsync(Guid weddingId, PlanQuota quota, int requested, CancellationToken ct) => Task.CompletedTask;
        public Task RequireFeatureAsync(Guid weddingId, PlanFeature feature, CancellationToken ct) => Task.CompletedTask;
        public Task<PlanLimits> LimitsAsync(Guid weddingId, CancellationToken ct) => throw new NotImplementedException();
        public Task<bool> BrandingBadgeForSlugAsync(string slug, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> BrandingBadgeForGuestAsync(string invitationToken, CancellationToken ct) => Task.FromResult(false);
        public Task<bool?> PublicLinkOpenAsync(string slug, CancellationToken ct) => Task.FromResult<bool?>(true);
    }

    private sealed class FakeAiGenerator : IAiTextGenerator
    {
        public AiTextRequest? LastRequest { get; private set; }
        public Task<AiTextResult> GenerateAsync(AiTextRequest input, CancellationToken ct)
        {
            LastRequest = input;
            return Task.FromResult(new AiTextResult("Cảm ơn bạn đã chung vui cùng chúng mình!", "gpt-5-nano", 10, 12));
        }
    }

    private sealed class FakeThankYouMessageStore : IThankYouMessageStore
    {
        public int LastListLimit { get; private set; }
        public Task<IReadOnlyList<ThankYouSendBatchSummaryDto>> ListBatchesAsync(Guid weddingId, int limit, CancellationToken ct)
        {
            LastListLimit = limit;
            IReadOnlyList<ThankYouSendBatchSummaryDto> items =
            [
                new(Guid.NewGuid(), "SENT", ["EMAIL"], 12, 12, 0, 0, DateTimeOffset.UtcNow)
            ];
            return Task.FromResult(items);
        }
        public Task<PlanningGuestPage> RecipientsAsync(Guid weddingId, Guid? receptionId, PageRequest page, CancellationToken ct) => throw new NotImplementedException();
        public Task<Guid> LinkRecipientProfilesAsync(Guid weddingId, Guid actor, IReadOnlyList<Guid> guestIds, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<ThankYouGuestContext>> GuestsAsync(Guid weddingId, IReadOnlyList<Guid> guestIds, CancellationToken ct) => throw new NotImplementedException();
        public Task<ThankYouMessageDto> CreateAsync(ThankYouMessage message, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<ThankYouMessageDto>> ListAsync(Guid weddingId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ThankYouMessageDto> GetAsync(Guid weddingId, Guid messageId, CancellationToken ct) => throw new NotImplementedException();
        public Task<ThankYouMessageDto> EditAsync(Guid weddingId, Guid messageId, Guid actor, EditThankYouMessage input, CancellationToken ct) => throw new NotImplementedException();
        public Task<ThankYouMessageDto> ApproveAsync(Guid weddingId, Guid messageId, Guid actor, int expectedVersion, CancellationToken ct) => throw new NotImplementedException();
        public Task<ThankYouBatchQueued> QueueAsync(Guid weddingId, Guid actor, string key, IReadOnlyList<Guid> messageIds, IReadOnlyList<string> channels, Guid? receptionId, string frontendUrl, bool confirmReceptionsEnded, CancellationToken ct, bool allowSeparateDuplicates = false) => throw new NotImplementedException();
        public Task<ThankYouBatchQueued> QueueTemplateAsync(Guid weddingId, Guid actor, string key, Guid templateId, IReadOnlyList<Guid> guestIds, IReadOnlyList<string> channels, Guid? receptionId, string frontendUrl, string? smsContent, bool confirmReceptionsEnded, CancellationToken ct, bool allowSeparateDuplicates = false) => throw new NotImplementedException();
        public Task<IReadOnlyList<ThankYouSmsPreviewItem>> PreviewSmsAsync(Guid weddingId, IReadOnlyList<Guid> guestIds, Guid? receptionId, string frontendUrl, string? smsContent, CancellationToken ct) => throw new NotImplementedException();
        public Task<ThankYouSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct) => throw new NotImplementedException();
        public Task<int> RetryAsync(Guid weddingId, Guid batchId, Guid actor, CancellationToken ct) => throw new NotImplementedException();
        public Task<ThankYouPublicLetterDto?> PublicLetterAsync(string token, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<ThankYouDeliveryMessage>> ClaimDueAsync(Guid leaseId, int limit, string frontendUrl, CancellationToken ct, bool smsEnabled = true, string? smsProviderName = null) => throw new NotImplementedException();
        public Task<bool> CanDispatchAsync(Guid jobId, Guid leaseId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkSentAsync(Guid jobId, Guid leaseId, string? providerId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkAcceptedAsync(Guid jobId, Guid leaseId, string providerName, string providerId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkSimulatedAsync(Guid jobId, Guid leaseId, string providerId, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkUnknownAsync(Guid jobId, Guid leaseId, string code, CancellationToken ct) => throw new NotImplementedException();
        public Task MarkFailedAsync(Guid jobId, Guid leaseId, string code, bool retry, CancellationToken ct) => throw new NotImplementedException();
        public Task RecordAiSmsRunAsync(Guid weddingId, Guid actor, CancellationToken ct) => Task.CompletedTask;
    }
}

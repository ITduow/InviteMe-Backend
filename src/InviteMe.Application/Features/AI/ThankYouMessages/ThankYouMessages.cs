using FluentValidation;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Features.Invitations.Messaging;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Application.Features.Guests.Access;
using InviteMe.Domain.AI;
using InviteMe.Application.Ports.AI;

namespace InviteMe.Application.Features.AI.ThankYouMessages;

public sealed record EditThankYouMessage(string Content, int ExpectedVersion, bool IncludeGiftAmount = false);
public sealed record ApproveThankYouMessage(int ExpectedVersion);
public sealed record LinkThankYouRecipientGuests(IReadOnlyList<Guid> GuestIds);
public sealed record QueueThankYouMessages(IReadOnlyList<Guid> MessageIds, IReadOnlyList<string> Channels,
    Guid? ReceptionId = null, bool ConfirmReceptionsEnded = false, bool AllowSeparateDuplicates = false);
public sealed record QueueThankYouTemplateMessages(Guid TemplateId, IReadOnlyList<Guid> GuestIds, IReadOnlyList<string> Channels,
    string? SmsContent = null, Guid? ReceptionId = null, bool ConfirmReceptionsEnded = false, bool AllowSeparateDuplicates = false);
public sealed record ThankYouSmsPreviewRequest(IReadOnlyList<Guid> GuestIds, string? SmsContent, Guid? ReceptionId = null);
public sealed record ThankYouSmsPreviewItem(Guid GuestId, string GuestName, string Content, string Encoding, int Units, int Segments, bool HasPhone);
public sealed record ThankYouSmsGenerated(string Content);
public sealed record GenerateThankYouSmsRequest(IReadOnlyList<Guid>? GuestIds, Guid? ReceptionId = null, string? AdditionalInstructions = null);

public static class ThankYouSmsText
{
    public const string Default = "Cảm ơn {{GuestPronoun}} đã dành tình cảm cho {{CouplePronoun}}!";
    public static string Validate(string? content)
    {
        var text = content is null ? Default : content.Trim();
        var plain = ThankYouPronouns.Strip(text);
        if (string.IsNullOrWhiteSpace(text) || plain.Length > 500 || text.Any(c => char.IsControl(c) && c is not '\n' and not '\r') ||
            text.Contains("http", StringComparison.OrdinalIgnoreCase) || text.Contains("www.", StringComparison.OrdinalIgnoreCase) || plain.IndexOfAny(['{', '}', '<', '>']) >= 0)
            throw new ValidationException([new("SmsContent", "Enter a short plain-text thank-you without links or placeholders.")]);
        return text;
    }
    public static string Render(string text, ThankYouVoice voice, string weddingTitle) =>
        $"{voice.Name} thân mến, {ThankYouPronouns.FillForVoice(text, voice, new Dictionary<string, string>())}\n— {(string.IsNullOrWhiteSpace(weddingTitle) ? "Đám cưới" : weddingTitle.Trim())}";
}
public sealed record ThankYouGuestContext(Guid Id, string Name, string? Email, string? Phone, string? Group, string Side,
    string Attendance, int PartySize, string? PublicWish, long? PaidGiftAmount);
public sealed record ThankYouMessageDto(Guid Id, Guid WeddingId, Guid GuestId, string GuestName, string Tone, string Content,
    bool IncludesGiftAmount, long? GiftAmount, string Status, string Model, bool UsedFallback, int Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? ApprovedAt);
public sealed record ThankYouPublicLetterDto(string GuestName, string WeddingTitle, string Content, DateTimeOffset SentAt);
public sealed record ThankYouSendJobDto(Guid Id, Guid? MessageId, Guid? TemplateId, Guid GuestId, string Channel, string Recipient, string Status,
    int AttemptCount, DateTimeOffset? SentAt, string? ErrorCode, DateTimeOffset? ProviderAcceptedAt = null,
    DateTimeOffset? DeliveredAt = null);
public sealed record ThankYouSendBatchDto(Guid Id, string Status, int TotalCount, int SentCount, int FailedCount,
    int PendingCount, DateTimeOffset CreatedAt, IReadOnlyList<ThankYouSendJobDto> Jobs,
    int AcceptedCount = 0, int DeliveredCount = 0, int UnknownCount = 0, int SimulatedCount = 0,
    Guid? ReceptionId = null, string? ReceptionTypeSnapshot = null);
public sealed record ThankYouSendBatchSummaryDto(Guid Id, string Status, IReadOnlyList<string> Channels, int TotalCount, int SentCount,
    int FailedCount, int PendingCount, DateTimeOffset CreatedAt,
    int AcceptedCount = 0, int DeliveredCount = 0, int UnknownCount = 0, int SimulatedCount = 0,
    Guid? ReceptionId = null, string? ReceptionTypeSnapshot = null);
public sealed record ThankYouBatchQueued(Guid Id, bool Replayed);
public sealed record ThankYouDeliveryMessage(Guid JobId, Guid WeddingId, Guid? MessageId, Guid? TemplateId, Guid GuestId, string Channel,
    string Recipient, string Content, string Subject, string PublicLink);

public interface IThankYouMessageStore
{
    Task<InviteMe.Application.Features.Guests.Planning.PlanningGuestPage> RecipientsAsync(Guid weddingId, Guid? receptionId, PageRequest page, CancellationToken ct);
    Task<Guid> LinkRecipientProfilesAsync(Guid weddingId, Guid actor, IReadOnlyList<Guid> guestIds, CancellationToken ct);
    Task<IReadOnlyList<ThankYouGuestContext>> GuestsAsync(Guid weddingId, IReadOnlyList<Guid> guestIds, CancellationToken ct);
    Task<ThankYouMessageDto> CreateAsync(ThankYouMessage message, CancellationToken ct);
    Task<IReadOnlyList<ThankYouMessageDto>> ListAsync(Guid weddingId, CancellationToken ct);
    Task<ThankYouMessageDto> GetAsync(Guid weddingId, Guid messageId, CancellationToken ct);
    Task<ThankYouMessageDto> EditAsync(Guid weddingId, Guid messageId, Guid actor, EditThankYouMessage input, CancellationToken ct);
    Task<ThankYouMessageDto> ApproveAsync(Guid weddingId, Guid messageId, Guid actor, int expectedVersion, CancellationToken ct);
    Task<ThankYouBatchQueued> QueueAsync(Guid weddingId, Guid actor, string key, IReadOnlyList<Guid> messageIds,
        IReadOnlyList<string> channels, Guid? receptionId, string frontendUrl, bool confirmReceptionsEnded, CancellationToken ct,
        bool allowSeparateDuplicates = false);
    Task<ThankYouBatchQueued> QueueTemplateAsync(Guid weddingId, Guid actor, string key, Guid templateId,
        IReadOnlyList<Guid> guestIds, IReadOnlyList<string> channels, Guid? receptionId, string frontendUrl,
        string? smsContent, bool confirmReceptionsEnded, CancellationToken ct, bool allowSeparateDuplicates = false);
    Task<IReadOnlyList<ThankYouSmsPreviewItem>> PreviewSmsAsync(Guid weddingId, IReadOnlyList<Guid> guestIds, Guid? receptionId, string frontendUrl, string? smsContent, CancellationToken ct);
    Task<IReadOnlyList<ThankYouSendBatchSummaryDto>> ListBatchesAsync(Guid weddingId, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ThankYouSendBatchSummaryDto>>([]);
    Task<ThankYouSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct);
    Task<int> RetryAsync(Guid weddingId, Guid batchId, Guid actor, CancellationToken ct);
    Task<ThankYouPublicLetterDto?> PublicLetterAsync(string token, CancellationToken ct);
    Task<IReadOnlyList<ThankYouDeliveryMessage>> ClaimDueAsync(Guid leaseId, int limit, string frontendUrl, CancellationToken ct,
        bool smsEnabled = true, string? smsProviderName = null);
    Task<bool> CanDispatchAsync(Guid jobId, Guid leaseId, CancellationToken ct);
    Task MarkSentAsync(Guid jobId, Guid leaseId, string? providerId, CancellationToken ct);
    Task MarkAcceptedAsync(Guid jobId, Guid leaseId, string providerName, string providerId, CancellationToken ct);
    Task MarkSimulatedAsync(Guid jobId, Guid leaseId, string providerId, CancellationToken ct);
    Task MarkUnknownAsync(Guid jobId, Guid leaseId, string code, CancellationToken ct);
    Task MarkFailedAsync(Guid jobId, Guid leaseId, string code, bool retry, CancellationToken ct);
    Task RecordAiSmsRunAsync(Guid weddingId, Guid actor, CancellationToken ct);
}

public sealed class EditThankYouMessageValidator : AbstractValidator<EditThankYouMessage>
{
    public EditThankYouMessageValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThan(0);
        RuleFor(x => x.Content).Must((request, content) => ThankYouMessageContent.IsValid(content, request.IncludeGiftAmount))
            .WithMessage("Use plain text up to 3,000 characters with exactly {{GuestName}} and, when opted in, {{GiftAmount}}.");
    }
}

public sealed class ThankYouMessageHandler(IThankYouMessageStore store, IWeddingAccessReader access,
    ICurrentUser current, GuestLinkOptions links, IInvitationChannelSender sender, IAiTextGenerator ai,
    InviteMe.Application.Features.Billing.IWeddingEntitlements plans,
    RequestValidation<EditThankYouMessage> editValidation)
{
    private async Task<Guid> Owner(Guid weddingId, CancellationToken ct)
    {
        var actor = current.UserId ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "SESSION_REQUIRED", "Sign in first.");
        var scope = await access.FindAsync(weddingId, actor, ct);
        if (scope is null || scope.OwnerId != actor)
            throw new ApplicationProblemException(ProblemKind.Forbidden, "OWNER_ONLY", "Only the wedding owner can manage thank-you messages.");
        return actor;
    }

    public async Task<InviteMe.Application.Features.Guests.Planning.PlanningGuestPage> RecipientsAsync(Guid weddingId, Guid? receptionId, PageRequest page, CancellationToken ct)
    {
        await Owner(weddingId, ct);
        if (page.Page < 1 || page.PageSize is < 1 or > 100) throw new ValidationException("Choose a valid recipient page.");
        return await store.RecipientsAsync(weddingId, receptionId, page, ct);
    }
    public async Task<Guid> LinkRecipientProfilesAsync(Guid weddingId, LinkThankYouRecipientGuests input, CancellationToken ct)
    {
        var actor = await Owner(weddingId, ct);
        if (input.GuestIds is not { Count: >= 2 and <= 25 } || input.GuestIds.Any(x => x == Guid.Empty) ||
            input.GuestIds.Distinct().Count() != input.GuestIds.Count)
            throw new ValidationException([new("GuestIds", "Select 2–25 unique guest profiles to link.")]);
        return await store.LinkRecipientProfilesAsync(weddingId, actor, input.GuestIds, ct);
    }

    public async Task<IReadOnlyList<ThankYouMessageDto>> ListAsync(Guid weddingId, CancellationToken ct)
    { await Owner(weddingId, ct); return await store.ListAsync(weddingId, ct); }
    public async Task<ThankYouMessageDto> GetAsync(Guid weddingId, Guid id, CancellationToken ct)
    { await Owner(weddingId, ct); return await store.GetAsync(weddingId, id, ct); }
    public async Task<ThankYouMessageDto> EditAsync(Guid weddingId, Guid id, EditThankYouMessage input, CancellationToken ct)
    { var actor = await Owner(weddingId, ct); await editValidation.ValidateAsync(input, ct); return await store.EditAsync(weddingId, id, actor, input, ct); }
    public async Task<ThankYouMessageDto> ApproveAsync(Guid weddingId, Guid id, ApproveThankYouMessage input, CancellationToken ct)
    { var actor = await Owner(weddingId, ct); return await store.ApproveAsync(weddingId, id, actor, input.ExpectedVersion, ct); }
    public async Task<ThankYouBatchQueued> SendAsync(Guid weddingId, string? idempotencyKey, QueueThankYouMessages input, CancellationToken ct)
    {
        var actor = await Owner(weddingId, ct);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw new ValidationException([new("Idempotency-Key", "Idempotency-Key (1–100 characters) is required.")]);
        if (input.MessageIds is not { Count: > 0 and <= 180 } || input.MessageIds.Distinct().Count() != input.MessageIds.Count)
            throw new ValidationException([new("MessageIds", "Select 1–180 unique approved messages.")]);
        var channels = input.Channels.Select(x => x.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (channels.Length == 0 || channels.Any(x => x is not ("EMAIL" or "SMS")))
            throw new ValidationException([new("Channels", "Choose EMAIL and/or SMS.")]);
        foreach (var channel in channels)
            if (!sender.IsAvailable(channel)) throw new ApplicationProblemException(ProblemKind.Unavailable, "THANK_YOU_CHANNEL_NOT_CONFIGURED", $"{channel} delivery is not configured.");
        if (!Uri.TryCreate(links.FrontendUrl, UriKind.Absolute, out var frontend) || frontend.Scheme is not ("http" or "https"))
            throw new ApplicationProblemException(ProblemKind.Unavailable, "THANK_YOU_LINKS_NOT_CONFIGURED", "Frontend URL is not configured.");
        return await store.QueueAsync(weddingId, actor, idempotencyKey.Trim(), input.MessageIds, channels, input.ReceptionId,
            frontend.ToString().TrimEnd('/'), input.ConfirmReceptionsEnded, ct, input.AllowSeparateDuplicates);
    }
    public async Task<ThankYouBatchQueued> SendTemplateAsync(Guid weddingId, string? idempotencyKey,
        QueueThankYouTemplateMessages input, CancellationToken ct)
    {
        var actor = await Owner(weddingId, ct);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw new ValidationException([new("Idempotency-Key", "Idempotency-Key (1–100 characters) is required.")]);
        if (input.TemplateId == Guid.Empty)
            throw new ValidationException([new("TemplateId", "Select a thank-you template.")]);
        if (input.GuestIds is not { Count: > 0 } || input.GuestIds.Count > MessageRecipientLimits.Maximum ||
            input.GuestIds.Any(id => id == Guid.Empty) || input.GuestIds.Distinct().Count() != input.GuestIds.Count)
            throw new ValidationException([new("GuestIds", $"Select 1–{MessageRecipientLimits.Maximum} unique guests.")]);
        var channels = input.Channels.Select(x => x.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (channels.Length == 0 || channels.Any(x => x is not ("EMAIL" or "SMS")))
            throw new ValidationException([new("Channels", "Choose EMAIL and/or SMS.")]);
        foreach (var channel in channels)
            if (!sender.IsAvailable(channel)) throw new ApplicationProblemException(ProblemKind.Unavailable, "THANK_YOU_CHANNEL_NOT_CONFIGURED", $"{channel} delivery is not configured.");
        if ((!Uri.TryCreate(links.FrontendUrl, UriKind.Absolute, out var frontend) || frontend.Scheme is not ("http" or "https")) && channels.Contains("EMAIL"))
            throw new ApplicationProblemException(ProblemKind.Unavailable, "THANK_YOU_LINKS_NOT_CONFIGURED", "Frontend URL is not configured.");
        return await store.QueueTemplateAsync(weddingId, actor, idempotencyKey.Trim(), input.TemplateId, input.GuestIds,
            channels, input.ReceptionId, frontend?.ToString().TrimEnd('/') ?? "", input.SmsContent,
            input.ConfirmReceptionsEnded, ct, input.AllowSeparateDuplicates);
    }
    public async Task<IReadOnlyList<ThankYouSmsPreviewItem>> PreviewSmsAsync(Guid weddingId, ThankYouSmsPreviewRequest input, CancellationToken ct)
    {
        await Owner(weddingId, ct);
        if (input.GuestIds is not { Count: > 0 } || input.GuestIds.Count > MessageRecipientLimits.Maximum || input.GuestIds.Any(x => x == Guid.Empty) || input.GuestIds.Distinct().Count() != input.GuestIds.Count)
            throw new ValidationException([new("GuestIds", "Select valid unique guests.")]);
        return await store.PreviewSmsAsync(weddingId, input.GuestIds, input.ReceptionId, "", input.SmsContent, ct);
    }
    public async Task<ThankYouSmsGenerated> GenerateSmsAsync(Guid weddingId, GenerateThankYouSmsRequest input, CancellationToken ct)
    {
        var actor = await Owner(weddingId, ct);
        var instructions = input.AdditionalInstructions?.Trim();
        if (instructions is not null && (instructions.Length > 300 || instructions.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
            throw new ValidationException([new("AdditionalInstructions", "Additional instructions must be plain text of at most 300 characters.")]);
        await plans.RequireQuotaAsync(weddingId, InviteMe.Application.Features.Billing.PlanQuota.AiThankYouRuns, 1, ct);
        var limit = 150;
        if (input.GuestIds is { Count: > 0 })
        {
            var examples = await PreviewSmsAsync(weddingId, new(input.GuestIds, "x", input.ReceptionId), ct);
            limit = Math.Min(limit, examples.Min(x => 201 - x.Content.Length + 1));
            if (limit < 10) throw new ApplicationProblemException(ProblemKind.BusinessRule, "THANK_YOU_SMS_TOO_LONG", "Recipient details leave too little space for a message.");
        }
        var generated = await ai.GenerateAsync(new("WARM", "vi", string.IsNullOrEmpty(instructions) ? null : instructions, "THANK_YOU_SMS", limit.ToString(global::System.Globalization.CultureInfo.InvariantCulture)), ct);
        var text = ThankYouSmsText.Validate(generated.Text);
        if (text.Length > limit) throw new ApplicationProblemException(ProblemKind.BadGateway, "AI_SMS_COPY_INVALID", "AI suggestion is too long; please try again.");
        text = ThankYouPronouns.FromFixedWords(text);
        if (input.GuestIds is { Count: > 0 } &&
            (await PreviewSmsAsync(weddingId, new(input.GuestIds, text, input.ReceptionId), ct)).Any(x => x.Segments > 3))
            throw new ApplicationProblemException(ProblemKind.BadGateway, "AI_SMS_COPY_INVALID", "AI suggestion exceeds the SMS limit for a selected guest.");
        await store.RecordAiSmsRunAsync(weddingId, actor, ct);
        return new(text);
    }
    public async Task<IReadOnlyList<ThankYouSendBatchSummaryDto>> ListBatchesAsync(Guid weddingId, int limit, CancellationToken ct)
    {
        await Owner(weddingId, ct);
        return await store.ListBatchesAsync(weddingId, Math.Clamp(limit, 1, 50), ct);
    }
    public async Task<ThankYouSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct)
    { await Owner(weddingId, ct); return await store.BatchAsync(weddingId, batchId, ct); }
    public async Task<int> RetryAsync(Guid weddingId, Guid batchId, CancellationToken ct)
    { var actor = await Owner(weddingId, ct); return await store.RetryAsync(weddingId, batchId, actor, ct); }
    public Task<ThankYouPublicLetterDto?> PublicAsync(string token, CancellationToken ct) => store.PublicLetterAsync(token, ct);

}

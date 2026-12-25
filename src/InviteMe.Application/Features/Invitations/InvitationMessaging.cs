using FluentValidation;
using System.Text.Json;
using System.Text;
using System.Globalization;
using InviteMe.Application.Common.Behaviors;
using InviteMe.Application.Common.Errors;
using InviteMe.Application.Common.Models;
using InviteMe.Application.Ports.AI;
using InviteMe.Application.Ports.Authentication;
using InviteMe.Application.Ports.Authorization;
using InviteMe.Domain.AI;
using InviteMe.Domain.Guests;
using InviteMe.Domain.Weddings;
using Regex = global::System.Text.RegularExpressions.Regex;

namespace InviteMe.Application.Features.Invitations.Messaging;

// Tone is accepted only for older clients; generation no longer uses it.
public sealed record GenerateInvitationDraft(string? AdditionalInstructions = null, string? Tone = null);
public sealed record GenerateInvitationSmsDraft(int ExpectedVersion, string? AdditionalInstructions = null, IReadOnlyList<Guid>? GuestIds = null);
// Tone remains optional for rolling compatibility with clients that still send it.
public sealed record SaveInvitationDraft(string Subject, string Content, int ExpectedVersion, string? SmsContent = null, string? Tone = null);
public sealed record InvitationDraftDto(Guid WeddingId, string Subject, string Content, int Version, bool UsedFallback,
    string SmsContent, bool SmsUsedFallback, bool SmsCopyWasShortened = false, int SmsCopyLimit = 402);
public sealed record InvitationPreviewDto(Guid GuestId, string RecipientName, string Subject, string Content, string SmsContent,
    string RsvpLink, string QrLink, string EmailHtml, string EmailPlainText, string? WeddingImageUrl,
    string? SmsEncoding = null, int SmsUnits = 0, int SmsSegments = 0, bool SmsCopyWasShortened = false,
    InvitationSmsTemplateValues? SmsTemplateValues = null);
public sealed record InvitationSmsTemplateValues(string GuestName, string CoupleNames, string WeddingTitle,
    string? ReceptionName, string? EventDateTime, string? VenueName, string? VenueAddress);
public sealed record PreviewInvitationSmsRecipients(IReadOnlyList<Guid> GuestIds);
public sealed record InvitationSmsFitIssue(Guid GuestId, string RecipientName, string Code);
public sealed record InvitationSmsPreflightDto(int RecipientCount, int RecommendedCopyLimit, int MaximumSegments, int ShortenedCount,
    int UnsendableCount, IReadOnlyList<InvitationSmsFitIssue> Issues, int AdditionalIssueCount);
public sealed record InvitationTestSendDto(Guid GuestId);
public sealed record QueueInvitationBatch(IReadOnlyList<Guid>? GuestIds, InviteMe.Domain.Guests.GuestGroupKind? Group, IReadOnlyList<string> Channels,
    string? Subject = null, string? Content = null, string? SmsContent = null);
public sealed record InvitationSendJobDto(Guid Id, Guid GuestId, string Channel, string Recipient, string Status,
    int AttemptCount, DateTimeOffset? SentAt, string? ErrorCode, DateTimeOffset? ProviderAcceptedAt = null,
    DateTimeOffset? DeliveredAt = null);
public sealed record InvitationSendBatchDto(Guid Id, string Status, int TotalCount, int SentCount, int FailedCount,
    int PendingCount, DateTimeOffset CreatedAt, IReadOnlyList<InvitationSendJobDto> Jobs,
    int AcceptedCount = 0, int DeliveredCount = 0, int UnknownCount = 0, int SimulatedCount = 0);
public sealed record InvitationSendBatchSummaryDto(Guid Id, string Status, string Channels, int TotalCount, int SentCount,
    int FailedCount, int PendingCount, DateTimeOffset CreatedAt,
    int AcceptedCount = 0, int DeliveredCount = 0, int UnknownCount = 0, int SimulatedCount = 0);

public sealed record InvitationRecipient(Guid Id, string RecipientName, string? Email, string? Phone, string? Token,
    string CoupleNames = "", GuestGroupKind? Group = null, IReadOnlyList<GuestGroupKind>? MemberGroups = null)
{
    /// <summary>How the invitation speaks to this recipient (honorific and what the couple call themselves).</summary>
    public ThankYouVoice Voice { get; init; } = ThankYouVoice.Plain(RecipientName);
    public bool VisibleTo(IReadOnlySet<GuestGroupKind> groups) =>
        MemberGroups is { Count: > 0 } ? MemberGroups.All(groups.Contains) : Group.HasValue && groups.Contains(Group.Value);
}
public sealed record InvitationBatchWriteResult(Guid BatchId, bool Replayed);
public sealed record InvitationMessagingLinks(string FrontendUrl, string PublicApiUrl);
public sealed record InvitationEmailPreview(string Html, string PlainText, string? ImageUrl);
public sealed record InvitationOutboundMessage(Guid JobId, Guid WeddingId, string Channel, string Recipient,
    string Subject, string Content, string RsvpLink, string QrLink, string Purpose = "INVITATION", string? PublicLink = null,
    string? EmailHtmlContent = null, string? EmailPlainTextContent = null);
public sealed record InvitationDeliveryReceipt(string? ProviderMessageId, string ProviderName = "SMTP", string Status = "SENT");
public sealed record InvitationDeliveryFailure(string Code, bool Transient, bool OutcomeUnknown = false);

public interface IInvitationChannelSender
{
    bool IsAvailable(string channel);
    string ProviderNameFor(string channel);
    Task<InvitationDeliveryReceipt> SendAsync(InvitationOutboundMessage message, CancellationToken ct);
}

public interface IInvitationMessagingStore
{
    Task<InvitationDraftDto?> GetDraftAsync(Guid weddingId, CancellationToken ct);
    Task<InvitationDraftDto> SaveDraftAsync(Guid weddingId, Guid actorId, SaveInvitationDraft input,
        bool usedFallback, bool smsUsedFallback, CancellationToken ct);
    Task<InvitationDraftDto> SaveSmsDraftAsync(Guid weddingId, Guid actorId, int expectedVersion,
        string smsContent, bool smsUsedFallback, CancellationToken ct);
    Task<InvitationWeddingContext?> WeddingContextAsync(Guid weddingId, CancellationToken ct);
    Task<InvitationRecipient?> FindRecipientAsync(Guid weddingId, Guid guestId, CancellationToken ct);
    Task<IReadOnlyList<InvitationRecipient>> FindRecipientsAsync(Guid weddingId, IReadOnlyList<Guid> guestIds, CancellationToken ct);
        Task<InvitationBatchWriteResult> QueueAsync(Guid weddingId, Guid actorId, string idempotencyKey,
        QueueInvitationBatch input, InvitationDraftDto draft, string frontendUrl, string publicApiUrl, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null) => QueueAsync(weddingId, actorId, idempotencyKey, input, draft, frontendUrl, publicApiUrl, ct);
    Task<InvitationBatchWriteResult> QueueAsync(Guid weddingId, Guid actorId, string idempotencyKey,
        QueueInvitationBatch input, InvitationDraftDto draft, string frontendUrl, string publicApiUrl, CancellationToken ct);
    Task<InvitationSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct);
    Task<InvitationSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope) => BatchAsync(weddingId, batchId, ct);
    Task<IReadOnlyList<InvitationSendBatchSummaryDto>> ListBatchesAsync(Guid weddingId, int limit, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope = null) => Task.FromResult<IReadOnlyList<InvitationSendBatchSummaryDto>>([]);
    Task<int> RetryFailedAsync(Guid weddingId, Guid batchId, Guid actorId, CancellationToken ct);
    Task<int> RetryFailedAsync(Guid weddingId, Guid batchId, Guid actorId, CancellationToken ct,
        IReadOnlySet<GuestGroupKind>? groupScope) => RetryFailedAsync(weddingId, batchId, actorId, ct);
    Task RecordTestSendAsync(Guid weddingId, Guid guestId, Guid actorId, CancellationToken ct);
    Task<IReadOnlyList<InvitationOutboundMessage>> ClaimDueAsync(Guid leaseId, int limit, CancellationToken ct,
        bool smsEnabled = true, string? smsProviderName = null);
    Task<bool> CanDispatchAsync(Guid jobId, Guid leaseId, CancellationToken ct);
    Task MarkSentAsync(Guid jobId, Guid leaseId, string? providerMessageId, CancellationToken ct);
    Task MarkAcceptedAsync(Guid jobId, Guid leaseId, string providerName, string providerMessageId, CancellationToken ct);
    Task MarkSimulatedAsync(Guid jobId, Guid leaseId, string providerMessageId, CancellationToken ct);
    Task MarkUnknownAsync(Guid jobId, Guid leaseId, string code, CancellationToken ct);
    Task MarkFailedAsync(Guid jobId, Guid leaseId, string code, bool retry, CancellationToken ct);
}

public sealed class GenerateInvitationDraftValidator : AbstractValidator<GenerateInvitationDraft>
{
    public GenerateInvitationDraftValidator()
    {
        RuleFor(x => x.AdditionalInstructions).MaximumLength(500);
    }
}

public sealed class GenerateInvitationSmsDraftValidator : AbstractValidator<GenerateInvitationSmsDraft>
{
    public GenerateInvitationSmsDraftValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThanOrEqualTo(0);
        RuleFor(x => x.AdditionalInstructions).MaximumLength(500);
        RuleFor(x => x.GuestIds).Must(ids => ids is null ||
            (ids.Count is > 0 and <= MessageRecipientLimits.Maximum && ids.All(id => id != Guid.Empty) && ids.Distinct().Count() == ids.Count));
    }
}

public sealed class PreviewInvitationSmsRecipientsValidator : AbstractValidator<PreviewInvitationSmsRecipients>
{
    public PreviewInvitationSmsRecipientsValidator()
    {
        RuleFor(x => x.GuestIds).NotNull().Must(ids => ids is { Count: > 0 } &&
            ids.Count <= MessageRecipientLimits.Maximum && ids.All(id => id != Guid.Empty) && ids.Distinct().Count() == ids.Count);
    }
}

public sealed class SaveInvitationDraftValidator : AbstractValidator<SaveInvitationDraft>
{
    public SaveInvitationDraftValidator()
    {
        RuleFor(x => x.Subject).NotEmpty().MaximumLength(200).Must(x => !x.Contains('\r') && !x.Contains('\n'));
        RuleFor(x => x.Content).NotEmpty().MaximumLength(10000)
            .Must(InvitationEmailRenderer.IsSafeGeneratedCopy).WithMessage("Invitation copy must be plain text without placeholders, URLs, QR instructions, or HTML.");
        RuleFor(x => x.SmsContent).MaximumLength(10000)
            .Must(x => x is null || InvitationMessageTemplate.IsSafeSmsCopy(x)).WithMessage("SMS must be plain text with only supported personalization fields and one RSVP button.");
        RuleFor(x => x.ExpectedVersion).GreaterThanOrEqualTo(0);
    }
}

public sealed class QueueInvitationBatchValidator : AbstractValidator<QueueInvitationBatch>
{
    public QueueInvitationBatchValidator()
    {
        RuleFor(x => x.Channels).NotNull().Must(x => x is { Count: >= 1 and <= 2 } &&
            x.All(c => c is "EMAIL" or "SMS") && x.Distinct(StringComparer.Ordinal).Count() == x.Count);
        RuleFor(x => x).Must(x => (x.Group.HasValue && x.GuestIds is null) ||
            (!x.Group.HasValue && x.GuestIds is { Count: >= 1 } && x.GuestIds.Count <= MessageRecipientLimits.Maximum && x.GuestIds.All(id => id != Guid.Empty) && x.GuestIds.Distinct().Count() == x.GuestIds.Count));
        RuleFor(x => x.Subject).MaximumLength(200).Must(x => x is null || (!x.Contains('\r') && !x.Contains('\n')));
        RuleFor(x => x.Content).MaximumLength(10000).Must((batch, content) => content is null ||
            (batch.Channels?.Contains("EMAIL", StringComparer.Ordinal) == true
                ? InvitationEmailRenderer.IsSafeGeneratedCopy(content)
                : InvitationEmailRenderer.IsSafeGeneratedCopy(content)));
        RuleFor(x => x.SmsContent).MaximumLength(10000).Must(x => x is null || InvitationMessageTemplate.IsSafeSmsCopy(x));
        RuleFor(x => x.SmsContent).Must((batch, content) => content is null || batch.Channels?.Contains("SMS", StringComparer.Ordinal) == true)
            .WithMessage("SmsContent can only be provided when SMS is selected.");
    }
}

public static class InvitationMessageTemplate
{
    private static readonly Regex SmsTemplateToken = new(
        @"\{\{(?<name>GuestName|CoupleNames|WeddingTitle|ReceptionName|EventDateTime|VenueName|VenueAddress|RsvpButton)(?::(?<label>[^{}\r\n]{1,40}))?\}\}",
        global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly Regex GeneratedSmsToken = new(
        @"\{\{?\s*(?<name>Guest\s*Name|Couple\s*Names|Wedding\s*Title|Reception\s*Name|Event\s*Date\s*Time|Venue\s*Name|Venue\s*Address|RSVP(?:Button)?)\s*(?::\s*(?<label>[^{}\r\n]*))?\s*\}\}?",
        global::System.Text.RegularExpressions.RegexOptions.CultureInvariant | global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly Regex UnsafeSmsTemplateContent = new(
        @"https?://|<[^>]*>|\bQR\b|mã QR",
        global::System.Text.RegularExpressions.RegexOptions.CultureInvariant | global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly Regex SmsTechnicalDirections = new(
        @"(?:link|đường dẫn|đường link)\s*(?:ở\s*)?(?:bên dưới|phía dưới)|below\s+(?:the\s+)?link",
        global::System.Text.RegularExpressions.RegexOptions.CultureInvariant | global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public const int PreferredSmsSegments = 3;
    public const int MaxSmsSegments = 6;
    // Six concatenated UCS-2 SMS parts have 67 UTF-16 units each. Invitation envelopes
    // contain Vietnamese text, so the editable copy budget uses this conservative encoding.
    public const int MaxSmsCodeUnits = 402;
    // The final copy budget is calculated per recipient after reserving verified event details and RSVP link.
    public const int MaxSmsCopyCodeUnits = MaxSmsCodeUnits;
    // Stored SMS templates contain field markers whose expanded values can be longer or shorter.
    // The final rendered message is measured per guest at preview and queue time.
    public const int MaxAiSmsCopyCodeUnits = 10_000;

    // Starter copy shown before the Couple generates or writes a channel-specific SMS.
    // Legacy drafts containing only "Thân mời" are still recognized by the renderer below.
    public static string DefaultSms() => "Rất mong được đón bạn trong ngày vui.";

    // The couple write one text with "bạn" / "chúng mình"; each guest gets it in their own form of address.
    public static string AddressSms(string? copy, ThankYouVoice voice)
    {
        var body = EffectiveSmsCopy(copy);
        var addressed = ThankYouPronouns.Address(body, voice);
        return IsSafeSmsCopy(addressed) ? addressed : body;
    }

    public static bool IsSmsLengthSupported(string renderedContent) =>
        SmsSegmentCounter.CountSegments(renderedContent) <= MaxSmsSegments;

    public static bool HasSmsTemplateTokens(string? value) =>
        !string.IsNullOrWhiteSpace(value) && SmsTemplateToken.IsMatch(value);

    public static bool IsSafeSmsCopy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 10000 || UnsafeSmsTemplateContent.IsMatch(value)) return false;
        var tokens = SmsTemplateToken.Matches(value);
        var remaining = SmsTemplateToken.Replace(value, "");
        if (remaining.Contains("{{", StringComparison.Ordinal) || remaining.Contains("}}", StringComparison.Ordinal)) return false;
        if (tokens.Count == 0) return InvitationEmailRenderer.IsSafeGeneratedCopy(value);

        var ctaCount = 0;
        foreach (global::System.Text.RegularExpressions.Match token in tokens)
        {
            var name = token.Groups["name"].Value;
            var label = token.Groups["label"];
            if (name == "RsvpButton") ctaCount++;
            else if (label.Success) return false;
            if (label.Success && (string.IsNullOrWhiteSpace(label.Value) || label.Value.Length > 40 ||
                                  UnsafeSmsTemplateContent.IsMatch(label.Value))) return false;
        }
        // A template's RSVP button is appended immediately after the copy, so valid lead-ins
        // such as "Xác nhận tham dự:" must not be rejected by the email-only technical-copy rule.
        return ctaCount == 1 && !SmsTechnicalDirections.IsMatch(remaining) &&
               !remaining.Contains("mã xác nhận", StringComparison.OrdinalIgnoreCase) &&
               !remaining.Contains("placeholder", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasCompleteGeneratedSmsTemplate(string? value, IReadOnlyCollection<string> requiredTokens)
    {
        if (!IsSafeSmsCopy(value)) return false;
        var matches = SmsTemplateToken.Matches(value!);
        if (matches.Count < requiredTokens.Count) return false;
        foreach (var required in requiredTokens)
        {
            var count = 0;
            foreach (global::System.Text.RegularExpressions.Match match in matches)
                if (string.Equals(match.Groups["name"].Value, required, StringComparison.Ordinal)) count++;
            if (count == 0) return false;
        }
        foreach (global::System.Text.RegularExpressions.Match match in matches)
            if (!requiredTokens.Contains(match.Groups["name"].Value, StringComparer.Ordinal)) return false;
        var finalToken = matches[^1];
        if (!string.Equals(finalToken.Groups["name"].Value, "RsvpButton", StringComparison.Ordinal) ||
            !string.IsNullOrWhiteSpace(value![(finalToken.Index + finalToken.Length)..])) return false;
        return true;
    }

    // Count only authored prose; field markers and their recipient values have a
    // separate budget checked on the complete personalized message before sending.
    public static bool IsConciseGeneratedSms(string value) =>
        SmsTemplateToken.Replace(value, "").Trim().Length <= 120;

    public static bool TryBuildGeneratedSmsTemplate(string? generatedJson,
        IReadOnlyCollection<string> availableTokens, out string template)
    {
        template = "";
        if (string.IsNullOrWhiteSpace(generatedJson)) return false;

        try
        {
            string generatedCopy;
            try
            {
                using var document = JsonDocument.Parse(generatedJson);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.String)
                    generatedCopy = root.GetString() ?? "";
                else if (root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("template", out var generatedTemplate) &&
                         generatedTemplate.ValueKind == JsonValueKind.String)
                    generatedCopy = generatedTemplate.GetString() ?? "";
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    var firstText = root.EnumerateObject().Select(property => property.Value)
                        .FirstOrDefault(value => value.ValueKind == JsonValueKind.String);
                    generatedCopy = firstText.ValueKind == JsonValueKind.String
                        ? firstText.GetString() ?? ""
                        : generatedJson;
                }
                else
                    generatedCopy = generatedJson;
            }
            catch (JsonException)
            {
                // Some model responses can miss the requested JSON wrapper while still
                // containing usable prose. The app supplies/repairs every system field.
                generatedCopy = Regex.Replace(generatedJson.Trim(), @"^```(?:json)?\s*|\s*```$", "",
                    global::System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                    global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            }

            var normalizedTemplate = GeneratedSmsToken.Replace(generatedCopy, match =>
            {
                var name = CanonicalSmsTokenName(match.Groups["name"].Value);
                if (name == "RsvpButton" && match.Groups["label"].Success &&
                    match.Groups["label"].Value.Trim().Length is > 0 and <= 40)
                    return $"{{{{RsvpButton: {match.Groups["label"].Value.Trim()}}}}}";
                return $"{{{{{name}}}}}";
            });
            // The RSVP button is rendered by the application. Remove model-added URLs,
            // QR/HTML fragments and directions that would otherwise collide with that button.
            normalizedTemplate = Regex.Replace(normalizedTemplate,
                @"https?://\S+|<[^>]*>|\bQR\b|mã QR|mã xác nhận|placeholder",
                " ", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant |
                     global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            normalizedTemplate = SmsTechnicalDirections.Replace(normalizedTemplate, " ");
            normalizedTemplate = SmsTemplateToken.Replace(normalizedTemplate, match =>
                match.Groups["name"].Value == "RsvpButton" ||
                availableTokens.Contains(match.Groups["name"].Value, StringComparer.Ordinal)
                    ? match.Value
                    : " ");
            var preservedTokens = new List<string>();
            normalizedTemplate = SmsTemplateToken.Replace(normalizedTemplate, match =>
            {
                var marker = $"\uE000{preservedTokens.Count}\uE001";
                preservedTokens.Add(match.Value);
                return marker;
            });
            normalizedTemplate = Regex.Replace(normalizedTemplate, @"[{}]", " ",
                global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            for (var index = 0; index < preservedTokens.Count; index++)
                normalizedTemplate = normalizedTemplate.Replace($"\uE000{index}\uE001", preservedTokens[index], StringComparison.Ordinal);
            // Unsupported model placeholders are unnecessary because this application
            // owns the complete supported field set and always adds the private RSVP button.
            template = NormalizeSmsCopy(normalizedTemplate);
            if (template.Length > MaxAiSmsCopyCodeUnits) return false;
            template = CompleteGeneratedSmsTemplate(template, availableTokens);
            if (template.Length > MaxAiSmsCopyCodeUnits) return false;
            return HasCompleteGeneratedSmsTemplate(template, availableTokens);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string CompleteGeneratedSmsTemplate(string template, IReadOnlyCollection<string> availableTokens)
    {
        var matches = SmsTemplateToken.Matches(template);
        var existing = matches.Select(match => match.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
        var buttonLabel = matches.Cast<global::System.Text.RegularExpressions.Match>()
            .FirstOrDefault(match => match.Groups["name"].Value == "RsvpButton")?.Groups["label"].Value;

        // Keep the generated prose, but repair omitted personalization fields instead of
        // discarding the whole AI response. This handles models that obey the JSON schema
        // while occasionally omitting one of the requested template markers.
        template = SmsTemplateToken.Replace(template, match =>
            match.Groups["name"].Value == "RsvpButton" ? "" : match.Value).Trim();
        var missingPeople = new List<string>();
        if (availableTokens.Contains("GuestName", StringComparer.Ordinal) && !existing.Contains("GuestName"))
            missingPeople.Add("Thân mời {{GuestName}}");
        if (availableTokens.Contains("CoupleNames", StringComparer.Ordinal) && !existing.Contains("CoupleNames"))
            missingPeople.Add(missingPeople.Count == 0 ? "Chung vui cùng {{CoupleNames}}" : "cùng {{CoupleNames}}");
        if (missingPeople.Count > 0)
            template = string.Join(" ", missingPeople) + (template.Length == 0 ? "." : $". {template}");

        var missingDetails = new List<string>();
        AddMissingDetail("WeddingTitle", "Đám cưới", availableTokens, existing, missingDetails);
        AddMissingDetail("ReceptionName", "Buổi tiệc", availableTokens, existing, missingDetails);
        AddMissingDetail("EventDateTime", "Thời gian", availableTokens, existing, missingDetails);
        AddMissingDetail("VenueName", "Địa điểm", availableTokens, existing, missingDetails);
        AddMissingDetail("VenueAddress", "Địa chỉ", availableTokens, existing, missingDetails);
        if (missingDetails.Count > 0)
            template += (template.Length == 0 ? "" : "\n") + string.Join(" · ", missingDetails) + ".";

        var safeButtonLabel = !string.IsNullOrWhiteSpace(buttonLabel) && buttonLabel.Trim().Length <= 40
            ? buttonLabel.Trim()
            : "Xác nhận tham dự";
        return $"{template.TrimEnd(' ', '\r', '\n', '.', ',', ';', ':')}\n{{{{RsvpButton: {safeButtonLabel}}}}}".Trim();
    }

    private static void AddMissingDetail(string token, string label, IReadOnlyCollection<string> availableTokens,
        HashSet<string> existing, List<string> details)
    {
        if (availableTokens.Contains(token, StringComparer.Ordinal) && !existing.Contains(token))
            details.Add($"{label}: {{{{{token}}}}}");
    }

    private static string CanonicalSmsTokenName(string name) => name.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant() switch
    {
        "guestname" => "GuestName",
        "couplenames" => "CoupleNames",
        "weddingtitle" => "WeddingTitle",
        "receptionname" => "ReceptionName",
        "eventdatetime" => "EventDateTime",
        "venuename" => "VenueName",
        "venueaddress" => "VenueAddress",
        "rsvp" => "RsvpButton",
        "rsvpbutton" => "RsvpButton",
        _ => name
    };

    public static string CleanLegacyCopy(string? copy)
    {
        if (string.IsNullOrWhiteSpace(copy)) return "";
        var value = InvitationEmailRenderer.NormalizeNewlines(copy);
        // Remove only the RSVP/QR clause carrying a link. Keep the surrounding invitation prose.
        value = Regex.Replace(value,
            @"(?i)\b(?:xác nhận(?: tham dự)?|trả lời|rsvp)\b[^.!?\r\n]*(?:\{\{RsvpLink\}\}|https?://\S+)[^.!?\r\n]*[.!?]?",
            " ", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = Regex.Replace(value,
            @"(?i)\b(?:qr|mã qr)\b[^.!?\r\n]*(?:\{\{QrLink\}\}|https?://\S+)[^.!?\r\n]*[.!?]?",
            " ", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"(?i)https?://\S+", " ", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = value.Replace("{{GuestName}}", "", StringComparison.Ordinal)
            .Replace("{{RsvpLink}}", "", StringComparison.Ordinal)
            .Replace("{{QrLink}}", "", StringComparison.Ordinal);
        value = Regex.Replace(value, @"(?i)\b(?:đường )?link\s+(?:ở\s*)?bên dưới\b|\bqr\s+(?:ở\s*)?bên dưới\b", "",
            global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"[ \t]+", " ", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @" *\n *", "\n", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"\n{3,}", "\n\n", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"([,;])\s*([,;])", "$2", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"\s+([,.!?])", "$1", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return value.Trim(' ', '\r', '\n', ',', ':', ';', '-', '—');
    }

    // Compatibility overload for the older format used by existing saved drafts.
    // New preview and delivery flows use the wedding-aware overload below.
    public static string RenderSms(string copy, string guestName, string rsvpLink)
    {
        var body = CleanLegacyCopy(copy);
        if (string.IsNullOrWhiteSpace(body)) body = "Mời bạn dự lễ cưới cùng chúng mình.";
        var name = CleanSmsValue(guestName);
        if (!Uri.TryCreate(rsvpLink, UriKind.Absolute, out var link) ||
            (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(link.UserInfo) || rsvpLink.Any(char.IsWhiteSpace))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_LINK_INVALID",
                "The personal invitation link is invalid. Reload the guest invitation link before previewing or sending.");
        return $"Chào {name}, {body} RSVP: {link.AbsoluteUri}";
    }

    public static string RenderSms(string copy, string guestName, string coupleNames,
        DateTimeOffset? eventDateTime, string? timeZoneId, string rsvpLink, string? weddingTitle = null,
        string? receptionName = null, string? venueName = null, string? venueAddress = null)
    {
        var body = EffectiveSmsCopy(copy);
        if (HasSmsTemplateTokens(body))
        {
            if (!IsSafeSmsCopy(body))
                throw new ApplicationProblemException(ProblemKind.BadRequest, "INVALID_INVITATION_TEMPLATE",
                    "The SMS template contains an unsupported field or RSVP button.");
            return RenderSmsTemplate(body, guestName, coupleNames, eventDateTime, timeZoneId, rsvpLink,
                weddingTitle, receptionName, venueName, venueAddress);
        }

        var (invitation, rsvpSuffix) = SmsEnvelope(guestName, coupleNames, eventDateTime, timeZoneId, rsvpLink,
            weddingTitle, receptionName, venueName, venueAddress);
        var maxCopyUnits = MaxSmsCopyUnits(invitation, rsvpSuffix, MaxSmsSegments);
        if (maxCopyUnits < 0)
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "SMS_CONTENT_TOO_LONG",
                "Guest, wedding, reception, and venue details plus the personal RSVP link exceed the six-part SMS limit.");
        if (string.IsNullOrWhiteSpace(body)) return invitation + rsvpSuffix;
        return $"{invitation}. {body.TrimEnd('.', '!', '?', ' ', ',', ';', ':', '—', '-')}{rsvpSuffix}";
    }

    public static InvitationSmsTemplateValues TemplateValues(string guestName, string coupleNames,
        DateTimeOffset? eventDateTime, string? timeZoneId, string? weddingTitle, string? receptionName,
        string? venueName, string? venueAddress)
    {
        var localEvent = ToLocalEventTime(eventDateTime, timeZoneId);
        var safeCoupleNames = CleanSmsValue(coupleNames);
        var safeWeddingTitle = CleanSmsValue(weddingTitle);
        if (safeCoupleNames.Length == 0) safeCoupleNames = safeWeddingTitle.Length == 0 ? "cô dâu và chú rể" : safeWeddingTitle;
        if (safeWeddingTitle.Length == 0) safeWeddingTitle = safeCoupleNames;
        var safeGuestName = CleanSmsValue(guestName);
        if (safeGuestName.Length == 0) safeGuestName = "bạn";
        return new(safeGuestName, safeCoupleNames, safeWeddingTitle,
            OptionalSmsValue(receptionName), localEvent?.ToString("dd/MM/yyyy 'lúc' HH:mm", CultureInfo.GetCultureInfo("vi-VN")),
            OptionalSmsValue(venueName), OptionalSmsValue(venueAddress));
    }

    private static string RenderSmsTemplate(string template, string guestName, string coupleNames,
        DateTimeOffset? eventDateTime, string? timeZoneId, string rsvpLink, string? weddingTitle,
        string? receptionName, string? venueName, string? venueAddress)
    {
        var link = ValidateSmsLink(rsvpLink);
        var values = TemplateValues(guestName, coupleNames, eventDateTime, timeZoneId, weddingTitle,
            receptionName, venueName, venueAddress);
        var rendered = SmsTemplateToken.Replace(template, match =>
        {
            var name = match.Groups["name"].Value;
            if (name == "RsvpButton")
            {
                var label = match.Groups["label"].Success
                    ? CleanSmsValue(match.Groups["label"].Value)
                    : "Xác nhận tham dự";
                return $"\n{label}: {link.AbsoluteUri}";
            }

            var value = name switch
            {
                "GuestName" => values.GuestName,
                "CoupleNames" => values.CoupleNames,
                "WeddingTitle" => values.WeddingTitle,
                "ReceptionName" => values.ReceptionName,
                "EventDateTime" => values.EventDateTime,
                "VenueName" => values.VenueName,
                "VenueAddress" => values.VenueAddress,
                _ => ""
            };
            return value ?? "";
        });

        rendered = InvitationEmailRenderer.NormalizeNewlines(rendered);
        rendered = Regex.Replace(rendered, @"[ \t]+", " ", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        rendered = Regex.Replace(rendered, @"[ \t]+([,.;:!?])", "$1", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        rendered = Regex.Replace(rendered, @"\b(?:tại|vào|ngày|lúc)\s*(?=[,.;!?])", "",
            global::System.Text.RegularExpressions.RegexOptions.CultureInvariant | global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        rendered = Regex.Replace(rendered, @"([,;:])\s*([,;:])", "$1", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        rendered = Regex.Replace(rendered, @" *\n *", "\n", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        rendered = Regex.Replace(rendered, @"\n{3,}", "\n\n", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return rendered.Trim(' ', '\r', '\n', ',', ':', ';', '-', '—');
    }

    private static Uri ValidateSmsLink(string rsvpLink)
    {
        if (!Uri.TryCreate(rsvpLink, UriKind.Absolute, out var link) ||
            (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(link.UserInfo) || rsvpLink.Any(char.IsWhiteSpace))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_LINK_INVALID",
                "The personal invitation link is invalid. Reload the guest invitation link before previewing or sending.");
        return link;
    }

    private static string? OptionalSmsValue(string? value)
    {
        var clean = CleanSmsValue(value);
        return clean.Length == 0 ? null : clean;
    }

    private static DateTimeOffset? ToLocalEventTime(DateTimeOffset? value, string? timeZoneId)
    {
        if (value is null) return null;
        try
        {
            return TimeZoneInfo.ConvertTime(value.Value,
                TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(timeZoneId) ? "Asia/Ho_Chi_Minh" : timeZoneId));
        }
        catch (TimeZoneNotFoundException) { return value; }
        catch (InvalidTimeZoneException) { return value; }
    }

    public static int MaxSmsCopyUnitsForRecipient(string guestName, string coupleNames, DateTimeOffset? eventDateTime,
        string? timeZoneId, string rsvpLink, string? weddingTitle = null, string? receptionName = null,
        string? venueName = null, string? venueAddress = null, int maximumSegments = MaxSmsSegments)
    {
        var (invitation, rsvpSuffix) = SmsEnvelope(guestName, coupleNames, eventDateTime, timeZoneId, rsvpLink,
            weddingTitle, receptionName, venueName, venueAddress);
        return MaxSmsCopyUnits(invitation, rsvpSuffix, maximumSegments);
    }

    public static string EffectiveSmsCopy(string? copy)
    {
        var body = NormalizeSmsCopy(copy);
        return IsLegacySmsLead(body) || string.IsNullOrWhiteSpace(body) ? DefaultSms() : body;
    }

    private static int MaxSmsCopyUnits(string invitation, string rsvpSuffix, int maximumSegments)
    {
        var fixedContent = invitation + rsvpSuffix;
        if (maximumSegments is < 1 or > MaxSmsSegments || SmsSegmentCounter.CountSegments(fixedContent) > maximumSegments)
            return -1;
        // Concatenated UCS-2 messages reserve a header in every segment. Invitation text is
        // Vietnamese, so use 67 UTF-16 units per part and leave room for the separator.
        var totalBudget = maximumSegments == 1 ? 70 : maximumSegments * 67;
        return Math.Max(0, Math.Min(totalBudget, totalBudget - invitation.Length - 2 - rsvpSuffix.Length));
    }

    private static (string Invitation, string RsvpSuffix) SmsEnvelope(string guestName, string coupleNames,
        DateTimeOffset? eventDateTime, string? timeZoneId, string rsvpLink, string? weddingTitle,
        string? receptionName, string? venueName, string? venueAddress)
    {
        var guest = CleanSmsValue(guestName);
        var couple = CleanSmsValue(coupleNames);
        var title = CleanSmsValue(weddingTitle);
        var eventName = CleanSmsValue(receptionName);
        if (!Uri.TryCreate(rsvpLink, UriKind.Absolute, out var link) ||
            (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(link.UserInfo) || rsvpLink.Any(char.IsWhiteSpace))
            throw new ApplicationProblemException(ProblemKind.BadRequest, "INVITATION_LINK_INVALID",
                "The personal invitation link is invalid. Reload the guest invitation link before previewing or sending.");

        if (string.IsNullOrWhiteSpace(title)) title = couple;
        var invitation = guest.Length > 0 ? $"Thân mời {guest}" : "Thân mời bạn";
        if (eventName.Length > 0)
        {
            var lowerEventName = char.ToLowerInvariant(eventName[0]) + eventName[1..];
            invitation += couple.Length > 0
                ? $" đến dự {lowerEventName} của {couple}"
                : $" đến dự {lowerEventName}";
        }
        else
        {
            invitation += title.Length > 0 ? $" đến dự {title}" : " đến chung vui";
        }
        if (eventDateTime is { } eventAt)
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(timeZoneId) ? "Asia/Ho_Chi_Minh" : timeZoneId);
                eventAt = TimeZoneInfo.ConvertTime(eventAt, zone);
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
            invitation += $" ngày {eventAt.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} lúc {eventAt.ToString("HH:mm", CultureInfo.InvariantCulture)}";
        }
        var venue = string.Join(", ", new[] { CleanSmsValue(venueName), CleanSmsValue(venueAddress) }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(venue)) invitation += $" tại {venue}";
        return (invitation, $". RSVP: {link.AbsoluteUri}");
    }

    public static string NormalizeSmsCopy(string? copy)
    {
        if (string.IsNullOrWhiteSpace(copy)) return "";
        if (!HasSmsTemplateTokens(copy)) return CleanLegacyCopy(copy).Trim();
        return InvitationEmailRenderer.NormalizeNewlines(copy).Trim();
    }

    public static string LimitSmsCopy(string? copy) => LimitSmsCopy(copy, MaxSmsCopyCodeUnits);

    public static string LimitSmsCopy(string? copy, int maximumUnits)
    {
        var value = NormalizeSmsCopy(copy);
        if (maximumUnits <= 0) return "";
        if (value.Length <= maximumUnits) return value;

        var prefix = new StringBuilder(maximumUnits - 1);
        var units = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (units + rune.Utf16SequenceLength > maximumUnits - 1) break;
            prefix.Append(rune.ToString());
            units += rune.Utf16SequenceLength;
        }

        var shortened = prefix.ToString();
        var lastWordBoundary = shortened.LastIndexOf(' ');
        if (lastWordBoundary > 0) shortened = shortened[..lastWordBoundary];
        return shortened.TrimEnd(' ', ',', ':', ';', '-', '—', '.', '!', '?') + "…";
    }

    public static bool IsLegacySmsLead(string? copy)
    {
        var clean = CleanSmsValue(copy);
        return clean.Equals("Thân mời", StringComparison.OrdinalIgnoreCase) ||
            clean.Equals("Trân trọng kính mời", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSmsStarterCopy(string? copy) => IsLegacySmsLead(copy) ||
        string.Equals(NormalizeSmsCopy(copy), DefaultSms(), StringComparison.Ordinal);

    private static string CleanSmsValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return Regex.Replace(new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()), @"\s+", " ",
            global::System.Text.RegularExpressions.RegexOptions.CultureInvariant).Trim();
    }

    public static string PersonalizeSubject(string template, string guestName, string coupleNames)
    {
        static string HeaderText(string value) => new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        guestName = HeaderText(guestName);
        coupleNames = HeaderText(coupleNames);
        template = HeaderText(template);
        var subject = Regex.Replace(template,
            @"\{\{(?:GuestName|RsvpLink|QrLink)\}\}", "", global::System.Text.RegularExpressions.RegexOptions.CultureInvariant).Trim();
        if (string.IsNullOrWhiteSpace(subject)) subject = "Lời mời ngày vui";
        var includesGuest = subject.Contains(guestName, StringComparison.OrdinalIgnoreCase);
        var includesCouple = !string.IsNullOrWhiteSpace(coupleNames) && subject.Contains(coupleNames, StringComparison.OrdinalIgnoreCase);
        var suffix = (includesCouple, includesGuest) switch
        {
            (true, true) => "",
            (true, false) => $"mời {guestName}",
            (false, true) => coupleNames,
            (false, false) when !string.IsNullOrWhiteSpace(coupleNames) => $"{coupleNames} mời {guestName}",
            _ => $"mời {guestName}"
        };
        var result = suffix.Length == 0 ? subject : $"{subject} — {suffix}";
        return result.Length <= 200 ? result : result[..197].TrimEnd() + "...";
    }

    public static string Default() => "Chúng mình rất vui được mời bạn đến chung vui trong ngày đặc biệt này. Sự hiện diện của bạn sẽ làm niềm vui của chúng mình thêm trọn vẹn.";

}

public sealed class InvitationMessagingHandler(
    IInvitationMessagingStore store, IWeddingPermissionService permissions, ICurrentUser currentUser,
    IAiTextGenerator ai, RequestValidation<GenerateInvitationDraft> generateValidation,
    RequestValidation<GenerateInvitationSmsDraft> generateSmsValidation,
    RequestValidation<PreviewInvitationSmsRecipients> smsPreflightValidation,
    RequestValidation<SaveInvitationDraft> saveValidation, RequestValidation<QueueInvitationBatch> batchValidation,
    InvitationMessagingLinks links, IInvitationChannelSender channels, IAccountStore accounts, IInvitationDesignStore designs,
    InviteMe.Application.Features.Weddings.Receptions.ReceptionExecutionContext? receptionContext = null)
{
    private Guid Actor => currentUser.UserId is { } id && id != Guid.Empty
        ? id : throw new ApplicationProblemException(ProblemKind.Unauthenticated, "AUTHENTICATION_REQUIRED", "Sign in first.");

    private void RequireReceptionScopeIfEnabled()
    {
        if (receptionContext?.Enabled == true && !receptionContext.ReceptionId.HasValue)
            throw new ApplicationProblemException(
                ProblemKind.BusinessRule,
                "RECEPTION_SCOPE_REQUIRED",
                "Vui lòng chọn buổi tiệc cụ thể để soạn thảo và gửi thiệp mời.");
    }

    public async Task<InvitationDraftDto?> GetDraftAsync(Guid weddingId, CancellationToken ct)
    {
        await permissions.RequireAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        return await store.GetDraftAsync(weddingId, ct);
    }

    public async Task<InvitationDraftDto> GenerateAsync(Guid weddingId, GenerateInvitationDraft input, CancellationToken ct)
    {
        var actor = Actor;
        RequireReceptionScopeIfEnabled();
        await permissions.RequireAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        await generateValidation.ValidateAsync(input, ct);
        var weddingContext = await store.WeddingContextAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding setup is unavailable.");
        var current = await store.GetDraftAsync(weddingId, ct);
        var emailContent = InvitationMessageTemplate.Default();
        var smsContent = current?.SmsContent ?? InvitationMessageTemplate.DefaultSms();
        var subject = "Lời mời ngày vui";
        var emailFallback = true;
        // A not-yet-generated SMS starter is not an AI fallback. Preserve a real fallback flag
        // only when the stored copy is not one of the old greeting-only starter values.
        var smsFallback = current?.SmsUsedFallback == true &&
            !InvitationMessageTemplate.IsLegacySmsLead(current.SmsContent);
        try
        {
            var facts = JsonSerializer.Serialize(new
            {
                coupleNames = weddingContext.CoupleNames,
                eventDateTime = weddingContext.EventDateTime?.ToString("O"),
                timeZoneId = weddingContext.TimeZoneId,
                venueName = weddingContext.VenueName,
                venueAddress = weddingContext.VenueAddress
            });
            var generatedText = (await ai.GenerateAsync(new("", "vi", input.AdditionalInstructions, "WEDDING_INVITATION", facts), ct)).Text;
            using var document = JsonDocument.Parse(generatedText);
            var root = document.RootElement;
            if (root.TryGetProperty("emailContent", out var emailElement) && emailElement.ValueKind == JsonValueKind.String &&
                InvitationEmailRenderer.IsSafeGeneratedCopy(emailElement.GetString()))
            {
                emailContent = emailElement.GetString()!.Trim();
                emailFallback = false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ApplicationProblemException) { }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }

        return await store.SaveDraftAsync(weddingId, actor,
            new(subject, emailContent, current?.Version ?? 0, smsContent), emailFallback, smsFallback, ct);
    }

    public async Task<InvitationDraftDto> GenerateSmsAsync(Guid weddingId, GenerateInvitationSmsDraft input, CancellationToken ct)
    {
        var actor = Actor;
        RequireReceptionScopeIfEnabled();
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        await generateSmsValidation.ValidateAsync(input, ct);
        var weddingContext = await store.WeddingContextAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding setup is unavailable.");

        // The reusable template is generated independently of recipient-specific link values.
        // The final personalized message is measured by preview/preflight and again at queue time.
        if (input.GuestIds is { Count: > 0 } guestIds)
        {
            var recipients = await store.FindRecipientsAsync(weddingId, guestIds, ct);
            if (recipients.Count != guestIds.Count || recipients.Any(x => !scope.IsWeddingWide &&
                    !x.VisibleTo(scope.GroupIds)))
                throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more selected guests are unavailable in this wedding.");
            foreach (var recipient in recipients)
            {
                if (string.IsNullOrWhiteSpace(recipient.Phone)) continue;
                if (recipient.Token is not { Length: 64 })
                    throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVITATION_LINK_INVALID",
                        "A selected guest does not have a valid invitation link. Reload the guest list before generating SMS.");
            }
        }

        var availableTemplateTokens = new List<string> { "GuestName", "CoupleNames" };
        if (!string.IsNullOrWhiteSpace(weddingContext.ReceptionName)) availableTemplateTokens.Add("ReceptionName");
        else if (!string.IsNullOrWhiteSpace(weddingContext.WeddingTitle)) availableTemplateTokens.Add("WeddingTitle");
        if (weddingContext.EventDateTime is not null) availableTemplateTokens.Add("EventDateTime");
        if (!string.IsNullOrWhiteSpace(weddingContext.VenueName)) availableTemplateTokens.Add("VenueName");
        if (!string.IsNullOrWhiteSpace(weddingContext.VenueAddress)) availableTemplateTokens.Add("VenueAddress");
        availableTemplateTokens.Add("RsvpButton");

        var smsContext = JsonSerializer.Serialize(new
        {
            availableFields = availableTemplateTokens.Where(token => token != "RsvpButton")
                .Select(token => new { key = token, label = token switch
                {
                    "GuestName" => "Tên khách mời",
                    "CoupleNames" => "Tên cô dâu chú rể",
                    "WeddingTitle" => "Tên đám cưới",
                    "ReceptionName" => "Tên buổi tiệc",
                    "EventDateTime" => "Ngày và giờ",
                    "VenueName" => "Địa điểm",
                    "VenueAddress" => "Địa chỉ",
                    _ => token
                } }),
            includeRsvpButton = true
        });
        var normalizedSms = "";
        var usable = false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var preferences = attempt == 0 ? input.AdditionalInstructions :
                $"{input.AdditionalInstructions}\nRút gọn còn một câu mời. Chỉ dùng tối đa 90 đơn vị UTF-16 cho lời văn ngoài các trường thông tin. Không thêm lời kết hoặc lặp lời mời.";
            var generated = await ai.GenerateAsync(new("", "vi", preferences,
                "WEDDING_INVITATION_SMS", smsContext), ct);
            usable = InvitationMessageTemplate.TryBuildGeneratedSmsTemplate(generated.Text, availableTemplateTokens, out normalizedSms) &&
                     InvitationMessageTemplate.IsConciseGeneratedSms(normalizedSms);
            if (usable) break;
        }
        if (!usable)
            throw new ApplicationProblemException(ProblemKind.BadGateway, "AI_SMS_COPY_INVALID",
                "AI could not create a complete SMS invitation with the required guest, event and RSVP fields. The current draft was kept; try again or edit it manually.");
        if (normalizedSms.Length > InvitationMessageTemplate.MaxAiSmsCopyCodeUnits)
            throw new ApplicationProblemException(ProblemKind.BadGateway, "AI_SMS_COPY_INVALID",
                "AI template exceeded the SMS draft limit. The current draft was kept; try again or shorten it manually.");
        var rawSms = normalizedSms;

        var saved = await store.SaveSmsDraftAsync(weddingId, actor, input.ExpectedVersion, rawSms,
            smsUsedFallback: false, ct);
        return saved with { SmsCopyWasShortened = false, SmsCopyLimit = InvitationMessageTemplate.MaxSmsCodeUnits };
    }

    public async Task<InvitationSmsPreflightDto> PreviewSmsRecipientsAsync(Guid weddingId,
        PreviewInvitationSmsRecipients input, CancellationToken ct)
    {
        RequireReceptionScopeIfEnabled();
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        await smsPreflightValidation.ValidateAsync(input, ct);
        var recipients = await store.FindRecipientsAsync(weddingId, input.GuestIds, ct);
        if (recipients.Count != input.GuestIds.Count || recipients.Any(x => !scope.IsWeddingWide &&
                !x.VisibleTo(scope.GroupIds)))
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "One or more selected guests are unavailable in this wedding.");

        var draft = await store.GetDraftAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "INVITATION_DRAFT_NOT_FOUND", "Save or generate a draft first.");
        var weddingContext = await store.WeddingContextAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding setup is unavailable.");

        var shortenedCount = 0;
        var unsendableCount = 0;
        var maximumSegments = 0;
        int? recommendedCopyLimit = null;
        var issues = new List<InvitationSmsFitIssue>();
        foreach (var recipient in recipients)
        {
            string? issueCode = null;
            var shortened = false;
            var segments = 0;
            if (string.IsNullOrWhiteSpace(recipient.Phone))
                issueCode = "SMS_CONTACT_REQUIRED";
            else if (recipient.Token is not { Length: 64 })
                issueCode = "INVITATION_LINK_INVALID";
            else
            {
                var (rsvp, _) = Links(recipient.Token);
                var templateMode = InvitationMessageTemplate.HasSmsTemplateTokens(draft.SmsContent);
                var available = templateMode ? InvitationMessageTemplate.MaxSmsCopyCodeUnits :
                    InvitationMessageTemplate.MaxSmsCopyUnitsForRecipient(recipient.RecipientName,
                        weddingContext.CoupleNames, weddingContext.EventDateTime, weddingContext.TimeZoneId, rsvp,
                        weddingContext.WeddingTitle, weddingContext.ReceptionName, weddingContext.VenueName,
                        weddingContext.VenueAddress);
                recommendedCopyLimit = recommendedCopyLimit is null
                    ? Math.Max(available, 0)
                    : Math.Min(recommendedCopyLimit.Value, Math.Max(available, 0));
                if (!templateMode && available < 0) issueCode = "SMS_RECIPIENT_DETAILS_TOO_LONG";
                else
                {
                    var effective = InvitationMessageTemplate.AddressSms(draft.SmsContent, recipient.Voice);
                    shortened = templateMode ? false : effective.Length > available;
                    var rendered = InvitationMessageTemplate.RenderSms(effective, recipient.RecipientName,
                        weddingContext.CoupleNames, weddingContext.EventDateTime, weddingContext.TimeZoneId, rsvp,
                        weddingContext.WeddingTitle, weddingContext.ReceptionName, weddingContext.VenueName,
                        weddingContext.VenueAddress);
                    segments = SmsSegmentCounter.CountSegments(rendered);
                    maximumSegments = Math.Max(maximumSegments, segments);
                    if (segments > InvitationMessageTemplate.MaxSmsSegments)
                    {
                        shortened = true;
                        issueCode = templateMode ? "SMS_COPY_WILL_BE_SHORTENED" : "SMS_CONTENT_TOO_LONG";
                    }
                }
            }
            if (shortened)
            {
                shortenedCount++;
                issueCode ??= "SMS_COPY_WILL_BE_SHORTENED";
            }
            if (issueCode is not null) unsendableCount++;
            if (shortened || issueCode is not null)
                issues.Add(new(recipient.Id, recipient.RecipientName, issueCode ?? "SMS_COPY_WILL_BE_SHORTENED"));
        }

        const int issueLimit = 20;
        return new(recipients.Count, recommendedCopyLimit ?? InvitationMessageTemplate.MaxSmsCopyCodeUnits,
            maximumSegments, shortenedCount, unsendableCount,
            issues.Take(issueLimit).ToArray(), Math.Max(0, issues.Count - issueLimit));
    }

    public async Task<InvitationDraftDto> SaveDraftAsync(Guid weddingId, SaveInvitationDraft input, CancellationToken ct)
    {
        RequireReceptionScopeIfEnabled();
        await permissions.RequireAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        await saveValidation.ValidateAsync(input, ct);
        return await store.SaveDraftAsync(weddingId, Actor, input, false, false, ct);
    }

    public async Task<InvitationPreviewDto> PreviewAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        RequireReceptionScopeIfEnabled();
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        var draft = await store.GetDraftAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "INVITATION_DRAFT_NOT_FOUND", "Save or generate a draft first.");
        var guest = await store.FindRecipientAsync(weddingId, guestId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is unavailable in this wedding.");
        if (!scope.IsWeddingWide && !guest.VisibleTo(scope.GroupIds))
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is unavailable in this wedding.");
        if (guest.Token is not { Length: 64 })
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "GUEST_INVITATION_TOKEN_REQUIRED", "Every selected guest must have an invitation link before sending.");
        var weddingContext = await store.WeddingContextAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding setup is unavailable.");
        var (rsvp, qr) = Links(guest.Token);
        var subject = InvitationMessageTemplate.PersonalizeSubject(ThankYouPronouns.Address(draft.Subject, guest.Voice), guest.RecipientName, weddingContext.CoupleNames);
        var email = InvitationEmailRenderer.Render(weddingId, weddingContext.CoupleNames, guest.RecipientName, draft.Content,
            weddingContext.EventDateTime, weddingContext.VenueName, weddingContext.VenueAddress, weddingContext.TimeZoneId,
            weddingContext.CoverImageUrl, links.PublicApiUrl, rsvp, qr, weddingContext.ReceptionName, guest.Voice);
        var effectiveSmsCopy = InvitationMessageTemplate.AddressSms(draft.SmsContent, guest.Voice);
        var renderedSms = InvitationMessageTemplate.RenderSms(effectiveSmsCopy, guest.RecipientName,
            weddingContext.CoupleNames, weddingContext.EventDateTime, weddingContext.TimeZoneId, rsvp,
            weddingContext.WeddingTitle, weddingContext.ReceptionName, weddingContext.VenueName,
            weddingContext.VenueAddress);
        var smsLength = SmsSegmentCounter.Measure(renderedSms);
        var templateMode = InvitationMessageTemplate.HasSmsTemplateTokens(draft.SmsContent);
        var availableSmsCopy = templateMode ? InvitationMessageTemplate.MaxSmsCopyCodeUnits :
            InvitationMessageTemplate.MaxSmsCopyUnitsForRecipient(guest.RecipientName,
                weddingContext.CoupleNames, weddingContext.EventDateTime, weddingContext.TimeZoneId, rsvp,
                weddingContext.WeddingTitle, weddingContext.ReceptionName, weddingContext.VenueName,
                weddingContext.VenueAddress);
        var smsCopyWasShortened = templateMode
            ? smsLength.Segments > InvitationMessageTemplate.MaxSmsSegments
            : availableSmsCopy >= 0 && effectiveSmsCopy.Length > availableSmsCopy;
        var smsTemplateValues = InvitationMessageTemplate.TemplateValues(guest.RecipientName,
            weddingContext.CoupleNames, weddingContext.EventDateTime, weddingContext.TimeZoneId,
            weddingContext.WeddingTitle, weddingContext.ReceptionName, weddingContext.VenueName,
            weddingContext.VenueAddress);
        return new(guest.Id, guest.RecipientName, subject, ThankYouPronouns.Address(InvitationMessageTemplate.CleanLegacyCopy(draft.Content), guest.Voice),
            renderedSms, rsvp, qr, email.Html, email.PlainText, email.ImageUrl,
            smsLength.Encoding, smsLength.Units, smsLength.Segments, smsCopyWasShortened, smsTemplateValues);
    }

    public async Task<InvitationSendBatchDto> QueueAsync(Guid weddingId, string? idempotencyKey, QueueInvitationBatch input, CancellationToken ct)
    {
        RequireReceptionScopeIfEnabled();
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        await RequirePublished(weddingId, ct);
        await batchValidation.ValidateAsync(input, ct);
        if (!scope.IsWeddingWide && input.Group is { } requestedGroup && !scope.GroupIds.Contains(requestedGroup))
            throw new ApplicationProblemException(ProblemKind.Forbidden, "WEDDING_ACCESS_DENIED", "Wedding permission is required for this guest group.");
        var unavailable = input.Channels.FirstOrDefault(channel => !channels.IsAvailable(channel));
        if (unavailable is not null)
            throw new ApplicationProblemException(ProblemKind.Unavailable, "INVITATION_CHANNEL_NOT_CONFIGURED", $"The {unavailable} delivery provider is not configured.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw new FluentValidation.ValidationException("A valid Idempotency-Key header is required.");
        var draft = await store.GetDraftAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "INVITATION_DRAFT_NOT_FOUND", "Save or generate a draft first.");
        var written = await store.QueueAsync(weddingId, Actor, idempotencyKey.Trim(), input, draft,
            links.FrontendUrl.TrimEnd('/'), links.PublicApiUrl.TrimEnd('/'), ct, scope.IsWeddingWide ? null : scope.GroupIds);
        return await store.BatchAsync(weddingId, written.BatchId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
    }

    public async Task<InvitationSendBatchDto> BatchAsync(Guid weddingId, Guid batchId, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        return await store.BatchAsync(weddingId, batchId, ct, scope.IsWeddingWide ? null : scope.GroupIds);
    }

    public async Task<IReadOnlyList<InvitationSendBatchSummaryDto>> ListBatchesAsync(Guid weddingId, int limit, CancellationToken ct)
    {
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        var clamped = Math.Clamp(limit, 1, 50);
        return await store.ListBatchesAsync(weddingId, clamped, ct, scope.IsWeddingWide ? null : scope.GroupIds);
    }

    public async Task<int> RetryFailedAsync(Guid weddingId, Guid batchId, CancellationToken ct)
    {
        RequireReceptionScopeIfEnabled();
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        return await store.RetryFailedAsync(weddingId, batchId, Actor, ct, scope.IsWeddingWide ? null : scope.GroupIds);
    }

    public async Task SendTestAsync(Guid weddingId, Guid guestId, CancellationToken ct)
    {
        var actor = Actor;
        RequireReceptionScopeIfEnabled();
        var scope = await permissions.RequireScopeAsync(weddingId, WeddingPermission.INVITATION_SEND, ct);
        await RequirePublished(weddingId, ct);
        if (!channels.IsAvailable("EMAIL"))
            throw new ApplicationProblemException(ProblemKind.Unavailable, "INVITATION_CHANNEL_NOT_CONFIGURED", "The EMAIL delivery provider is not configured.");
        var account = await accounts.GetAsync(actor, ct)
            ?? throw new ApplicationProblemException(ProblemKind.Unauthenticated, "ACCOUNT_NOT_FOUND", "The signed-in account is unavailable.");
        var draft = await store.GetDraftAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "INVITATION_DRAFT_NOT_FOUND", "Save or generate a draft first.");
        var guest = await store.FindRecipientAsync(weddingId, guestId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is unavailable in this wedding.");
        if (!scope.IsWeddingWide && !guest.VisibleTo(scope.GroupIds))
            throw new ApplicationProblemException(ProblemKind.NotFound, "GUEST_NOT_FOUND", "Guest is unavailable in this wedding.");
        if (guest.Token is not { Length: 64 })
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "GUEST_INVITATION_TOKEN_REQUIRED", "Every selected guest must have an invitation link before sending.");
        var (rsvp, qr) = Links(guest.Token);
        var weddingContext = await store.WeddingContextAsync(weddingId, ct)
            ?? throw new ApplicationProblemException(ProblemKind.NotFound, "WEDDING_NOT_FOUND", "Wedding setup is unavailable.");
        var subject = InvitationMessageTemplate.PersonalizeSubject(ThankYouPronouns.Address(draft.Subject, guest.Voice), guest.RecipientName, weddingContext.CoupleNames);
        var email = InvitationEmailRenderer.Render(weddingId, weddingContext.CoupleNames, guest.RecipientName, draft.Content,
            weddingContext.EventDateTime, weddingContext.VenueName, weddingContext.VenueAddress, weddingContext.TimeZoneId,
            weddingContext.CoverImageUrl, links.PublicApiUrl, rsvp, qr, weddingContext.ReceptionName, guest.Voice);
        var message = new InvitationOutboundMessage(Guid.NewGuid(), weddingId, "EMAIL", account.Email,
            subject, email.PlainText, rsvp, qr, EmailHtmlContent: email.Html, EmailPlainTextContent: email.PlainText);
        await channels.SendAsync(message, ct);
        await store.RecordTestSendAsync(weddingId, guestId, actor, ct);
    }

    private async Task RequirePublished(Guid id, CancellationToken ct)
    {
        if (!await designs.IsPublishedAsync(id, ct))
            throw new ApplicationProblemException(ProblemKind.BusinessRule, "INVITATION_NOT_PUBLISHED", "Publish the invitation before sending its link.");
    }

    private (string Rsvp, string Qr) Links(string token)
    {
        var rsvp = links.FrontendUrl.TrimEnd('/') + "/invite/" + token;
        var qr = links.PublicApiUrl.TrimEnd('/') + "/api/guest-invitations/" + token + "/qr?format=png";
        return (rsvp, qr);
    }
}

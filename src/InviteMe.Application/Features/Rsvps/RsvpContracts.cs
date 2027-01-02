using System.Text.Json.Serialization;
using FluentValidation;
using InviteMe.Domain.Rsvps;

namespace InviteMe.Application.Features.Rsvps;

/// <summary>
/// RSVP form body. <c>expectedVersion</c> is the RSVP version last read by the client (0 before the first answer).
/// <c>decision</c>: ATTENDING (Có), MAYBE (Phân vân) or DECLINED (Không). <c>partySize</c> = how many people come
/// (or may come, for MAYBE), the recipient included; optional people provide attendee names without changing the invitation recipient.
/// Invited people are confirmed immediately. Additional requested people wait for host approval;
/// only approval allocates extra places, subject to reception capacity and wedding quota.
/// <c>note</c> and <c>dietaryNote</c> are optional: omitted = unchanged, empty string = cleared.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SubmitRsvp(int ExpectedVersion, string Decision, int? PartySize = null, string? Note = null,
    string? DietaryNote = null, string? Source = null, IReadOnlyList<RsvpPersonName>? People = null,
    IReadOnlyList<RsvpAttendee>? Attendees = null, IReadOnlyList<Guid>? RemoveGuestIds = null);

public sealed record RsvpPersonName(Guid? NamedGuestId, string FullName);

/// <summary>One person in the response. Blank names use the existing name or a companion label. IDs belong to this invitation only.</summary>
public sealed record RsvpAttendee(Guid? NamedGuestId, string? FullName, string Decision, Guid? GuestId = null, string? DietaryNote = null);

/// <summary>
/// Where an RSVP answer came from. The guest link always records GUEST_LINK; a host entering an answer on the guest's
/// behalf states PHONE, CHAT, IN_PERSON or OTHER. Stored in the audit log of the change.
/// </summary>
public static class RsvpSource
{
    public const string GuestLink = "GUEST_LINK", Phone = "PHONE", Chat = "CHAT", InPerson = "IN_PERSON", Other = "OTHER";
    public static readonly IReadOnlySet<string> HostEntered = new HashSet<string> { Phone, Chat, InPerson, Other };
}

public sealed record RsvpParticipantDto(Guid Id, string FullName, string Role, string AttendanceStatus, Guid? GuestId = null, string? DietaryNote = null,
    string Origin = InviteMe.Domain.Guests.GuestOrigin.HostInvited, bool CanGuestEditName = false, bool CanGuestRemove = false,
    string? GuestRemoveBlockedReason = null);

public sealed record RsvpHubCompanionDto(Guid GuestId, string FullName, string SourceReceptionType);
public sealed record RsvpHubReceptionDto(Guid ReceptionInvitationId, Guid ReceptionId, string ReceptionType,
    string? VenueName, DateTimeOffset? StartsAt, RsvpDto Rsvp,
    string? ReceptionName = null, string? InvitationTitle = null, DateTimeOffset? WelcomeAt = null, string? MapUrl = null);
public sealed record RsvpHubDto(Guid WeddingGuestId, string WeddingTitle, string RecipientName, string? Honorific,
    IReadOnlyList<RsvpHubReceptionDto> Receptions, IReadOnlyList<RsvpHubCompanionDto> KnownCompanions);

/// <summary>One reserved place of the invitation. Status: PENDING (no firm answer), USED, UNUSED (answered, left empty or declined).</summary>
public sealed record RsvpPlaceDto(Guid Id, int Position, string Status);

/// <summary>
/// Usage of a reserved place, derived from RSVP data only (nothing is stored on planning_places):
/// no firm answer yet (none or MAYBE) → PENDING; someone attends on it → USED; otherwise UNUSED.
/// </summary>
public static class RsvpPlaceStatus
{
    public const string Pending = "PENDING", Used = "USED", Unused = "UNUSED";
    public static string Of(bool answered, bool personAttends, bool personDeclined = false) =>
        personDeclined ? Unused : !answered ? Pending : personAttends ? Used : Unused;
}

/// <summary>A change the guest sent while the RSVP was locked (deadline passed or locked by the couple); it waits for the couple.</summary>
public sealed record RsvpRequestDto(Guid Id, Guid GuestId, string RecipientName, string Reason, string Status, SubmitRsvp Change,
    DateTimeOffset RequestedAt, DateTimeOffset? ResolvedAt, IReadOnlyList<RsvpAttendee>? ExtraAttendees = null);

/// <summary>
/// Current RSVP of one invitation (planning guest). Status: PENDING (no selected answer), ATTENDING, MAYBE, DECLINED.
/// RsvpId/SubmittedAt distinguish an unsubmitted invitation from an explicitly submitted empty selection.
/// PartySize = people coming (ATTENDING) or who may come (MAYBE); 0 otherwise. MaxAllowedGuests = the invitation's threshold
/// (allocated invited places). Additional requested people appear in PendingRequest, not in PartySize.
/// ChangeRejected = the guest's last change was not accepted and no newer answer was saved; ReceiptNotice tells them.
/// ThankYouMessage = the text the form shows after a saved answer; Message = extra information (over the threshold / locked).
/// </summary>
public sealed record RsvpDto(Guid GuestId, string RecipientName, int Version, Guid? RsvpId, string Status, int PartySize, int MaxAllowedGuests,
    bool OverLimit, string? ThankYouMessage, string? Message, string? Note, string? DietaryNote, IReadOnlyList<RsvpPlaceDto> Places,
    IReadOnlyList<RsvpParticipantDto> Participants, bool Locked, DateTimeOffset? RsvpDeadline, RsvpRequestDto? PendingRequest,
    DateTimeOffset? SubmittedAt, DateTimeOffset? UpdatedAt, Guid? ReceptionId = null,
    SubmitRsvp? Response = null, DateTimeOffset? ResponseReceivedAt = null, string? ReceiptNotice = null, int MaybePartySize = 0, string Phase = "OPEN",
    bool ChangeRejected = false,
    int? AdditionalGuestLimitOverride = null, int EffectiveAdditionalGuestLimit = 0, int UsedAdditionalGuestCount = 0,
    int RemainingAdditionalGuestCount = 0, int PendingAdditionalGuestCount = 0, bool AllowAdditionalGuestRequests = true);

/// <summary>
/// Store result: the wedding is needed for the realtime notification but never shown to the guest.
/// Queued = a change (or only its additional people) waits for the couple (HTTP 202). OverLimit = the answer has just gone over
/// the invitation's threshold (the couple is told).
/// </summary>
public sealed record RsvpWriteResult(Guid WeddingId, RsvpDto Rsvp, bool SeatsNeedAttention = false, bool Queued = false, bool OverLimit = false);

/// <summary>Texts shown to the guest after a saved answer.</summary>
public static class RsvpMessages
{
    public const string Locked = "RSVP đã khóa. Yêu cầu thay đổi của bạn đã được gửi tới cô dâu chú rể.";

    /// <summary>The couple did not accept the guest's change: say so politely, and that the saved answer (if any) still counts.</summary>
    public static string ChangeNotAccepted(string reason, bool hasSavedAnswer) =>
        (reason == RsvpChangeRequest.ExtraPeopleReason
            ? "Rất tiếc, gia đình chưa sắp xếp được chỗ cho người đi cùng bổ sung."
            : hasSavedAnswer ? "Gia đình chưa thể áp dụng thay đổi bạn gửi."
            : "Gia đình chưa thể nhận phản hồi bạn gửi.") +
        (hasSavedAnswer ? " Câu trả lời đã lưu trước đó của bạn vẫn được giữ nguyên." : "") +
        " Bạn vui lòng liên hệ gia đình nếu cần trao đổi thêm.";

    /// <summary>Over the threshold: the answer is saved, the couple is told and may contact the guest.</summary>
    public static string OverLimit(int maxAllowedGuests) =>
        $"Thiệp này được mời tối đa {maxAllowedGuests} người. Cô dâu chú rể đã nhận được số người của bạn và sẽ liên hệ nếu cần sắp xếp thêm.";

    /// <summary>Polite receipt when extra companions exceed the auto-approve threshold and need couple review.</summary>
    public static string ExtraPeopleReceived(int extraCount) =>
        extraCount > 0
            ? $"Cảm ơn bạn đã chia sẻ thông tin {extraCount} người đi cùng bổ sung. Vì số lượng khách đi cùng vượt quá số khách hiện có của thiệp, thông tin đã được chuyển tới cô dâu chú rể để sắp xếp bàn tiệc chu đáo nhất. Gia đình sẽ liên hệ để thống nhất việc đón tiếp."
            : "Đã nhận thông tin người đi cùng bổ sung. Gia đình sẽ liên hệ để thống nhất việc đón tiếp.";

    /// <summary>Polite text after a saved answer (meeting 26/10: "lời cảm ơn lịch sự, tinh tế"). Times are shown in Vietnam time.</summary>
    public static string? ThankYou(string status, DateTimeOffset? deadline) => status switch
    {
        RsvpResponse.Attending => "Cảm ơn bạn đã xác nhận! Cô dâu chú rể rất mong được gặp bạn trong ngày vui.",
        RsvpResponse.Declined => "Cảm ơn bạn đã báo cho cô dâu chú rể. Rất tiếc vì lần này không gặp được bạn, mong bạn vẫn gửi lời chúc tới đôi uyên ương.",
        RsvpResponse.Maybe => deadline is { } d
            ? $"Cảm ơn bạn! Bạn có thể đổi câu trả lời trước {d.ToOffset(TimeSpan.FromHours(7)):HH:mm 'ngày' dd/MM/yyyy}. Chúng tôi sẽ nhắc bạn trước hạn."
            : "Cảm ơn bạn! Bạn có thể đổi câu trả lời bất cứ lúc nào bằng đường link này.",
        _ => null
    };
}

/// <summary>Create = first answer only; Replace = change an existing answer; Upsert = couple / co-host route.</summary>
public enum RsvpWriteMode { Create, Replace, Upsert }

public sealed record RsvpOverrideSampleDto(Guid InvitationId, string RecipientName, int AdditionalGuestLimitOverride);

/// <summary>Wedding RSVP rules. RsvpDeadline is set by wedding setup and shown read-only here.</summary>
public sealed record RsvpSettingsDto(Guid WeddingId, int Version, DateTimeOffset? RsvpDeadline,
    string RsvpCheckInPolicy = ReceptionRsvpPolicy.CheckInRequired, bool AllowWalkIns = false, Guid? ReceptionId = null,
    int DefaultAdditionalGuestLimit = 0, bool AllowAdditionalGuestRequests = true,
    int OverrideInvitationCount = 0, IReadOnlyList<RsvpOverrideSampleDto>? OverrideSamples = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SaveRsvpSettings(int ExpectedVersion, string? RsvpCheckInPolicy = null, bool? AllowWalkIns = null,
    int? DefaultAdditionalGuestLimit = null, bool? AllowAdditionalGuestRequests = null);

/// <summary>Lock or unlock RSVP changes for some guests and/or every guest of a planning group.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LockRsvps(bool Locked, IReadOnlyList<Guid>? GuestIds = null, InviteMe.Domain.Guests.GuestGroupKind? Group = null);

public sealed record LockRsvpsResult(int Affected, bool Locked);

public sealed class SubmitRsvpValidator : AbstractValidator<SubmitRsvp>
{
    public const int NoteMaxLength = 500, DietaryNoteMaxLength = 200;

    public SubmitRsvpValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThanOrEqualTo(0);
        RuleFor(x => x.Decision).Must(x => x is RsvpResponse.Attending or RsvpResponse.Maybe or RsvpResponse.Declined)
            .WithMessage("Decision must be ATTENDING, MAYBE or DECLINED.");
        RuleFor(x => x.PartySize).NotNull().InclusiveBetween(1, ReceptionRsvpPolicy.MaxPartySize)
            .When(x => x.Attendees is null && x.Decision is RsvpResponse.Attending or RsvpResponse.Maybe)
            .WithMessage($"Party size must be between 1 and {ReceptionRsvpPolicy.MaxPartySize}.");
        RuleFor(x => x.PartySize).Must(x => x is null or 0).When(x => x.Attendees is null && x.Decision == RsvpResponse.Declined)
            .WithMessage("Declined RSVP must not bring people.");
        RuleFor(x => x.Attendees).Must(items => items is null ||
            (items.Count is >= 0 and <= ReceptionRsvpPolicy.MaxPartySize
             && items.All(p => p is not null && (p.FullName?.Trim().Length ?? 0) <= 150
                 && p.Decision is RsvpResponse.Attending or RsvpResponse.Maybe or RsvpResponse.Declined)
             && items.Where(p => p.NamedGuestId is not null).Select(p => p.NamedGuestId).Distinct().Count()
                 == items.Count(p => p.NamedGuestId is not null)))
            .WithMessage($"Provide 0–{ReceptionRsvpPolicy.MaxPartySize} people with valid decisions, names up to 150 characters and unique participant IDs.");
        RuleFor(x => x.Attendees).Must(items => items is null || items.Where(a => a.GuestId.HasValue)
            .Select(a => a.GuestId).Distinct().Count() == items.Count(a => a.GuestId.HasValue))
            .WithMessage("Each person may appear only once in a reception.");
        RuleFor(x => x).Must(x => x.Attendees is null || x.People is null)
            .WithMessage("Use attendees or legacy people, not both.");
        RuleFor(x => x.Note).MaximumLength(NoteMaxLength);
        RuleFor(x => x.DietaryNote).MaximumLength(DietaryNoteMaxLength);
        RuleForEach(x => x.Attendees).ChildRules(attendee =>
            attendee.RuleFor(a => a.DietaryNote).MaximumLength(DietaryNoteMaxLength));
        RuleFor(x => x.People).Must((input, people) => people is null ||
            (input.Decision != RsvpResponse.Declined && people.Count == input.PartySize
             && people.Count <= ReceptionRsvpPolicy.MaxPartySize
             && people.All(p => p is not null && !string.IsNullOrWhiteSpace(p.FullName) && p.FullName.Trim().Length <= 150)
             && people.Where(p => p.NamedGuestId is not null).Select(p => p.NamedGuestId).Distinct().Count()
                == people.Count(p => p.NamedGuestId is not null)))
            .WithMessage("Provide one name (1–150 characters) for each person, without duplicate participant IDs.");
        RuleFor(x => x.RemoveGuestIds).Must(ids => ids is null ||
            (ids.Count <= ReceptionRsvpPolicy.MaxPartySize && ids.All(id => id != Guid.Empty) && ids.Distinct().Count() == ids.Count))
            .WithMessage("Danh sách người cần gỡ không hợp lệ.");
        RuleFor(x => x).Must(x => x.RemoveGuestIds is null || x.Attendees is null ||
            !x.Attendees.Any(a => (a.GuestId ?? a.NamedGuestId) is { } id && x.RemoveGuestIds.Contains(id)))
            .WithMessage("Không thể vừa cập nhật vừa gỡ cùng một người trong một lần gửi.");
        RuleFor(x => x.Source).Must(x => x is null || RsvpSource.HostEntered.Contains(x))
            .WithMessage("Source must be PHONE, CHAT, IN_PERSON or OTHER.");
    }
}

public sealed class SaveRsvpSettingsValidator : AbstractValidator<SaveRsvpSettings>
{
    public SaveRsvpSettingsValidator()
    {
        RuleFor(x => x.ExpectedVersion).GreaterThanOrEqualTo(0);
        RuleFor(x => x.DefaultAdditionalGuestLimit).InclusiveBetween(0, ReceptionRsvpPolicy.MaxDefaultAdditionalGuestLimit)
            .When(x => x.DefaultAdditionalGuestLimit.HasValue);
        RuleFor(x => x.RsvpCheckInPolicy).Must(x => x is null or ReceptionRsvpPolicy.CheckInRequired or ReceptionRsvpPolicy.CheckInOptional)
            .WithMessage("RSVP check-in policy must be REQUIRED or OPTIONAL.");
    }
}

public sealed class LockRsvpsValidator : AbstractValidator<LockRsvps>
{
    public LockRsvpsValidator()
    {
        RuleFor(x => x).Must(x => (x.GuestIds?.Count ?? 0) > 0 || x.Group is not null).WithMessage("Choose guests or a group.");
        RuleFor(x => x.GuestIds).Must(x => x is null || (x.Count <= 500 && x.All(id => id != Guid.Empty) && x.Distinct().Count() == x.Count));
        RuleFor(x => x.Group).Must(x => x is null || Enum.IsDefined(x.Value));
    }
}

public sealed record CreateRsvpMember(Guid RequestId, string FullName);
public sealed record RsvpMemberDto(Guid Id, string FullName);

public sealed record CreateRsvpMembers(IReadOnlyList<CreateRsvpMember> Members);
public sealed record CreatedRsvpMemberDto(Guid RequestId, Guid Id, string FullName);

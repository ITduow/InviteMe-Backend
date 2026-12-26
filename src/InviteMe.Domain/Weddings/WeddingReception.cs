using System.Text.Json.Serialization;

namespace InviteMe.Domain.Weddings;

[JsonConverter(typeof(JsonStringEnumConverter<WeddingReceptionStatus>))]
public enum WeddingReceptionStatus { ACTIVE, DELETING, FINALIZED }

public static class LegacyReceptionLabel
{
    public const int MaxNameLength = 120;
    public const int MaxInvitationTitleLength = 150;
    public const int MaxMapUrlLength = 2048;

    public static string Resolve(string? raw, string fallback = "Tiệc cưới") => raw?.Trim() switch
    {
        "GROOM" => "Tiệc nhà trai",
        "BRIDE" => "Tiệc nhà gái",
        "JOINT" => "Tiệc chung",
        "UNCLASSIFIED" => fallback,
        { Length: > 0 } value => value,
        _ => fallback,
    };

    public static bool IsSafeMapUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var trimmed = value.Trim();
        return trimmed.Length <= MaxMapUrlLength &&
               Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
               string.IsNullOrEmpty(uri.UserInfo);
    }
}

// Operational event, deliberately independent from Wedding Setup and Story WeddingEvent.
public sealed class WeddingReception
{
    public Guid Id { get; private set; }
    public Guid WeddingId { get; private set; }
    public string Name { get; private set; } = "";
    public string? InvitationTitle { get; private set; }
    public string EffectiveInvitationTitle => string.IsNullOrWhiteSpace(InvitationTitle) ? Name : InvitationTitle;
    public bool IsLegacy { get; private set; }
    public WeddingReceptionStatus Status { get; private set; } = WeddingReceptionStatus.ACTIVE;
    public DateTimeOffset? WelcomeAt { get; private set; }
    public DateTimeOffset? StartsAt { get; private set; }
    public DateTimeOffset? EndsAt { get; private set; }
    public string Timezone { get; private set; } = "Asia/Ho_Chi_Minh";
    public string? VenueName { get; private set; }
    public string? VenueAddress { get; private set; }
    public string? MapUrl { get; private set; }
    public DateTimeOffset? RsvpDeadline { get; private set; }
    public DateTimeOffset? RsvpOpensAt { get; private set; }
    public bool RsvpLocked { get; private set; }
    public string RsvpPhase(DateTimeOffset now) => Status != WeddingReceptionStatus.ACTIVE || EndsAt <= now ? "CLOSED"
        : RsvpDeadline <= now ? "EXPIRED" : RsvpLocked ? "LOCKED"
        : RsvpOpensAt is null || RsvpOpensAt > now ? "NOT_OPEN" : "OPEN";

    public void ConfigureRsvp(DateTimeOffset? opensAt, DateTimeOffset? deadline, bool locked, DateTimeOffset now, bool? allowExtraSlotRequests = null)
    {
        RequireActive();
        // PostgreSQL timestamps preserve microseconds; keep API round trips stable at that precision.
        if (opensAt is { } opening) opensAt = new DateTimeOffset(opening.UtcTicks - opening.UtcTicks % 10, TimeSpan.Zero);
        if (EndsAt <= now) throw new InvalidOperationException("Tiệc đã kết thúc.");
        if (ReceptionStartedAt is not null && !locked) throw new InvalidOperationException("Tiệc đang đón khách nên không thể mở lại RSVP.");
        if (RsvpOpensAt <= now && opensAt != RsvpOpensAt) throw new InvalidOperationException("RSVP đã từng mở. Hãy dùng khóa RSVP để ngừng nhận phản hồi.");
        if (opensAt.HasValue && deadline.HasValue && opensAt >= deadline) throw new ArgumentException("Giờ mở phải trước hạn phản hồi.");
        if (deadline.HasValue && StartsAt.HasValue && deadline > StartsAt) throw new ArgumentException("Hạn phản hồi phải trước hoặc bằng giờ bắt đầu tiệc.");
        if (RsvpLocked && !locked && (deadline <= now || opensAt is null || opensAt > now)) throw new InvalidOperationException("Chỉ có thể mở lại khi đã đến giờ mở và chưa hết hạn RSVP. Hãy điều chỉnh lịch trước.");
        if (allowExtraSlotRequests.HasValue) AllowExtraSlotRequests = allowExtraSlotRequests.Value;
        RsvpOpensAt = opensAt?.ToUniversalTime(); RsvpDeadline = deadline?.ToUniversalTime(); RsvpLocked = locked; Advance(now);
    }
    public int? MaxCapacity { get; private set; }
    public int DefaultPartySlots { get; private set; } = 1;
    public bool AllowExtraSlotRequests { get; private set; } = true;
    public bool NotifyOnReceptionStart { get; private set; } = true;
    public bool NotifyOnVipArrival { get; private set; } = true;
    public bool NotifyOnCheckInExceptions { get; private set; } = true;
    public DateTimeOffset? ReceptionStartedAt { get; private set; }
    public void StartReception(DateTimeOffset now)
    {
        RequireActive();
        ReceptionStartedAt = now.ToUniversalTime();
        RsvpLocked = true;
        Advance(now);
    }
    public DateTimeOffset? FinalizedAt { get; private set; }
    public Guid? FinalizedBy { get; private set; }
    public int Version { get; private set; } = 1;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static WeddingReception Create(Guid weddingId, string name, DateTimeOffset now)
    {
        if (weddingId == Guid.Empty) throw new ArgumentException("Wedding is required.", nameof(weddingId));
        var normalizedName = NormalizeName(name);
        return new()
        {
            Id = Guid.NewGuid(),
            WeddingId = weddingId,
            Name = normalizedName,
            CreatedAt = now.ToUniversalTime(),
            UpdatedAt = now.ToUniversalTime()
        };
    }

    // Reserved compatibility factory for historical records without an explicit reception classification.
    public static WeddingReception CreateLegacy(Guid id, Guid weddingId, DateTimeOffset now, string? name = null)
    {
        if (id == Guid.Empty || weddingId == Guid.Empty) throw new ArgumentException("Reception and Wedding are required.");
        var normalizedName = string.IsNullOrWhiteSpace(name) ? "Tiệc cưới" : NormalizeName(name);
        return new()
        {
            Id = id,
            WeddingId = weddingId,
            IsLegacy = true,
            Name = normalizedName,
            CreatedAt = now.ToUniversalTime(),
            UpdatedAt = now.ToUniversalTime()
        };
    }

    public void Configure(DateTimeOffset? startsAt, DateTimeOffset? endsAt, string timezone,
        string? venueName, string? venueAddress, DateTimeOffset? deadline, int? maxCapacity, DateTimeOffset now,
        int? defaultPartySlots = null, bool? allowExtraSlotRequests = null,
        string? name = null, string? invitationTitle = null, bool updateInvitationTitle = false,
        DateTimeOffset? welcomeAt = null, bool updateWelcomeAt = false,
        string? mapUrl = null, bool updateMapUrl = false,
        bool? notifyOnReceptionStart = null, bool? notifyOnVipArrival = null, bool? notifyOnCheckInExceptions = null)
    {
        RequireActive();
        if (name is not null) Name = NormalizeName(name);
        if (updateInvitationTitle)
        {
            var normalizedTitle = string.IsNullOrWhiteSpace(invitationTitle) ? null : invitationTitle.Trim();
            if (normalizedTitle?.Length > LegacyReceptionLabel.MaxInvitationTitleLength)
                throw new ArgumentException("Tiêu đề công khai tối đa 150 ký tự.", nameof(invitationTitle));
            InvitationTitle = normalizedTitle;
        }
        var effectiveWelcomeAt = updateWelcomeAt ? welcomeAt : WelcomeAt;
        if (string.IsNullOrWhiteSpace(timezone) || timezone.Length > 100) throw new ArgumentException("Timezone is required.", nameof(timezone));
        _ = TimeZoneInfo.FindSystemTimeZoneById(timezone);
        if (effectiveWelcomeAt.HasValue && startsAt.HasValue && effectiveWelcomeAt > startsAt)
            throw new ArgumentException("Giờ đón khách phải trước hoặc bằng giờ khai tiệc.", nameof(welcomeAt));
        if (endsAt.HasValue && (!startsAt.HasValue || endsAt <= startsAt)) throw new ArgumentException("End must follow start.", nameof(endsAt));
        if (deadline.HasValue && startsAt.HasValue && deadline > startsAt) throw new ArgumentException("Deadline must not follow start.", nameof(deadline));
        if (deadline.HasValue && RsvpOpensAt.HasValue && deadline <= RsvpOpensAt) throw new ArgumentException("Hạn phản hồi phải sau giờ mở RSVP.");
        if (maxCapacity is <= 0) throw new ArgumentOutOfRangeException(nameof(maxCapacity));
        if (venueName?.Trim().Length > 200 || venueAddress?.Trim().Length > 2000) throw new ArgumentException("Venue is too long.");
        if (updateMapUrl && !LegacyReceptionLabel.IsSafeMapUrl(mapUrl))
            throw new ArgumentException("Đường dẫn bản đồ phải là URL http/https hợp lệ.", nameof(mapUrl));
        if (defaultPartySlots is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(defaultPartySlots));
        if (defaultPartySlots.HasValue) DefaultPartySlots = defaultPartySlots.Value;
        if (allowExtraSlotRequests.HasValue) AllowExtraSlotRequests = allowExtraSlotRequests.Value;
        if (notifyOnReceptionStart.HasValue) NotifyOnReceptionStart = notifyOnReceptionStart.Value;
        if (notifyOnVipArrival.HasValue) NotifyOnVipArrival = notifyOnVipArrival.Value;
        if (notifyOnCheckInExceptions.HasValue) NotifyOnCheckInExceptions = notifyOnCheckInExceptions.Value;
        if (updateWelcomeAt) WelcomeAt = welcomeAt?.ToUniversalTime();
        if (updateMapUrl) MapUrl = string.IsNullOrWhiteSpace(mapUrl) ? null : mapUrl.Trim();
        StartsAt = startsAt?.ToUniversalTime(); EndsAt = endsAt?.ToUniversalTime(); Timezone = timezone;
        VenueName = string.IsNullOrWhiteSpace(venueName) ? null : venueName.Trim();
        VenueAddress = string.IsNullOrWhiteSpace(venueAddress) ? null : venueAddress.Trim();
        RsvpDeadline = deadline?.ToUniversalTime(); MaxCapacity = maxCapacity; Advance(now);
    }

    private static string NormalizeName(string? name)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length is < 1 or > LegacyReceptionLabel.MaxNameLength)
            throw new ArgumentException("Tên tiệc phải từ 1 đến 120 ký tự sau khi cắt khoảng trắng.", nameof(name));
        return trimmed;
    }


    public void Finalize(Guid actorId, DateTimeOffset now)
    {
        RequireActive();
        if (actorId == Guid.Empty) throw new ArgumentException("Actor is required.", nameof(actorId));
        Status = WeddingReceptionStatus.FINALIZED;
        FinalizedAt = now.ToUniversalTime();
        FinalizedBy = actorId;
        Advance(now);
    }

    public void BeginDeletion(DateTimeOffset now) { RequireActive(); Status = WeddingReceptionStatus.DELETING; Advance(now); }
    private void RequireActive()
    {
        if (Status == WeddingReceptionStatus.FINALIZED) throw new InvalidOperationException("Tiệc đã kết thúc.");
        if (Status != WeddingReceptionStatus.ACTIVE) throw new InvalidOperationException("Reception is deleting.");
    }
    private void Advance(DateTimeOffset now) { Version++; UpdatedAt = now.ToUniversalTime(); }
}

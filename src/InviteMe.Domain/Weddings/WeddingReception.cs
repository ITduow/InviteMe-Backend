using System.Text.Json.Serialization;

namespace InviteMe.Domain.Weddings;

[JsonConverter(typeof(JsonStringEnumConverter<WeddingReceptionType>))]
public enum WeddingReceptionType { UNCLASSIFIED, GROOM, BRIDE, JOINT }
[JsonConverter(typeof(JsonStringEnumConverter<WeddingReceptionStatus>))]
public enum WeddingReceptionStatus { ACTIVE, DELETING }

// Operational event, deliberately independent from Wedding Setup and Story WeddingEvent.
public sealed class WeddingReception
{
    public Guid Id { get; private set; }
    public Guid WeddingId { get; private set; }
    public WeddingReceptionType Type { get; private set; }
    public bool IsLegacy { get; private set; }
    public WeddingReceptionStatus Status { get; private set; } = WeddingReceptionStatus.ACTIVE;
    public DateTimeOffset? StartsAt { get; private set; }
    public DateTimeOffset? EndsAt { get; private set; }
    public string Timezone { get; private set; } = "Asia/Ho_Chi_Minh";
    public string? VenueName { get; private set; }
    public string? VenueAddress { get; private set; }
    public DateTimeOffset? RsvpDeadline { get; private set; }
    public int? MaxCapacity { get; private set; }
    public int DefaultPartySlots { get; private set; } = 1;
    public bool AllowExtraSlotRequests { get; private set; } = true;
    public int Version { get; private set; } = 1;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static WeddingReception Create(Guid weddingId, WeddingReceptionType type, DateTimeOffset now)
    {
        if (weddingId == Guid.Empty) throw new ArgumentException("Wedding is required.", nameof(weddingId));
        if (!Enum.IsDefined(type) || type == WeddingReceptionType.UNCLASSIFIED)
            throw new ArgumentOutOfRangeException(nameof(type));
        return new() { Id = Guid.NewGuid(), WeddingId = weddingId, Type = type, CreatedAt = now.ToUniversalTime(), UpdatedAt = now.ToUniversalTime() };
    }

    // Reserved compatibility factory. The approved rollout keeps legacy NULL ownership and performs no automatic migration.
    public static WeddingReception CreateLegacy(Guid id, Guid weddingId, DateTimeOffset now)
    {
        if (id == Guid.Empty || weddingId == Guid.Empty) throw new ArgumentException("Reception and Wedding are required.");
        return new() { Id = id, WeddingId = weddingId, IsLegacy = true, Type = WeddingReceptionType.UNCLASSIFIED,
            CreatedAt = now.ToUniversalTime(), UpdatedAt = now.ToUniversalTime() };
    }

    public void Classify(WeddingReceptionType type, DateTimeOffset now)
    {
        RequireActive();
        if (!IsLegacy || Type != WeddingReceptionType.UNCLASSIFIED) throw new InvalidOperationException("Reception is already classified.");
        if (!Enum.IsDefined(type) || type == WeddingReceptionType.UNCLASSIFIED) throw new ArgumentOutOfRangeException(nameof(type));
        Type = type; Advance(now);
    }

    public void Configure(DateTimeOffset? startsAt, DateTimeOffset? endsAt, string timezone,
        string? venueName, string? venueAddress, DateTimeOffset? deadline, int? maxCapacity, DateTimeOffset now, int? defaultPartySlots = null, bool? allowExtraSlotRequests = null)
    {
        RequireActive();
        if (string.IsNullOrWhiteSpace(timezone) || timezone.Length > 100) throw new ArgumentException("Timezone is required.", nameof(timezone));
        _ = TimeZoneInfo.FindSystemTimeZoneById(timezone);
        if (endsAt.HasValue && (!startsAt.HasValue || endsAt <= startsAt)) throw new ArgumentException("End must follow start.", nameof(endsAt));
        if (deadline.HasValue && startsAt.HasValue && deadline > startsAt) throw new ArgumentException("Deadline must not follow start.", nameof(deadline));
        if (maxCapacity is <= 0) throw new ArgumentOutOfRangeException(nameof(maxCapacity));
        if (venueName?.Trim().Length > 200 || venueAddress?.Trim().Length > 2000) throw new ArgumentException("Venue is too long.");
        if (defaultPartySlots is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(defaultPartySlots));
        if (defaultPartySlots.HasValue) DefaultPartySlots = defaultPartySlots.Value;
        if (allowExtraSlotRequests.HasValue) AllowExtraSlotRequests = allowExtraSlotRequests.Value;
        StartsAt = startsAt?.ToUniversalTime(); EndsAt = endsAt?.ToUniversalTime(); Timezone = timezone;
        VenueName = string.IsNullOrWhiteSpace(venueName) ? null : venueName.Trim();
        VenueAddress = string.IsNullOrWhiteSpace(venueAddress) ? null : venueAddress.Trim();
        RsvpDeadline = deadline?.ToUniversalTime(); MaxCapacity = maxCapacity; Advance(now);
    }

    public void BeginDeletion(DateTimeOffset now) { RequireActive(); Status = WeddingReceptionStatus.DELETING; Advance(now); }
    private void RequireActive() { if (Status != WeddingReceptionStatus.ACTIVE) throw new InvalidOperationException("Reception is deleting."); }
    private void Advance(DateTimeOffset now) { Version++; UpdatedAt = now.ToUniversalTime(); }
}

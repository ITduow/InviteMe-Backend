namespace InviteMe.Domain.Guests;

/// <summary>
/// Wedding-level guest / household profile (Single Source of Truth for identity and contact info).
/// Imported once at the wedding level and allocated to one or more receptions via <see cref="ReceptionInvitation"/>.
/// </summary>
public sealed class Party
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid? ReceptionId { get; set; }
    public Guid? LeaderGuestId { get; set; }
    public string RecipientName { get; set; } = "";
    public string? Honorific { get; set; }
    public string Side { get; set; } = "UNSPECIFIED";
    public GuestGroupKind Group { get; set; } = GuestGroupKind.OTHER;
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Note { get; set; }
    public string? InvitationToken { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

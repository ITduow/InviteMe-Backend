namespace InviteMe.Domain.Guests;

public sealed class Guest
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid PartyId { get; set; }
    public Guid? ReceptionInvitationId { get; set; }
    public int InvitationOrder { get; set; }
    public string AttendanceStatus { get; set; } = "PENDING";
    public string? DietaryNote { get; set; }
    public string FullName { get; set; } = "";
    public string? Honorific { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string Side { get; set; } = "UNSPECIFIED";
    public GuestGroupKind Group { get; set; } = GuestGroupKind.OTHER;
    public string? Note { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
    /// <summary>The counter confirmed this person did not come: no seat and no capacity. The RSVP answer stays as it was.</summary>
    public DateTimeOffset? SeatReleasedAt { get; set; }
}

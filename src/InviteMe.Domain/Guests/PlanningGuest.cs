namespace InviteMe.Domain.Guests;

// Guest planning records are independent of how a guest was created.
public sealed class PlanningGuest
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public string RecipientName { get; set; } = "";
    public string? Honorific { get; set; }
    public int ExpectedPeople { get; set; }
    public string Side { get; set; } = "UNSPECIFIED";
    public PlanningGroupKind? Group { get; set; } = PlanningGroupKind.OTHER;
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Note { get; set; }
    // Null for guests imported before token generation was introduced.
    public string? InvitationToken { get; set; }
    /// <summary>Reusable transfer reference of this invitation, shared by its receiving-account QRs.</summary>
    public string? GiftTransferCode { get; set; }
    /// <summary>Shared thank-you recipient identity for explicitly linked profiles across wedding receptions.</summary>
    public Guid? ThankYouIdentityId { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
}
public sealed class PlanningParticipant
{
    public Guid Id { get; set; }
    public Guid GuestId { get; set; }
    public string FullName { get; set; } = "";
    public string Role { get; set; } = "PRIMARY";
    public string AttendanceStatus { get; set; } = "PENDING";
}
public sealed class PlanningPlace
{
    public Guid Id { get; set; }
    public Guid GuestId { get; set; }
    public int Position { get; set; }
    public Guid? ParticipantId { get; set; }
}
public sealed class PlanningRequestReceipt
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid Key { get; set; }
    public string RequestHash { get; set; } = "";
    public string ResultJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

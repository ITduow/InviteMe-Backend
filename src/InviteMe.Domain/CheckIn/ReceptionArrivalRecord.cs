namespace InviteMe.Domain.CheckIn;

// A counter observation, never an invitation, place or authorization to enter.
public sealed class ReceptionArrivalRecord
{
    public const string Waiting = "WAITING", Official = "OFFICIAL", NotAdmitted = "NOT_ADMITTED", ExceptionEntry = "EXCEPTION_ENTRY";
    public Guid Id { get; set; }
    public Guid? TableId { get; set; }
    public int[] SeatNumbers { get; set; } = [];
    public string[] MemberNames { get; set; } = [];
    public Guid WeddingId { get; set; }
    public Guid? ReceptionId { get; set; }
    public string GuestName { get; set; } = "";
    public int PeopleCount { get; set; }
    public DateTimeOffset ArrivedAt { get; set; }
    public Guid RecordedBy { get; set; }
    public string Status { get; set; } = Waiting;
    public string? Note { get; set; }
    public Guid? LinkedReceptionInvitationId { get; set; }
    public Guid[] OfficialGuestIds { get; set; } = [];
    public Guid? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public int Version { get; set; } = 1;
}

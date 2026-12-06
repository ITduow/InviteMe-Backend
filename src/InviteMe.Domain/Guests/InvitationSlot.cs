using System.ComponentModel.DataAnnotations.Schema;

namespace InviteMe.Domain.Guests;

// A reservation exists before its occupant is known. Id is also the public slot/participant ID.
public sealed class InvitationSlot
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid PartyId { get; set; }
    public Guid? ReceptionId { get; set; }
    public Guid GuestId { get; set; } // Legacy CLR name; database column is InvitationId.
    public Guid? PersonGuestId { get; set; }
    public Guest? PersonGuest { get; set; }
    public int Position { get; set; }
    public Guid? ParticipantId { get; set; } // Compatibility: null or this slot's Id, never another entity.
    public Guid? LegacyParticipantId { get; set; }
    public string DisplayLabel { get; set; } = "";
    public string Role { get; set; } = "UNASSIGNED";
    public string AttendanceStatus { get; set; } = "PENDING";
    public DateTimeOffset? ArchivedAt { get; set; }
    [NotMapped] public bool IdentityRequested { get; set; }
    [NotMapped] public Guid? MemberIdentityId { get => PersonGuestId; set => PersonGuestId = value; }
    [NotMapped] public string FullName
    {
        get => PersonGuest?.FullName ?? DisplayLabel;
        set { if (PersonGuest is not null) PersonGuest.FullName = value; else DisplayLabel = value; }
    }
    public void Register(string role = "COMPANION") { ParticipantId = Id; Role = role; }
}


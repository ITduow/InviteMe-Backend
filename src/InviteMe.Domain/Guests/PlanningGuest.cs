using System.ComponentModel.DataAnnotations.Schema;

namespace InviteMe.Domain.Guests;

public sealed class ReceptionInvitation
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    // Legacy API calls this WeddingGuestId; it identifies the party, never a person.
    public Guid WeddingGuestId { get; set; }
    public Party? Party { get; set; }
    private Party Profile => Party ??= new Party { Id = WeddingGuestId == Guid.Empty ? Guid.NewGuid() : WeddingGuestId, WeddingId = WeddingId };
    [NotMapped] public string RecipientName { get => Profile.RecipientName; set => Profile.RecipientName = value; }
    [NotMapped] public string? Honorific { get => Profile.Honorific; set => Profile.Honorific = value; }
    [NotMapped] public string Side { get => Profile.Side; set => Profile.Side = value; }
    [NotMapped] public PlanningGroupKind? Group { get => Profile.Group; set => Profile.Group = value ?? PlanningGroupKind.OTHER; }
    [NotMapped] public string? Phone { get => Profile.Phone; set => Profile.Phone = value; }
    [NotMapped] public string? Email { get => Profile.Email; set => Profile.Email = value; }
    [NotMapped] public string? Note { get => Profile.Note; set => Profile.Note = value; }
    public List<InvitationSlot> Slots { get; set; } = [];
    [NotMapped]
    public int ExpectedPeople
    {
        get => Slots.Count(x => x.ArchivedAt == null);
        set => Resize(value);
    }
    public void Resize(int count)
    {
        if (count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(count));
        var active = Slots.Where(x => x.ArchivedAt == null).ToList();
        if (active.Count > count)
        {
            var removable = active.Where(x => x.ParticipantId == null).OrderByDescending(x => x.Position).Take(active.Count - count).ToArray();
            if (removable.Length != active.Count - count) throw new InvalidOperationException("Remove protected slots explicitly before reducing the allocation.");
            foreach (var slot in removable) slot.ArchivedAt = DateTimeOffset.UtcNow;
            active = Slots.Where(x => x.ArchivedAt == null).ToList();
        }
        var position = Slots.Select(x => x.Position).DefaultIfEmpty(0).Max();
        for (var i = active.Count; i < count; i++)
            Slots.Add(new InvitationSlot { Id = Guid.NewGuid(), GuestId = Id, Position = ++position });
    }
    public string? InvitationToken { get; set; }
    public string? GiftTransferCode { get; set; }
    public Guid? ThankYouIdentityId { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
}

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

public sealed class PlanningRequestReceipt
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid Key { get; set; }
    public string RequestHash { get; set; } = "";
    public string ResultJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

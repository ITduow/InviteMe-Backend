using System.ComponentModel.DataAnnotations.Schema;

namespace InviteMe.Domain.Guests;

public sealed class ReceptionInvitation
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid PartyId { get; set; }
    public Party? Party { get; set; }
    private Party Profile => Party ??= new Party { Id = PartyId == Guid.Empty ? Guid.NewGuid() : PartyId, WeddingId = WeddingId };
    [NotMapped] public string RecipientName { get => Profile.RecipientName; set => Profile.RecipientName = value; }
    [NotMapped] public string? Honorific { get => Profile.Honorific; set => Profile.Honorific = value; }
    [NotMapped] public string Side { get => Profile.Side; set => Profile.Side = value; }
    [NotMapped] public GuestGroupKind? Group { get => Profile.Group; set => Profile.Group = value ?? GuestGroupKind.OTHER; }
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
        if (count is < 0 or > 500) throw new ArgumentOutOfRangeException(nameof(count));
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
            Slots.Add(new InvitationSlot { Id = Guid.NewGuid(), InvitationId = Id, WeddingId = WeddingId, PartyId = PartyId, Position = ++position });
    }
    public string? InvitationToken { get; set; }
    public string? GiftTransferCode { get; set; }
    public Guid? ThankYouIdentityId { get; set; }
    public DateTimeOffset? HandDeliveredAt { get; set; }
    public Guid? HandDeliveredBy { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
}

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
    [NotMapped] public string? Phone => PartyContacts.FirstPhone(Members);
    [NotMapped] public string? Email => PartyContacts.FirstEmail(Members);
    [NotMapped] public string? Note { get => Profile.Note; set => Profile.Note = value; }
    public List<Guest> Members { get; set; } = [];
    public int AdditionalGuestAllowance { get; set; }
    [NotMapped] public int NamedGuestCount => Members.Count(p => p.ArchivedAt == null);

    [NotMapped] public int ExpectedPeople => NamedGuestCount;

    public string? InvitationToken { get; set; }
    public string? GiftTransferCode { get; set; }
    public Guid? ThankYouIdentityId { get; set; }
    public DateTimeOffset? HandDeliveredAt { get; set; }
    public Guid? HandDeliveredBy { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
}

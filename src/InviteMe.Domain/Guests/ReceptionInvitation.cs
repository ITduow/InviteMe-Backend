using System.ComponentModel.DataAnnotations.Schema;

namespace InviteMe.Domain.Guests;

public static class InvitationDeliveryPreference
{
    public const string Unassigned = "UNASSIGNED";
    public const string Online = "ONLINE";
    public const string Printed = "PRINTED";
    public const string Both = "BOTH";

    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
    {
        Unassigned,
        Online,
        Printed,
        Both
    };

    public static bool IsValid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Allowed.Contains(value.Trim().ToUpperInvariant());

    public static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Unassigned : value.Trim().ToUpperInvariant();
}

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
    /// <summary>Total guest-added companions already auto-approved under the reception's plus-one limit.</summary>
    public int AutoApprovedExtraCount { get; set; }
    [NotMapped] public int NamedGuestCount => Members.Count(p => p.ArchivedAt == null);

    [NotMapped] public int ExpectedPeople => NamedGuestCount;

    public string? InvitationToken { get; set; }
    public string? GiftTransferCode { get; set; }
    public Guid? ThankYouIdentityId { get; set; }
    public string DeliveryPreference { get; set; } = InvitationDeliveryPreference.Unassigned;
    public DateTimeOffset? PrintedExportedAt { get; set; }
    public Guid? PrintedExportedBy { get; set; }
    public DateTimeOffset? LinkSharedAt { get; set; }
    public Guid? LinkSharedBy { get; set; }
    public DateTimeOffset? HandDeliveredAt { get; set; }
    public Guid? HandDeliveredBy { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
}

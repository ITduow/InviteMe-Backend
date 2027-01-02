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
    public string? PartyName { get; set; }
    [NotMapped] public string RecipientName => InvitationProfile.DisplayName(Members, PartyName);
    [NotMapped] public string? Honorific => InvitationProfile.DisplayHonorific(Members);
    [NotMapped] public string Side => InvitationProfile.SharedSide(Members);
    [NotMapped] public GuestGroupKind? Group => InvitationProfile.SharedGroup(Members);
    [NotMapped] public string? Phone => InvitationProfile.FirstPhone(Members);
    [NotMapped] public string? Email => InvitationProfile.FirstEmail(Members);
    [NotMapped] public string? Note => InvitationProfile.SingleNote(Members);
    public List<Guest> Members { get; set; } = [];
    /// <summary>Per-invitation self-add companion limit override. Null inherits the reception's default limit.</summary>
    public int? AdditionalGuestLimitOverride { get; set; }
    [NotMapped] public int NamedGuestCount => Members.Count(p => p.ArchivedAt == null);
    [NotMapped] public int UsedAdditionalGuestCount => Members.Count(p => p.ArchivedAt == null && p.Origin == GuestOrigin.GuestPlusOne);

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
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

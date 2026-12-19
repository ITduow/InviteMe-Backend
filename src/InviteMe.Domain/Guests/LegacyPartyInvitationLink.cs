namespace InviteMe.Domain.Guests;

/// <summary>
/// Compatibility mapping for legacy shared Party.InvitationToken links that spanned
/// multiple ReceptionInvitations before Sprint 3 split each Party per Reception.
/// Locks the legacy token strictly to its original ReceptionInvitations (never exposing
/// receptions created later) and maps canonical roster GuestIds to local Party GuestIds.
/// </summary>
public sealed class LegacyPartyInvitationLink
{
    public Guid Id { get; set; }
    public string Token { get; set; } = "";
    public Guid WeddingId { get; set; }
    public Guid OriginalPartyId { get; set; }
    public Guid ReceptionInvitationId { get; set; }
    public Guid LocalPartyId { get; set; }
    public string GuestIdMapJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

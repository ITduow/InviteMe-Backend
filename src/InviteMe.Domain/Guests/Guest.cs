namespace InviteMe.Domain.Guests;

public sealed class Guest
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid PartyId { get; set; }
    public string FullName { get; set; } = "";
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
}

namespace InviteMe.Domain.Guests;

/// <summary>One shared invitation. Personal data belongs to Guest.</summary>
public sealed class Party
{
    public Guid Id { get; set; }
    public Guid WeddingId { get; set; }
    public Guid? ReceptionId { get; set; }
    // Optional organizer label, independent of recipient and delivery details.
    public string? Name { get; set; }
    public ICollection<Guest> Members { get; } = new List<Guest>();
    // Read projections for group lists, printing and single-destination integrations.
    // Never use these fields to select a member or route an invitation.
    public string RecipientName { get; set; } = "";
    public string? Honorific { get; set; }
    public string Side { get; set; } = "UNSPECIFIED";
    public GuestGroupKind Group { get; set; } = GuestGroupKind.OTHER;
    public string? Note { get; set; }
    public string? InvitationToken { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset? ArchivedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class PartyContacts
{
    public static string? FirstEmail(IEnumerable<Guest> members) =>
        members.Where(m => m.ArchivedAt == null && !string.IsNullOrWhiteSpace(m.Email))
            .OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id)
            .Select(m => m.Email!.Trim()).FirstOrDefault();

    public static string? FirstPhone(IEnumerable<Guest> members) =>
        members.Where(m => m.ArchivedAt == null && !string.IsNullOrWhiteSpace(m.Phone))
            .OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id)
            .Select(m => m.Phone!.Trim()).FirstOrDefault();

    public static string? UniqueEmail(IEnumerable<Guest> members) =>
        Unique(members.Where(m => m.ArchivedAt == null).Select(m => m.Email));

    public static string? UniquePhone(IEnumerable<Guest> members) =>
        Unique(members.Where(m => m.ArchivedAt == null).Select(m => m.Phone));

    public static string? Unique(IEnumerable<string?> values)
    {
        var distinct = values.Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToArray();
        return distinct.Length == 1 ? distinct[0] : null;
    }
}

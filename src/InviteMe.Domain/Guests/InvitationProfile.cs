namespace InviteMe.Domain.Guests;

/// <summary>
/// Single source of truth projections derived from an invitation's active Guest members.
/// Representative order is always (InvitationOrder, Id) matching PartyContacts.
/// </summary>
public static class InvitationProfile
{
    public static Guest[] ActiveMembers(IEnumerable<Guest> members) =>
        members.Where(m => m.ArchivedAt == null)
            .OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id)
            .ToArray();

    public static Guest? Representative(IEnumerable<Guest> members) =>
        ActiveMembers(members).FirstOrDefault();

    public static string DisplayName(IEnumerable<Guest> members, string? partyName = null)
    {
        if (!string.IsNullOrWhiteSpace(partyName))
            return partyName.Trim();
        var active = ActiveMembers(members);
        if (active.Length == 0) return "";
        var label = string.Join(" & ", active.Select(m => m.FullName).Order(StringComparer.Ordinal));
        return label.Length <= 150 ? label : $"Nhóm {active.Length} khách";
    }

    public static string? FirstHonorific(IEnumerable<Guest> members) =>
        ActiveMembers(members)
            .Where(m => !string.IsNullOrWhiteSpace(m.Honorific))
            .Select(m => m.Honorific!.Trim())
            .FirstOrDefault();

    public static string? FirstPhone(IEnumerable<Guest> members) => PartyContacts.FirstPhone(members);

    public static string? FirstEmail(IEnumerable<Guest> members) => PartyContacts.FirstEmail(members);

    public static string SharedSide(IEnumerable<Guest> members)
    {
        var active = ActiveMembers(members);
        if (active.Length == 0) return "UNSPECIFIED";
        var first = active[0].Side;
        return active.All(m => m.Side == first) ? first : "UNSPECIFIED";
    }

    public static GuestGroupKind SharedGroup(IEnumerable<Guest> members)
    {
        var active = ActiveMembers(members);
        if (active.Length == 0) return GuestGroupKind.OTHER;
        var first = active[0].Group;
        return active.All(m => m.Group == first) ? first : GuestGroupKind.OTHER;
    }

    public static string? SingleNote(IEnumerable<Guest> members)
    {
        var active = ActiveMembers(members);
        return active.Length == 1 ? active[0].Note : null;
    }
}

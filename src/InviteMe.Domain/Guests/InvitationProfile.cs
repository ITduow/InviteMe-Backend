namespace InviteMe.Domain.Guests;

public sealed record InvitationMemberContact(
    Guid GuestId,
    string FullName,
    string? Honorific,
    string? Phone,
    string? Email);

public sealed record InvitationCoverRecipient(
    string RecipientName,
    string? Honorific,
    IReadOnlyList<string> Honorifics);

/// <summary>
/// Single source of truth projections derived from an invitation's active Guest members.
/// Representative order is always (InvitationOrder, Id) matching PartyContacts.
/// For messaging, use RecipientForChannel so name, honorific, and contact always come from the same person.
/// </summary>
public static class InvitationProfile
{
    private const int MaxCoverNameLength = 150;

    public static Guest[] ActiveMembers(IEnumerable<Guest> members) =>
        members.Where(m => m.ArchivedAt == null)
            .OrderBy(m => m.InvitationOrder).ThenBy(m => m.Id)
            .ToArray();

    public static Guest? Representative(IEnumerable<Guest> members) =>
        ActiveMembers(members).FirstOrDefault();

    public static InvitationMemberContact? RecipientForChannel(IEnumerable<Guest> members, string? channel = null)
    {
        var active = ActiveMembers(members);
        if (active.Length == 0) return null;

        Guest? chosen = channel?.Trim().ToUpperInvariant() switch
        {
            "SMS" => active.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Phone)),
            "EMAIL" => active.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Email)),
            _ => active.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Email) || !string.IsNullOrWhiteSpace(m.Phone))
                 ?? active[0],
        };

        if (chosen is null) return null;
        return new InvitationMemberContact(
            chosen.Id,
            chosen.FullName.Trim(),
            string.IsNullOrWhiteSpace(chosen.Honorific) ? null : chosen.Honorific.Trim(),
            string.IsNullOrWhiteSpace(chosen.Phone) ? null : chosen.Phone.Trim(),
            string.IsNullOrWhiteSpace(chosen.Email) ? null : chosen.Email.Trim());
    }

    /// <summary>Everyone on the invitation, the person invited first in front.</summary>
    public static string DisplayName(IEnumerable<Guest> members, string? partyName = null)
    {
        var active = ActiveMembers(members);
        if (active.Length == 0)
            return string.IsNullOrWhiteSpace(partyName) ? "" : partyName.Trim();
        return JoinedNames(active) ?? $"Nhóm {active.Length} khách";
    }

    /// <summary>How the whole invitation is addressed: the honorific everyone on it shares, never one person's in front of several names.</summary>
    public static string? DisplayHonorific(IEnumerable<Guest> members)
    {
        var active = ActiveMembers(members);
        var honorifics = active.Select(m => (m.Honorific ?? "").Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
        return honorifics is [{ Length: > 0 } shared] && JoinedNames(active) is not null ? shared : null;
    }

    private static string? JoinedNames(Guest[] active) =>
        string.Join(" & ", active.Select(m => m.FullName)) is { Length: <= MaxCoverNameLength } names ? names : null;

    public static string? FirstHonorific(IEnumerable<Guest> members) =>
        ActiveMembers(members)
            .Where(m => !string.IsNullOrWhiteSpace(m.Honorific))
            .Select(m => m.Honorific!.Trim())
            .FirstOrDefault();

    /// <summary>
    /// Who the invitation, online or on paper, is addressed to. Everyone on it is named, each with their own honorific, and the person
    /// who opened their own link (<paramref name="forGuestId"/>) comes first. PartyName is the couple's private label and
    /// may hold an outdated name, so it is printed only when it is itself a way to address a household.
    /// </summary>
    public static InvitationCoverRecipient ResolveCoverRecipient(IEnumerable<Guest> members, string? partyName, Guid? forGuestId = null)
    {
        var active = ActiveMembers(members).OrderByDescending(m => m.Id == forGuestId).ToArray();
        var honorifics = active.Select(m => m.Honorific?.Trim()).OfType<string>().Where(h => h.Length > 0)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var label = partyName?.Trim() ?? "";
        if (active.Length == 0 || IsHouseholdName(label)) return new(label, null, honorifics);
        if (DisplayHonorific(active) is { } shared) return new(JoinedNames(active)!, shared, honorifics);
        var names = string.Join(" & ", active.Select(Titled));
        // Too many people to list: only then does the person in front stand for the others.
        if (names.Length <= MaxCoverNameLength) return new(names, null, honorifics);
        var front = $"{Titled(active[0])} & người thân";
        return new(front.Length <= MaxCoverNameLength ? front : active[0].FullName, null,
            string.IsNullOrWhiteSpace(active[0].Honorific) ? [] : [active[0].Honorific!.Trim()]);
    }

    /// <summary>Someone is printed with a bare name, because the couple has not chosen how to address them.</summary>
    public static bool MissingHonorific(IEnumerable<Guest> members, string? partyName) =>
        !IsHouseholdName(partyName?.Trim() ?? "") && ActiveMembers(members).Any(m => string.IsNullOrWhiteSpace(m.Honorific));

    private static string Titled(Guest member) =>
        string.IsNullOrWhiteSpace(member.Honorific) ? member.FullName : $"{member.Honorific.Trim().ToLowerInvariant()} {member.FullName}";

    private static bool IsHouseholdName(string label) =>
        label.StartsWith("gia đình ", StringComparison.OrdinalIgnoreCase) || label.StartsWith("vợ chồng ", StringComparison.OrdinalIgnoreCase);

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

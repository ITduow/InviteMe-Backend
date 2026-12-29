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
    bool HasCompanions);

/// <summary>
/// Single source of truth projections derived from an invitation's active Guest members.
/// Representative order is always (InvitationOrder, Id) matching PartyContacts.
/// For messaging, use RecipientForChannel so name, honorific, and contact always come from the same person.
/// </summary>
public static class InvitationProfile
{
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
        string.Join(" & ", active.Select(m => m.FullName)) is { Length: <= 150 } names ? names : null;

    public static string? FirstHonorific(IEnumerable<Guest> members) =>
        ActiveMembers(members)
            .Where(m => !string.IsNullOrWhiteSpace(m.Honorific))
            .Select(m => m.Honorific!.Trim())
            .FirstOrDefault();

    /// <summary>
    /// Resolves who the invitation cover addresses:
    /// 1) Explicit custom PartyName set by the couple (never adds Honorific or companion suffix).
    /// 2) When ?for={guestId} matches an active member of this invitation, that member's Honorific + FullName.
    /// 3) Fallback to the first active member ordered by (InvitationOrder, Id).
    /// HasCompanions is true only when PartyName is null and the invitation has more than one active member.
    /// </summary>
    public static InvitationCoverRecipient ResolveCoverRecipient(
        IEnumerable<Guest> members,
        string? partyName,
        Guid? forGuestId = null)
    {
        if (!string.IsNullOrWhiteSpace(partyName))
            return new InvitationCoverRecipient(partyName.Trim(), null, false);

        var active = ActiveMembers(members);
        if (active.Length == 0)
            return new InvitationCoverRecipient("", null, false);

        var chosen = forGuestId.HasValue
            ? active.FirstOrDefault(m => m.Id == forGuestId.Value) ?? active[0]
            : active[0];

        var honorific = string.IsNullOrWhiteSpace(chosen.Honorific) ? null : chosen.Honorific.Trim();
        return new InvitationCoverRecipient(chosen.FullName.Trim(), honorific, active.Length > 1);
    }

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

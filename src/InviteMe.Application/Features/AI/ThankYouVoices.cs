using System.Text.RegularExpressions;
using InviteMe.Application.Features.Invitations;
using InviteMe.Domain.AI;

namespace InviteMe.Application.Features.AI;

// Thank-you letters reuse the invitation wording table, so both speak to a guest the same way.
public static class ThankYouVoices
{
    public static string? ResolveHonorific(string? memberHonorific, string? partyHonorific) =>
        NonEmpty(memberHonorific) ?? NonEmpty(partyHonorific);

    public static ThankYouVoice For(IReadOnlyList<WordingPreset> presets, string recipientName, string? recipientHonorific)
    {
        var name = InvitationWording.Clean(recipientName);
        var honorific = string.IsNullOrWhiteSpace(recipientHonorific) ? "" : InvitationWording.Clean(recipientHonorific);
        // Letters are plain text; an honorific that is not would block the whole batch.
        if (honorific.IndexOfAny(['{', '}', '<', '>']) >= 0) honorific = "";
        var couple = Couple(presets, honorific) ?? Couple(InvitationWording.Defaults(), honorific)
            ?? BuiltInCoupleFallback(honorific)
            ?? NonEmpty(presets.FirstOrDefault(p => p.IsDefault)?.SenderPronoun) ?? ThankYouVoice.FriendCouple;
        if (honorific.Length == 0) return new(name, ThankYouVoice.FriendGuest, couple);
        var alreadyNamed = name.StartsWith(honorific + " ", StringComparison.CurrentCultureIgnoreCase);
        return new(alreadyNamed ? name : $"{ThankYouPronouns.Capitalize(honorific)} {name}", honorific.ToLowerInvariant(), couple);
    }

    private static string? BuiltInCoupleFallback(string honorific)
    {
        if (honorific.Length == 0) return null;
        foreach (var candidate in Regex.Split(honorific, @"[^\p{L}\p{M}]+").Prepend(honorific).Where(x => x.Length > 0))
        {
            if (InvitationWording.HonorificKey(candidate) == "EM") return "anh chị";
        }
        return null;
    }

    private static string? Couple(IReadOnlyList<WordingPreset> presets, string honorific)
    {
        if (honorific.Length == 0) return null;
        // "Cô chú" or "Anh/Chị" is not in the table as such: its first known word decides.
        foreach (var candidate in Regex.Split(honorific, @"[^\p{L}\p{M}]+").Prepend(honorific).Where(x => x.Length > 0))
        {
            var key = InvitationWording.HonorificKey(candidate);
            var preset = presets.FirstOrDefault(p => p.Honorifics.Any(h => InvitationWording.HonorificKey(h) == key));
            if (NonEmpty(preset?.SenderPronoun) is { } pronoun) return pronoun;
        }
        return null;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

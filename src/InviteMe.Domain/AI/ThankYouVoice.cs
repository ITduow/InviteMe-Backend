using System.Text.RegularExpressions;

namespace InviteMe.Domain.AI;

// How one letter speaks: the guest's name with honorific, what the text calls them, and what the couple call themselves.
public sealed record ThankYouVoice(string Name, string GuestPronoun, string CouplePronoun)
{
    public const string FriendGuest = "bạn";
    public const string FriendCouple = "chúng mình";
    public static ThankYouVoice Plain(string name) => new(name, FriendGuest, FriendCouple);
}

public static class ThankYouPronouns
{
    public const string Guest = "{{GuestPronoun}}";
    public const string Couple = "{{CouplePronoun}}";

    private static readonly Regex Token = new(@"\{\{(\w+)\}\}", RegexOptions.CultureInvariant);
    // Same rules as the web editor (thank-you-pronouns.ts); "bạn bè", "các bạn"… do not address the reader.
    private static readonly Regex CoupleWords = new(
        @"(?<!\p{L})(?:chúng mình|chúng tôi|chúng em|chúng cháu|chúng con|tụi mình)(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex GuestWords = new(
        @"(?<!\p{L})(?:anh/chị|anh chị(?!\s+em(?!\p{L}))|(?<!(?:các|những|người|tình|đôi|cô)\s)bạn(?!\s+(?:bè|đời|thân|học|hữu|gái|trai)(?!\p{L})))(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Strip(string text) =>
        text.Replace(Guest, "", StringComparison.Ordinal).Replace(Couple, "", StringComparison.Ordinal);

    // Turns fixed "bạn" / "chúng mình" into the per-guest blanks.
    public static string FromFixedWords(string text) => GuestWords.Replace(CoupleWords.Replace(text, Couple), Guest);

    // Speaks to this guest in a text written with the neutral "bạn" / "chúng mình"; a friend reads it as it was written.
    public static string Address(string text, ThankYouVoice voice) =>
        FillForVoice(text, voice, new Dictionary<string, string>());

    // Adapts both explicit pronoun tokens and any fixed neutral pronouns ("bạn", "chúng mình", ...) for non-friend voices.
    public static string FillForVoice(string text, ThankYouVoice voice, IReadOnlyDictionary<string, string> others)
    {
        var source = voice.GuestPronoun == ThankYouVoice.FriendGuest && voice.CouplePronoun == ThankYouVoice.FriendCouple
            ? text
            : FromFixedWords(text);
        return Fill(source, voice, others);
    }

    public static string Capitalize(string value) => value.Length == 0 ? value : char.ToUpper(value[0], Vietnamese) + value[1..];
    private static readonly System.Globalization.CultureInfo Vietnamese = System.Globalization.CultureInfo.GetCultureInfo("vi-VN");

    // One pass, so text coming from guest data is never read as a placeholder.
    public static string Fill(string text, ThankYouVoice voice, IReadOnlyDictionary<string, string> others) =>
        Token.Replace(text, match => match.Value switch
        {
            Guest => InSentence(text, match.Index, voice.GuestPronoun),
            Couple => InSentence(text, match.Index, voice.CouplePronoun),
            _ => others.TryGetValue(match.Value, out var value) ? value : match.Value
        });

    private static string InSentence(string text, int index, string word)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (text[i] is '\n' or '\r' or '.' or '!' or '?' or '…') return Capitalize(word);
            if (!char.IsWhiteSpace(text[i])) return word;
        }
        return Capitalize(word);
    }
}

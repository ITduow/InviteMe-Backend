using System.Text.RegularExpressions;

namespace InviteMe.Application.Features.Guests.Planning;

/// <summary>Comparison keys never modify persisted contact details.</summary>
public static class PlanningImportMatching
{
    /// <summary>The same people make the same key, whoever of them is named first ("An & Bình", "Bình & An").</summary>
    public static string NameKey(string? value) => string.Join(" & ", PlanningText.Key(value).Split(" & ").Order(StringComparer.Ordinal));
    public static string EmailKey(string? value) => (value ?? "").Trim().ToLowerInvariant();
    public static string PhoneKey(string? value)
    {
        if (!PlanningText.ValidPhone(value) || string.IsNullOrWhiteSpace(value)) return "";
        var digits = Regex.Replace(value, "[^0-9]", "");
        if (digits.StartsWith("00")) digits = digits[2..];
        if (Regex.IsMatch(digits, @"^840[35789][0-9]{8}$")) return "+84" + digits[3..];
        if (Regex.IsMatch(digits, @"^0[35789][0-9]{8}$")) return "+84" + digits[1..];
        if (Regex.IsMatch(digits, @"^84[35789][0-9]{8}$")) return "+" + digits;
        if (Regex.IsMatch(digits, @"^[35789][0-9]{8}$")) return "+84" + digits;
        if (Regex.IsMatch(digits, @"^02[0-9]{8,9}$")) return "+84" + digits[1..];
        if (Regex.IsMatch(digits, @"^842[0-9]{8,9}$")) return "+" + digits;
        return value.Trim().StartsWith('+') ? "+" + digits : digits;
    }
}

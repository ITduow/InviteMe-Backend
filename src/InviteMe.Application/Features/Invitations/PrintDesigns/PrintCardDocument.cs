using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace InviteMe.Application.Features.Invitations.PrintDesigns;

/// <summary>Paper sizes in millimetres. Panels are listed left to right as seen on each face of the unfolded sheet.</summary>
public sealed record PrintCardFormat(string CardType, string Size, double Height, double[] SharedPanels, double[] PersonalPanels)
{
    public const double SafeMargin = 5;
    public const double MinQrSize = 25;

    public static readonly IReadOnlyList<PrintCardFormat> All =
    [
        Flat(120, 170), Flat(150, 150), Flat(120, 180),
        Bifold(120, 170), Bifold(150, 150), Bifold(120, 180),
        Trifold(120, 170), Trifold(120, 180)
    ];

    public double Width => SharedPanels.Sum();
    public static PrintCardFormat? Find(string? cardType, string? size) =>
        All.FirstOrDefault(f => f.CardType == cardType && f.Size == size);

    private static PrintCardFormat Flat(int w, int h) => new("FLAT", $"{w}x{h}", h, [w], [w]);
    private static PrintCardFormat Bifold(int w, int h) => new("BIFOLD", $"{w}x{h}", h, [w, w], [w, w]);
    /// <summary>Two full pages and a narrow flap. The page folded inside is 2 mm narrower, otherwise the closed card bulges.</summary>
    private static PrintCardFormat Trifold(int w, int h) => new("TRIFOLD", $"{w}x{h}", h, [40, w, w - 2], [w - 2, w, 40]);
}

public sealed record PrintCardBackground(string Color, string? Src = null, double? Opacity = null);

/// <summary>One block on the sheet. x, y, width and height are millimetres from the top left of the trimmed sheet.</summary>
public sealed record PrintCardItem(
    string Id, string Type, double X, double Y, double Width, double Height, double Rotation = 0,
    string? Text = null, string? Field = null, string? Font = null, double? FontSize = null, string? Color = null,
    string? Align = null, bool? Bold = null, bool? Italic = null, bool? Uppercase = null, double? LineHeight = null,
    string? Src = null, string? Fit = null, double? Opacity = null, bool? FlipX = null,
    string? Shape = null, string? Fill = null, string? Stroke = null, double? StrokeWidth = null,
    string? Role = null, double? Radius = null);

public sealed record PrintCardSide(PrintCardBackground Background, PrintCardItem[] Items);
public sealed record PrintCardSides(PrintCardSide Shared, PrintCardSide Personal);

/// <summary>
/// The couple's paper card. The shared side is the outside and may show the guest's name; codes are only allowed on the personal side.
/// </summary>
public sealed partial record PrintCardDocument(int Version, string CardType, string Size, PrintCardSides Sides)
{
    public const string CheckInQr = "checkInQr";
    public const string GiftQr = "giftQr";
    public const string GuestName = "guestName";
    public const string Wording = "wording";
    public const int MaxItemsPerSide = 100;

    private const double Tolerance = 0.05;
    private static readonly string[] Types = ["text", "field", "image", "shape", GuestName, Wording, CheckInQr, GiftQr];
    private static readonly string[] Fields = ["couple", "initials", "invitationTitle", "date", "time", "dateTime", "timeWords", "weekday", "day", "month", "dayMonth", "year", "lunarDate", "venueName", "venueAddress"];
    private static readonly string[] Fonts = ["Be Vietnam Pro", "EB Garamond", "Great Vibes", "Noto Serif"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [JsonIgnore] public PrintCardFormat Format => PrintCardFormat.Find(CardType, Size)!;
    [JsonIgnore] public IEnumerable<string> GiftRoles => Sides.Personal.Items.Where(i => i.Type == GiftQr).Select(i => i.Role!).Distinct();
    [JsonIgnore]
    public IEnumerable<string> MediaSources => new[] { Sides.Shared, Sides.Personal }
        .SelectMany(s => s.Items.Select(i => i.Src).Append(s.Background.Src)).OfType<string>().Distinct();

    public string Serialize() => JsonSerializer.Serialize(this, Json);
    public static PrintCardDocument Read(string json) => JsonSerializer.Deserialize<PrintCardDocument>(json, Json)!;

    /// <summary>Checks the shape of the document. A draft may still have <see cref="BlockingIssues"/>.</summary>
    public static bool TryParse(JsonElement input, out PrintCardDocument? document)
    {
        document = null;
        PrintCardDocument? parsed;
        try { parsed = input.Deserialize<PrintCardDocument>(Json); }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException) { return false; }
        if (parsed is not { Version: 1, Sides: { Shared: not null, Personal: not null } } ||
            PrintCardFormat.Find(parsed.CardType, parsed.Size) is null ||
            !ValidSide(parsed.Sides.Shared) || !ValidSide(parsed.Sides.Personal))
            return false;
        var ids = parsed.Sides.Shared.Items.Concat(parsed.Sides.Personal.Items).Select(i => i.Id).ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) return false;
        document = parsed;
        return true;
    }

    /// <summary>Problems that make the printed card unusable. The editor shows the same codes.</summary>
    public IReadOnlyList<string> BlockingIssues()
    {
        var issues = new List<string>();
        var personal = Sides.Personal.Items;
        if (personal.All(i => i.Type != CheckInQr)) issues.Add("MISSING_CHECKIN_QR");
        if (personal.Concat(Sides.Shared.Items).All(i => i.Type != GuestName)) issues.Add("MISSING_GUEST_NAME");
        if (Sides.Shared.Items.Any(IsQr)) issues.Add("GUEST_BLOCK_ON_SHARED_SIDE");
        if (personal.Where(i => i.Type == GiftQr).GroupBy(i => i.Role).Any(g => g.Count() > 1) ||
            personal.Count(i => i.Type == CheckInQr) > 1) issues.Add("DUPLICATE_QR");

        foreach (var qr in personal.Where(IsQr))
        {
            if (qr.Width < PrintCardFormat.MinQrSize - Tolerance) issues.Add("QR_TOO_SMALL");
            if (Math.Abs(qr.Rotation) > 0.01) issues.Add("QR_ROTATED");
            if (!InsideOnePanel(qr, Format.PersonalPanels)) issues.Add("QR_OUTSIDE_SAFE_AREA");
            if (personal.Any(other => other.Id != qr.Id && (IsQr(other) || IsText(other)) && Overlaps(qr, other)))
                issues.Add("QR_OVERLAPPED");
        }
        if (CrossesFold(Sides.Shared.Items, Format.SharedPanels) || CrossesFold(personal, Format.PersonalPanels))
            issues.Add("TEXT_CROSSES_FOLD");
        return issues.Distinct().ToArray();
    }

    /// <summary>Space below the code for its caption, so the two codes can never be printed without their names.</summary>
    public static double CaptionHeight(string type) => type == GiftQr ? 13 : 6;

    private static bool IsQr(PrintCardItem item) => item.Type is CheckInQr or GiftQr;
    private static bool IsText(PrintCardItem item) => item.Type is "text" or "field" or GuestName or Wording;

    private static (double Left, double Top, double Right, double Bottom) Bounds(PrintCardItem i)
    {
        var angle = i.Rotation * Math.PI / 180;
        var w = Math.Abs(i.Width * Math.Cos(angle)) + Math.Abs(i.Height * Math.Sin(angle));
        var h = Math.Abs(i.Width * Math.Sin(angle)) + Math.Abs(i.Height * Math.Cos(angle));
        var (cx, cy) = (i.X + i.Width / 2, i.Y + i.Height / 2);
        return (cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);
    }

    private static bool Overlaps(PrintCardItem a, PrintCardItem b)
    {
        var (x, y) = (Bounds(a), Bounds(b));
        return x.Left < y.Right - Tolerance && y.Left < x.Right - Tolerance && x.Top < y.Bottom - Tolerance && y.Top < x.Bottom - Tolerance;
    }

    private bool InsideOnePanel(PrintCardItem item, double[] panels)
    {
        var b = Bounds(item);
        const double safe = PrintCardFormat.SafeMargin - Tolerance;
        if (b.Top < safe || b.Bottom > Format.Height - safe) return false;
        var left = 0d;
        foreach (var panel in panels)
        {
            if (b.Left >= left + safe && b.Right <= left + panel - safe) return true;
            left += panel;
        }
        return false;
    }

    private static bool CrossesFold(IEnumerable<PrintCardItem> items, double[] panels)
    {
        var folds = new List<double>();
        var x = 0d;
        foreach (var panel in panels[..^1]) folds.Add(x += panel);
        return items.Where(IsText).Select(Bounds).Any(b => folds.Any(f => b.Left < f - Tolerance && b.Right > f + Tolerance));
    }

    private static bool ValidSide(PrintCardSide side) =>
        side is { Background: not null, Items: { Length: <= MaxItemsPerSide } } && Colour(side.Background.Color) &&
        Between(side.Background.Opacity, 0, 1) && Source(side.Background.Src) && side.Items.All(i => i is not null && ValidItem(i));

    private static bool ValidItem(PrintCardItem i) =>
        i.Id is { Length: >= 1 and <= 64 } && Types.Contains(i.Type) &&
        Between(i.X, -400, 700) && Between(i.Y, -400, 700) && Between(i.Width, 0.2, 700) && Between(i.Height, 0.2, 700) &&
        Between(i.Rotation, -360, 360) && (i.Text?.Length ?? 0) <= 2000 && Between(i.FontSize, 4, 200) &&
        Between(i.LineHeight, 0.8, 3) && Between(i.Opacity, 0, 1) && Between(i.StrokeWidth, 0, 20) && Between(i.Radius, 0, 350) &&
        (i.Color is null || Colour(i.Color)) && (i.Fill is null or "transparent" || Colour(i.Fill)) && (i.Stroke is null || Colour(i.Stroke)) &&
        (i.Font is null || Fonts.Contains(i.Font)) && i.Align is null or "left" or "center" or "right" && i.Fit is null or "cover" or "contain" &&
        i.Type switch
        {
            "text" => i.Text is not null,
            "field" => Fields.Contains(i.Field),
            "image" => i.Src is not null && Source(i.Src) && i.Shape is null or "rect" or "ellipse" or "arch",
            "shape" => i.Shape is "rect" or "ellipse" or "line",
            GiftQr => i.Role is "BRIDE" or "GROOM" && Caption(i),
            CheckInQr => Caption(i),
            _ => true
        };

    private static bool Caption(PrintCardItem i) => Math.Abs(i.Height - i.Width - CaptionHeight(i.Type)) <= 0.5;
    private static bool Between(double? value, double min, double max) => value is null || double.IsFinite(value.Value) && value >= min && value <= max;
    private static bool Colour(string? value) => value is not null && ColourPattern().IsMatch(value);
    private static bool Source(string? value) => value is null || value.Length is > 0 and <= 1000;

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColourPattern();
}

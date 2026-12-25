using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Application.Features.Invitations.PrintDesigns;

namespace InviteMe.UnitTests;

public sealed class PrintCardDocumentTests
{
    internal static JsonObject Item(string id, string type, double x, double y, double w, double h) =>
        new() { ["id"] = id, ["type"] = type, ["x"] = x, ["y"] = y, ["width"] = w, ["height"] = h };

    /// <summary>A valid bifold: name on the left panel, both codes on the right panel.</summary>
    internal static JsonObject Card(string type = "BIFOLD", string size = "120x170", bool gift = false)
    {
        var panel = type == "FLAT" ? 0 : 120;
        var personal = new JsonArray(Item("name", "guestName", 10, 10, 100, 15), Item("qr", "checkInQr", panel + 10, 100, 30, 36));
        if (gift)
        {
            var qr = Item("gift", "giftQr", panel + 60, 100, 30, 43);
            qr["role"] = "GROOM";
            personal.Add(qr);
        }
        return new()
        {
            ["version"] = 1, ["cardType"] = type, ["size"] = size,
            ["sides"] = new JsonObject
            {
                ["shared"] = new JsonObject { ["background"] = new JsonObject { ["color"] = "#ffffff" }, ["items"] = new JsonArray() },
                ["personal"] = new JsonObject { ["background"] = new JsonObject { ["color"] = "#ffffff" }, ["items"] = personal }
            }
        };
    }

    private static JsonArray Items(JsonObject card, string side = "personal") => card["sides"]![side]!["items"]!.AsArray();
    private static JsonObject Find(JsonObject card, string id) => Items(card).Single(i => (string)i!["id"]! == id)!.AsObject();
    private static PrintCardDocument? Parse(JsonObject card) =>
        PrintCardDocument.TryParse(JsonSerializer.SerializeToElement(card), out var parsed) ? parsed : null;

    [Theory]
    [InlineData("FLAT", "120x170", 120, 1)]
    [InlineData("BIFOLD", "120x170", 240, 2)]
    [InlineData("BIFOLD", "150x150", 300, 2)]
    [InlineData("TRIFOLD", "120x170", 278, 3)]
    public void SheetSizesMatchThePaper(string type, string size, double width, int panels)
    {
        var format = PrintCardFormat.Find(type, size)!;
        Assert.Equal(width, format.Width);
        Assert.Equal(width, format.PersonalPanels.Sum());
        Assert.Equal(panels, format.SharedPanels.Length);
        // Turning the sheet sideways mirrors the panel order.
        Assert.Equal(format.SharedPanels.Reverse(), format.PersonalPanels);
    }

    [Fact]
    public void CompleteCardHasNoIssuesAndSurvivesStorage()
    {
        var card = Parse(Card(gift: true))!;
        Assert.Empty(card.BlockingIssues());
        Assert.Equal(["GROOM"], card.GiftRoles);
        Assert.Empty(PrintCardDocument.Read(card.Serialize()).BlockingIssues());
    }

    public static TheoryData<string, Action<JsonObject>> Broken => new()
    {
        { "MISSING_CHECKIN_QR", c => Items(c).RemoveAt(1) },
        { "MISSING_GUEST_NAME", c => Items(c).RemoveAt(0) },
        { "GUEST_BLOCK_ON_SHARED_SIDE", c => Items(c, "shared").Add(Item("q9", "checkInQr", 10, 10, 30, 36)) },
        { "DUPLICATE_QR", c => Items(c).Add(Item("qr2", "checkInQr", 160, 20, 30, 36)) },
        { "QR_TOO_SMALL", c => { Find(c, "qr")["width"] = 24; Find(c, "qr")["height"] = 30; } },
        { "QR_ROTATED", c => Find(c, "qr")["rotation"] = 5 },
        { "QR_OUTSIDE_SAFE_AREA", c => Find(c, "qr")["x"] = 122 },
        { "QR_OVERLAPPED", c => { Find(c, "name")["x"] = 125; Find(c, "name")["y"] = 100; } },
        { "TEXT_CROSSES_FOLD", c => Find(c, "name")["x"] = 60 },
    };

    [Theory, MemberData(nameof(Broken), DisableDiscoveryEnumeration = true)]
    public void EachPrintingProblemIsReported(string issue, Action<JsonObject> breakIt)
    {
        var card = Card();
        breakIt(card);
        Assert.Contains(issue, Parse(card)!.BlockingIssues());
    }

    public static TheoryData<Action<JsonObject>> Malformed => new()
    {
        c => c["version"] = 2,
        c => c["size"] = "999x1",
        c => c["extra"] = 1,
        c => Find(c, "qr")["height"] = 30, // no room for the caption
        c => Find(c, "name")["color"] = "red",
        c => Find(c, "name")["id"] = "qr",
        c => Find(c, "name")["type"] = "script",
        c => Items(c).Add(Item("g", "giftQr", 180, 100, 30, 43)), // no recipient
        c => Items(c).Add(null),
        c => c["sides"]!.AsObject().Remove("shared"),
    };

    [Theory, MemberData(nameof(Malformed), DisableDiscoveryEnumeration = true)]
    public void MalformedDocumentsAreRefused(Action<JsonObject> breakIt)
    {
        var card = Card();
        breakIt(card);
        Assert.Null(Parse(card));
    }
}

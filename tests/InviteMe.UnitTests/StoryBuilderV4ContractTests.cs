using System.Text.Json;
using System.Text.Json.Nodes;
using InviteMe.Application.Features.Weddings.Website;

namespace InviteMe.UnitTests;

public sealed class StoryBuilderV4ContractTests
{
    private static JsonObject Document() => JsonNode.Parse("""
    {
      "kind":"wedding-website","schemaVersion":4,"builderVersion":2,"templateKey":"garden",
      "navigationMode":"one-page","content":{},
      "appearance":{"paletteId":"blush","fontHeading":"Georgia","fontBody":"Georgia","motion":"off"},
      "pages":[{"id":"home","slug":"","title":"Trang chủ","isHome":true,"visible":true,"sections":[
        {"id":"hero-1","type":"hero","variant":"floral","visible":true,"content":{"title":"Minh & Lan","subtitle":"Ngày vui của chúng mình"},"bindings":[{"target":"heroImageUrl","source":"wedding.coverImageUrl","mode":"dynamic"}]},
        {"id":"events-1","type":"events","variant":"cards","visible":true,"content":{"title":"Sự kiện","events":[{"id":"main","title":"Lễ cưới","startsAt":"2026-11-28T10:30:00+07:00","timeZoneId":"Asia/Ho_Chi_Minh","venueName":"Nhà hàng","address":"TP. Hồ Chí Minh"}]}}
      ]}]
    }
    """)!.AsObject();

    [Fact]
    public void AcceptsValidOnePageDocument() => AssertValid(Document());

    [Theory]
    [InlineData(null)]
    [InlineData("GROOM")]
    [InlineData("BRIDE")]
    [InlineData("JOINT")]
    [InlineData("UNCLASSIFIED")]
    [InlineData("MAIN")]
    public void AcceptsReceptionTypeOnResolvedWebsiteEvents(string? receptionType)
    {
        var doc = Document();
        doc["pages"]![0]!["sections"]![1]!["content"]!["events"]![0]!["receptionType"] = receptionType;

        AssertValid(doc);
    }

    [Fact]
    public void AcceptsMultiPageDocumentWithIndependentSections()
    {
        var doc = Document();
        doc["navigationMode"] = "multi-page";
        doc["pages"]!.AsArray().Add(JsonNode.Parse("""
          {"id":"story","slug":"our-story","title":"Câu chuyện","isHome":false,"visible":true,"sections":[{"id":"story-hero","type":"hero","variant":"editorial","content":{"title":"Câu chuyện của chúng mình"}}]}
        """));
        AssertValid(doc);
    }

    [Fact]
    public void RejectsUnsafeSlugAndUnknownField()
    {
        var unsafeSlug = Document();
        unsafeSlug["pages"]![0]!["slug"] = "../admin";
        AssertInvalid(unsafeSlug);
        var unknown = Document();
        unknown["pages"]![0]!["unsupported"] = true;
        AssertInvalid(unknown);
    }

    [Fact]
    public void RejectsUnsafeSocialLinks()
    {
        var doc = Document();
        doc["content"]!["groom"] = JsonNode.Parse("""{"displayName":"Minh","social":{"facebook":"javascript:alert(1)"}}""");
        AssertInvalid(doc);
    }

    [Fact]
    public void ResolvesStaticSetupBindingOnlyWhenPublishing()
    {
        var doc = Document();
        var setup = new WebsiteBindingData("/media/covers/wedding.jpg", null, "Asia/Ho_Chi_Minh", null, null);
        doc["pages"]![0]!["sections"]![0]!["bindings"]![0]!["mode"] = "static";
        StoryBuilderV4Contract.ResolveBindings(doc, setup, "dynamic");
        Assert.Null(doc["pages"]![0]!["sections"]![0]!["content"]?["imageUrl"]);
        doc["pages"]![0]!["sections"]![0]!["bindings"]![0]!["mode"] = "static";
        StoryBuilderV4Contract.ResolveBindings(doc, setup, "static");
        Assert.Equal("/media/covers/wedding.jpg", doc["pages"]![0]!["sections"]![0]!["content"]!["imageUrl"]!.GetValue<string>());
    }

    [Fact]
    public void RejectsHeroAfterFirstAndDuplicateSectionIds()
    {
        var order = Document();
        order["pages"]![0]!["sections"]!.AsArray().Insert(1,
            JsonNode.Parse("""{"id":"hero-2","type":"hero","variant":"dark"}"""));
        AssertInvalid(order);
        var ids = Document();
        ids["pages"]![0]!["sections"]![1]!["id"] = "hero-1";
        AssertInvalid(ids);
    }

    [Fact]
    public void ResolvesSelectedBindingModeAndFiltersHiddenPublicContent()
    {
        var doc = Document();
        var setup = new WebsiteBindingData("/media/covers/new.jpg", new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero),
            "Asia/Ho_Chi_Minh", "Sảnh mới", "Địa chỉ mới");
        StoryBuilderV4Contract.ResolveBindings(doc, setup, "static");
        Assert.Null(doc["pages"]![0]!["sections"]![0]!["content"]?["imageUrl"]);
        StoryBuilderV4Contract.ResolveBindings(doc, setup, "dynamic");
        Assert.Equal("/media/covers/new.jpg", doc["pages"]![0]!["sections"]![0]!["content"]!["imageUrl"]!.GetValue<string>());

        doc["pages"]![0]!["sections"]![1]!["visible"] = false;
        doc["pages"]!.AsArray().Add(JsonNode.Parse("""
          {"id":"hidden-page","slug":"secret","title":"Ẩn","isHome":false,"visible":false,"sections":[{"id":"secret-section","type":"wishes","variant":"default","bindings":[{"target":"ignored","source":"ignored"}]}]}
        """));
        var projected = StoryBuilderV4Contract.PublicProjection(doc);
        Assert.Single(projected["pages"]!.AsArray());
        Assert.Single(projected["pages"]![0]!["sections"]!.AsArray());
        Assert.Null(projected["pages"]![0]!["sections"]![0]!["bindings"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AcceptsAndNormalizesAnUnsetCountdownTargetDate(string? targetDate)
    {
        var doc = Document();
        var countdown = JsonNode.Parse("""
            {"id":"countdown-1","type":"countdown","variant":"classic","visible":true,"content":{"targetDate":null}}
            """)!;
        countdown["content"]!["targetDate"] = targetDate;
        doc["pages"]![0]!["sections"]!.AsArray().Add(countdown);

        AssertValid(doc);
        StoryBuilderV4Contract.NormalizeCountdownTargetDates(doc);

        Assert.False(countdown["content"]!.AsObject().ContainsKey("targetDate"));
    }

    [Fact]
    public void PublicProjectionHidesLegacyUnclassifiedReceptionLabel()
    {
        var source = JsonNode.Parse("""
            {"pages":[{"id":"home","sections":[
              {"id":"events","type":"events","content":{"events":[{"id":"legacy","title":"Tiệc cũ","receptionType":"UNCLASSIFIED"}]}},
              {"id":"countdown","type":"countdown","content":{"targetEventLabel":"Tiệc cũ","targetEventType":"UNCLASSIFIED"}}
            ]}]}
            """)!.AsObject();

        var projected = StoryBuilderV4Contract.PublicProjection(source);
        var projectedEvents = projected["pages"]![0]!["sections"]![0]!["content"]!["events"]![0]!;
        var projectedCountdown = projected["pages"]![0]!["sections"]![1]!["content"]!;

        Assert.Equal("Lễ cưới", projectedEvents["title"]!.GetValue<string>());
        Assert.Equal("MAIN", projectedEvents["receptionType"]!.GetValue<string>());
        Assert.Equal("Lễ cưới", projectedCountdown["targetEventLabel"]!.GetValue<string>());
        Assert.Equal("MAIN", projectedCountdown["targetEventType"]!.GetValue<string>());
        Assert.DoesNotContain("Tiệc cũ", projected.ToJsonString());
        Assert.DoesNotContain("UNCLASSIFIED", projected.ToJsonString());
    }

    private static void AssertValid(JsonObject doc)
    {
        using var parsed = JsonDocument.Parse(doc.ToJsonString());
        Assert.True(StoryBuilderV4Contract.ValidDraft(parsed.RootElement, Template()));
    }

    private static void AssertInvalid(JsonObject doc)
    {
        using var parsed = JsonDocument.Parse(doc.ToJsonString());
        Assert.False(StoryBuilderV4Contract.ValidDraft(parsed.RootElement, Template()));
    }

    private static StoryTemplateConfig Template() => new("garden", "Garden",
        [new("hero", "floral"), new("events", "cards")],
        new(new("#F4DADC", "#FFFAF5", "#805459", "#3A2A2C"), "Georgia", "Georgia"),
        [new("blush", "Blush", new("#F4DADC", "#FFFAF5", "#805459", "#3A2A2C"))], ["Georgia"]);
}
